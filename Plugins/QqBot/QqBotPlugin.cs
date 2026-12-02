using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

[Flags]
internal enum BotPermission { None=0, Screenshot=1, Actions=2, Rdp=4, Notifications=8, FlowPictures=16 }
internal sealed record Grant(string OpenId,string TargetId,string TargetUser,BotPermission Permissions);
internal sealed record BotConfig(string AppId,string Secret,int Port,Grant[] Grants);
internal sealed record Notice(string User,string Title,string Body);

public sealed class QqBotPlugin : ISessionPictureMessenger
{
    private readonly Dictionary<string,BotSession> _bots = new();
    private CancellationTokenSource? _stop;
    private Channel<Notice>? _notices;
    private Task _worker = Task.CompletedTask;
    private bool _editing;
    private readonly object _workLock=new();
    private int _work;
    private bool _suspended;
    private TaskCompletionSource? _drained;
    private string _path = "";
    internal event Action? Changed;
    public string Id => "qq-bot";
    public void Start()
    {
        if (_stop != null) return;
        lock (_workLock) { _suspended=false; _drained=null; }
        var assembly = GetType().Assembly;
        AssemblyLoadContext.GetLoadContext(assembly)!.Resolving += ResolveCrypto;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ModuleMessaging.AccountLifetime);
        _path = Path.Combine(AppIdentity.DataDir,"qq-bot", ModuleMessaging.ProfileKey + ".json");
        var configs = File.Exists(_path) ? JsonSerializer.Deserialize<BotConfig[]>(File.ReadAllBytes(_path)) ??
            throw new InvalidDataException("QQ 机器人配置无法读取。") : [];
        foreach (var config in configs) Attach(config);
        _notices = Channel.CreateBounded<Notice>(new BoundedChannelOptions(128){SingleReader=true});
        _worker = DeliverNoticesAsync(_notices.Reader,_stop.Token);
        ModuleMessaging.Notification += OnNotice;
    }
    private static Assembly? ResolveCrypto(AssemblyLoadContext context, AssemblyName name)
    {
        if (name.Name != "BouncyCastle.Cryptography") return null;
        using var stream = typeof(QqBotPlugin).Assembly.GetManifestResourceStream("BouncyCastle.Cryptography.dll");
        return stream == null ? null : context.LoadFromStream(stream);
    }
    public async Task StopAsync()
    {
        if (_stop == null) return;
        var stop = _stop;
        Task drained;
        lock (_workLock)
        {
            _suspended=true;
            drained=_work==0 ? Task.CompletedTask :
                (_drained=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        _stop = null;
        ModuleMessaging.Notification -= OnNotice;
        stop.Cancel();
        _notices?.Writer.TryComplete();
        _notices = null;
        var bots = _bots.Values.ToArray();
        _bots.Clear();
        try { await Task.WhenAll(bots.Select(b => b.StopAsync()).Append(_worker).Append(drained)); }
        finally
        {
            stop.Dispose();
            AssemblyLoadContext.GetLoadContext(GetType().Assembly)!.Resolving -= ResolveCrypto;
        }
    }
    public bool TrySuspendForUpdate()
    {
        lock (_workLock)
        {
            if (_editing || _work != 0) return false;
            _suspended=true;
        }
        foreach (var bot in _bots.Values)
            if (!bot.TrySuspendForUpdate())
            { ResumeAfterFailedUpdate(); return false; }
        return true;
    }
    public void ResumeAfterFailedUpdate()
    {
        lock (_workLock) _suspended=false;
        foreach (var bot in _bots.Values) bot.ResumeAfterFailedUpdate();
    }
    private bool TryEnter()
    {
        lock (_workLock)
        {
            if (_suspended || _stop is not { IsCancellationRequested:false }) return false;
            _work++;
            return true;
        }
    }
    private void Leave()
    {
        lock (_workLock) if (--_work==0) _drained?.TrySetResult();
    }
    public FrameworkElement CreateLobbyView() => new QqBotView(this);
    public void SetLobbyViewActive(FrameworkElement view,bool active)
    { if (view is QqBotView editor) editor.SetActive(active); }

    internal BotSession[] Bots => _bots.Values.ToArray();
    private void Attach(BotConfig config)
    {
        var bot = new BotSession(config,_stop!.Token,() =>
            Application.Current.Dispatcher.BeginInvoke(new Action(() => Changed?.Invoke())));
        _bots.Add(config.AppId,bot);
        bot.Start();
    }
    internal async Task SaveAsync(string appId,string newSecret,int port,Grant[] grants,BotConfig? expected)
    {
        if (_stop == null || _stop.IsCancellationRequested) throw new InvalidOperationException("请重新打开模块。");
        if (_editing || _suspended) throw new InvalidOperationException("正在保存或更新模块。");
        if (appId.Length is < 1 or > 32 || !appId.All(char.IsAsciiDigit) || port is < 1024 or > 65535)
            throw new ArgumentException("请填写数字 AppID 和 1024–65535 范围内的本机端口。");
        if (_bots.Values.Any(b => b.Config.AppId != appId && b.Config.Port == port))
            throw new ArgumentException("每个机器人需要独立的本机端口。");
        _bots.TryGetValue(appId,out var old);
        if (!ReferenceEquals(old?.Config,expected)) throw new InvalidOperationException("配置已变更，请重新选择机器人。");
        var secret = newSecret.Length == 0 ? old?.Config.Secret : SecretBox.Protect(newSecret);
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请填写机器人的 AppSecret。");
        var next = new BotConfig(appId,secret,port,grants);
        var configs = Bots.Select(b => b.Config).Where(c => c.AppId != appId).Append(next).ToArray();
        _editing=true;
        try
        {
            Persist(configs);
            if (old is { Started:true } && old.Config.Port == port && old.Config.Secret == secret) old.Update(next);
            else
            {
                if (old != null) { _bots.Remove(appId); await old.StopAsync(); }
                if (_stop is { IsCancellationRequested:false }) Attach(next);
            }
        }
        finally { _editing=false; }
        Changed?.Invoke();
    }
    internal async Task RemoveAsync(string id,BotConfig? expected)
    {
        if (!_bots.TryGetValue(id,out var bot)) return;
        if (_editing || _suspended || !ReferenceEquals(bot.Config,expected)) throw new InvalidOperationException("配置已变更，请重新选择机器人。");
        _editing=true;
        try
        {
            Persist(Bots.Select(b => b.Config).Where(c => c.AppId != id).ToArray());
            _bots.Remove(id);
            await bot.StopAsync();
        }
        finally { _editing=false; }
        Changed?.Invoke();
    }
    private void Persist(BotConfig[] configs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(configs)); File.Move(temp,_path,true); }
        finally { File.Delete(temp); }
    }
    private void OnNotice(string user,string title,string body)
    {
        if (!TryEnter()) return;
        if (_notices?.Writer.TryWrite(new(user,title,body)) == true) return;
        Leave();
        LogBus.Warn("QQ 通知队列已满，本条通知跳过");
    }
    private async Task DeliverNoticesAsync(ChannelReader<Notice> reader,CancellationToken ct)
    {
        try
        {
            await foreach (var notice in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(notice.User)) continue;
                    var targets = ModuleMessaging.Targets().Where(t => string.Equals(t.User,notice.User,
                        StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (targets.Length != 1) continue;
                    foreach (var bot in await Application.Current.Dispatcher.InvokeAsync(() => Bots))
                        await bot.NotifyAsync(targets[0].Id,notice.Title + "\n" + notice.Body,ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { LogBus.Warn("QQ 订阅通知发送失败",ex.GetType().Name); }
                finally { Leave(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { while (reader.TryRead(out _)) Leave(); }
    }
    public async Task<DesktopPluginOperationResult> SendScreenshotAsync(string accountId)
    {
        if (!TryEnter()) return new(false,"机器人暂停接收新任务。");
        try { return await SendToRecipientsAsync(accountId).ConfigureAwait(false); }
        finally { Leave(); }
    }
    private async Task<DesktopPluginOperationResult> SendToRecipientsAsync(string accountId)
    {
        var bots = await Application.Current.Dispatcher.InvokeAsync(() => Bots);
        int sent=0, failed=0;
        foreach (var bot in bots)
        {
            var counts = await bot.SendFlowPicturesAsync(accountId).ConfigureAwait(false);
            sent += counts.Sent; failed += counts.Failed;
        }
        return sent+failed == 0 ? new(false,"此会话没有启用自动化截图的 QQ 接收人。")
            : new(failed == 0,$"QQ 截图已送达 {sent} 人，失败 {failed} 人。");
    }
}
