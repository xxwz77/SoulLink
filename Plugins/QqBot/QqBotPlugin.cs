using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed record Notice(string User,string Title,string Body);

public sealed class QqBotPlugin : ISessionPictureMessenger, IFlowNotificationChannel
{
    private readonly Dictionary<string,BotSession> _bots = new();
    private readonly HashSet<QqBotView> _activeViews = [];
    private QqBotView? _retainedView;
    private CancellationTokenSource? _stop;
    private HttpClient? _http;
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
    private readonly DeliveryLog _log = new("qq-bot");
    public bool SupportsFlowScreenshot => true;
    public void Start()
    {
        if (_stop != null) return;
        lock (_workLock) { _suspended=false; _drained=null; }
        var assembly = GetType().Assembly;
        AssemblyLoadContext.GetLoadContext(assembly)!.Resolving += ResolveCrypto;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ModuleMessaging.AccountLifetime);
        _http = QqTransport.CreateHttpClient();
        _path = Path.Combine(AppIdentity.DataDir, "qq-bot", ModuleMessaging.ProfileKey + ".json");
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
        try
        {
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                if (dispatcher.CheckAccess()) ReleaseViews();
                else if (!dispatcher.HasShutdownStarted) await dispatcher.InvokeAsync(ReleaseViews);
            }
            await Task.WhenAll(bots.Select(b => b.StopAsync()).Append(_worker).Append(drained));
        }
        finally
        {
            stop.Dispose();
            _http?.Dispose();
            _http = null;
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
        => TryEnter(out _);
    private bool TryEnter(out CancellationToken lifetime)
    {
        lock (_workLock)
        {
            if (_suspended || _stop is not { IsCancellationRequested:false } source)
            { lifetime = default; return false; }
            lifetime = source.Token;
            _work++;
            return true;
        }
    }
    private void Leave()
    {
        lock (_workLock) if (--_work==0) _drained?.TrySetResult();
    }
    public FrameworkElement CreateLobbyView()
    {
        if (_retainedView is not { Parent: null } retained || VisualTreeHelper.GetParent(retained) != null)
            return new QqBotView(this);
        _retainedView = null;
        return retained;
    }

    public void SetLobbyViewActive(FrameworkElement view,bool active)
    {
        if (view is not QqBotView editor) return;
        editor.SetActive(active);
        if (active) _activeViews.Add(editor);
        else if (_activeViews.Remove(editor))
        {
            _retainedView?.Release();
            _retainedView = editor;
        }
    }

    private void ReleaseViews()
    {
        foreach (var view in _activeViews) view.Release();
        _activeViews.Clear();
        _retainedView?.Release();
        _retainedView = null;
    }

    internal void RequestShortcutMenuSync(BotConfig expected)
    {
        if (!TryEnter()) throw new InvalidOperationException("QQ 模块正在停止或更新。");
        try
        {
            if (!expected.ReceivesCommands || FindExpected(expected.AppId, expected) is not { } bot)
                throw new InvalidOperationException("请先启用并保存机器人的 QQ 私聊指令。");
            bot.RequestShortcutMenuSync();
        }
        finally { Leave(); }
    }

    internal async Task<bool> SyncGroupPanelAsync(BotConfig expected, QqDestination group, CancellationToken request)
    {
        if (!TryEnter(out var moduleToken)) throw new InvalidOperationException("QQ 模块正在停止或更新。");
        try
        {
            if (!expected.GroupCommandsEnabled || group.Kind != QqDestinationKind.Group || !group.IsValid
                || !expected.Bindings.Any(binding => binding.Recipient == group)
                || FindExpected(expected.AppId, expected) is not { } bot)
                throw new InvalidOperationException("请先启用并保存 QQ 群聊指令及所选群的绑定。");
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(request, moduleToken);
            return await bot.SyncGroupPanelAsync(expected, group, lifetime.Token);
        }
        finally { Leave(); }
    }

    internal BotSession[] Bots => _bots.Values.ToArray();
    private void Attach(BotConfig config)
    {
        var bot = new BotSession(config,_stop!.Token,_http!,() =>
            Application.Current.Dispatcher.BeginInvoke(new Action(() => Changed?.Invoke())));
        _bots.Add(config.AppId,bot);
        bot.Start();
        _log.Write("receiver", bot.Started ? "started" : "failed");
    }
    internal Task<QqBindingMatch> BindRecipientAsync(string appId,string newSecret,BotConfig? expected,
        Action<string> showCode,CancellationToken request,int callbackPort = 0) =>
        _log.RunAsync("bind", () => BindCoreAsync(appId, newSecret, expected, showCode, request, callbackPort));

    private async Task<QqBindingMatch> BindCoreAsync(string appId,string newSecret,BotConfig? expected,
        Action<string> showCode,CancellationToken request,int callbackPort = 0)
    {
        if (!TryEnter(out var moduleToken)) throw new InvalidOperationException("QQ 模块正在停止或更新。");
        QqTransport? api = null;
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(request,moduleToken);
            var old = FindExpected(appId,expected);
            if (old?.BindingTransport is { } activeTransport && activeTransport.MatchesSecret(newSecret))
                return await activeTransport.BindAsync(showCode, lifetime.Token);

            int port = old == null ? callbackPort : old.Config.UsesWebhook && !old.Started ? old.Config.Port : 0;
            api = CreateSetupTransport(appId,newSecret,expected,port);
            try { api.Start(); }
            catch (HttpListenerException) when (port != 0)
            {
                api = CreateSetupTransport(appId,newSecret,expected);
                api.Start();
            }
            return await api.BindAsync(showCode,lifetime.Token);
        }
        finally
        {
            try { if (api != null) await api.StopAsync(); }
            finally { Leave(); }
        }
    }

    internal async Task SendBindingReplyAsync(BotConfig saved, QqBindingMatch match)
    {
        if (!TryEnter(out var lifetime)) throw new InvalidOperationException("QQ 模块正在停止或更新。");
        try
        {
            if (FindExpected(saved.AppId, saved) is not { } bot ||
                !saved.Bindings.Any(binding => binding.Recipient == match.Recipient))
                throw new InvalidOperationException("已保存的接收方发生变更。");
            await bot.SendBindingReplyAsync(saved, match, lifetime);
            LogBus.Info($"{match.Recipient.Label}绑定回复已确认。");
        }
        catch (Exception error)
        {
            LogBus.Warn($"{match.Recipient.Label}绑定回复未确认。", QqTransport.LookupFailure(error));
            throw;
        }
        finally { Leave(); }
    }

    internal async Task TestNotificationAsync(string appId,string newSecret,BotConfig? expected,
        NotificationBinding binding,CancellationToken request)
    {
        if (!TryEnter(out var moduleToken)) throw new InvalidOperationException("QQ 模块正在停止或更新。");
        QqTransport? api = null;
        _log.Write("test", "started");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(request,moduleToken);
            api = CreateSetupTransport(appId,newSecret,expected);
            api.Start();
            await api.SendTextAsync(binding.Recipient,"SoulLink QQ 测试通知",null,lifetime.Token);
            _log.Write("test", "submitted");
        }
        catch (Exception error)
        {
            _log.Write("test", error is OperationCanceledException ? "cancelled" : "failed", error);
            throw;
        }
        finally
        {
            try { if (api != null) await api.StopAsync(); }
            finally { Leave(); }
        }
    }
    private QqTransport CreateSetupTransport(string appId,string newSecret,BotConfig? expected,int port = 0)
    {
        var old = FindExpected(appId,expected);
        var secret = newSecret.Length != 0 ? newSecret : old == null ? "" : SecretBox.Unprotect(old.Config.Secret);
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请填写机器人的 AppSecret。");
        return new(appId,secret,port,(_,_,_,_) => Task.CompletedTask,_ => {},_http!);
    }
    private BotSession? FindExpected(string appId,BotConfig? expected)
    {
        _bots.TryGetValue(appId,out var old);
        if (!ReferenceEquals(old?.Config,expected)) throw new InvalidOperationException("配置已变更，请重新选择机器人。");
        return old;
    }
    internal async Task<BotConfig> SaveAsync(string appId,string newSecret,int port,bool webhook,Grant[] grants,
        NotificationBinding[] bindings,bool groupWebhook,GroupRdpGrant[] groupGrants,BotConfig? expected,
        string? nickname, BotTargetScope? scope, string[]? privateManagers = null, QqGroupSender[]? groupManagers = null)
    {
        if (_stop == null || _stop.IsCancellationRequested) throw new InvalidOperationException("请重新打开模块。");
        if (_editing || _suspended) throw new InvalidOperationException("正在保存或更新模块。");
        if (appId.Length is < 1 or > 32 || !appId.All(char.IsAsciiDigit)) throw new ArgumentException("请填写数字 AppID。");
        if (newSecret.Length > 512) throw new ArgumentException("QQ AppSecret 无效。");
        nickname = nickname?.Trim();
        if (nickname?.Length > 64 || nickname?.Any(char.IsControl) == true)
            throw new ArgumentException("机器人昵称须为 64 个字符以内，且不能包含控制字符。");
        if (scope != null)
        {
            var target = ModuleMessaging.Targets().SingleOrDefault(t => scope.Matches(t.Id, t.User));
            if (target == null) throw new ArgumentException("请选择当前可用的 Windows 会话。");
            scope = new(target.Id, target.User);
        }
        bool receivesMessages = webhook || groupWebhook;
        bool usesWebhook = receivesMessages && port != 0;
        if (usesWebhook && port is < 1024 or > 65535)
            throw new ArgumentException("旧回调监听端口应为 1024–65535，使用 QQ 网关时留空。");
        if (usesWebhook && _bots.Values.Any(b => b.Config.AppId != appId && b.Config.UsesWebhook && b.Config.Port == port))
            throw new ArgumentException("启用 QQ 指令的机器人需要独立的本机端口。");
        var old = FindExpected(appId,expected);
        if (bindings.Any(b => !b.Recipient.IsValid || b.AccountFilter.Length > 128 || b.AccountFilter.Any(char.IsControl)))
            throw new ArgumentException("通知接收方或账号筛选无效。");
        var recipients = bindings.Select(binding => binding.Recipient).ToHashSet();
        var removed = old?.Config.Bindings.Select(binding => binding.Recipient)
            .Where(recipient => !recipients.Contains(recipient)).ToHashSet() ?? [];
        if (removed.Count != 0)
        {
            grants = grants.Where(grant => !removed.Contains(new(QqDestinationKind.Personal, grant.OpenId))).ToArray();
            groupGrants = groupGrants.Where(grant => !removed.Contains(new(QqDestinationKind.Group, grant.GroupOpenId))).ToArray();
        }
        bool BoundPrivate(string openId) => recipients.Contains(new(QqDestinationKind.Personal, openId));
        bool BoundGroup(string openId) => recipients.Contains(new(QqDestinationKind.Group, openId));
        privateManagers ??= (old?.Config.PrivateManagers ?? []).Where(BoundPrivate).ToArray();
        groupManagers ??= (old?.Config.GroupManagers ?? []).Where(sender => sender != null && BoundGroup(sender.GroupOpenId)).ToArray();
        if (privateManagers.Any(openId => !QqTransport.ValidOpenId(openId) || !BoundPrivate(openId)) ||
            groupManagers.Any(sender => sender == null || !sender.IsValid || !BoundGroup(sender.GroupOpenId)))
            throw new ArgumentException("QQ 管理员须使用有效的 OpenID 并属于已绑定的对应私聊或群聊。");
        var grantKeys = new HashSet<(string Group, string Member, string Target)>();
        if (groupGrants.Any(grant => !BoundGroup(grant.GroupOpenId) || !QqTransport.ValidOpenId(grant.MemberOpenId) ||
            grant.TargetId == QuickActionPlan.PrimaryId || string.IsNullOrWhiteSpace(grant.TargetId) ||
            string.IsNullOrWhiteSpace(grant.TargetUser) || !grantKeys.Add((grant.GroupOpenId, grant.MemberOpenId, grant.TargetId))))
            throw new ArgumentException("群聊授权须指定已绑定群、有效的群内成员 OpenID 和 RDP 会话。");
        var secret = newSecret.Length == 0 ? old?.Config.Secret : SecretBox.Protect(newSecret);
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请填写机器人的 AppSecret。");
        var next = new BotConfig(appId,secret,port,grants,webhook,bindings,groupWebhook,groupGrants,
            string.IsNullOrEmpty(nickname) ? null : nickname, scope,
            privateManagers.Distinct(StringComparer.Ordinal).ToArray(), groupManagers.Distinct().ToArray());
        var configs = Bots.Select(b => b.Config).Where(c => c.AppId != appId).Append(next).ToArray();
        _editing=true;
        try
        {
            Persist(configs);
            if (old is { Started:true } && old.Config.Port == port && old.Config.Secret == secret &&
                old.Config.ReceivesMessages == receivesMessages) old.Update(next);
            else
            {
                if (old != null) { _bots.Remove(appId); await old.StopAsync(); }
                if (_stop is { IsCancellationRequested:false }) Attach(next);
            }
        }
        finally { _editing=false; }
        Changed?.Invoke();
        return next;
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
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(configs));
            File.Move(temp,_path,true);
            _log.Write("configuration", "saved");
        }
        catch (Exception error) { _log.Write("configuration", "failed", error); throw; }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private void OnNotice(string user,string title,string body)
    {
        if (!TryEnter()) return;
        if (_notices?.Writer.TryWrite(new(user,title,body)) == true) return;
        Leave();
        _log.Write("queue", "full", warning: detail => LogBus.Warn("QQ 通知队列已满，本条通知跳过", detail));
    }
    private async Task DeliverNoticesAsync(ChannelReader<Notice> reader,CancellationToken ct)
    {
        try
        {
            await foreach (var notice in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    var bots = await Application.Current.Dispatcher.InvokeAsync(() => Bots);
                    var target = bots.Any(bot => bot.Config.Scope != null || bot.Config.ReceivesCommands)
                        ? BotSession.ResolveNoticeTarget(notice.User) : null;
                    int sent = 0, failed = 0;
                    Exception? firstError = null;
                    foreach (var bot in bots)
                    {
                        var outcome = await bot.NotifyAsync(target,notice.User,notice.Title + "\n" + notice.Body,ct).ConfigureAwait(false);
                        sent += outcome.Sent;
                        failed += outcome.Failed;
                        firstError ??= outcome.Error;
                    }
                    if (sent + failed > 0 || firstError != null)
                        _log.Write("subscription", firstError is OperationCanceledException ? "cancelled" :
                            failed > 0 ? "failed" : "submitted", firstError,
                            target == null ? null : AccountStateCenter.Get(target.Id)?.SessionId, sent, failed);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { _log.Write("subscription", "failed", ex, warning: detail => LogBus.Warn("QQ 订阅通知发送失败", detail)); }
                finally { Leave(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            int discarded = 0;
            while (reader.TryRead(out _)) { discarded++; Leave(); }
            if (discarded > 0) _log.Write("queue", "cancelled", sent: 0, failed: discarded);
        }
    }
    public Task<DesktopPluginOperationResult> SendScreenshotAsync(string accountId) =>
        _log.RunAsync("screenshot", () => SendScreenshotCoreAsync(accountId), result => result.Ok,
            AccountStateCenter.Get(accountId)?.SessionId);

    private async Task<DesktopPluginOperationResult> SendScreenshotCoreAsync(string accountId)
    {
        if (!TryEnter()) return new(false,"机器人暂停接收新任务。");
        try { return await SendToRecipientsAsync(accountId).ConfigureAwait(false); }
        finally { Leave(); }
    }

    public async Task<DesktopPluginOperationResult> SendFlowNotificationAsync(string accountId, string title, string body,
        byte[]? screenshot, CancellationToken cancellationToken)
    {
        int? session = AccountStateCenter.Get(accountId)?.SessionId;
        if (!TryEnter(out var moduleToken))
        {
            _log.Write("flow", "unavailable", session: session);
            return new(false, "QQ 模块已停用或正在更新。");
        }
        try
        {
            _log.Write("flow", "started", session: session);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, moduleToken);
            lifetime.CancelAfter(TimeSpan.FromSeconds(60));
            var result = await SendFlowCoreAsync(accountId, title, body, screenshot, lifetime.Token).ConfigureAwait(false);
            _log.Write("flow", result.Ok ? "submitted" : "failed", session: session);
            return result;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Write("flow", moduleToken.IsCancellationRequested ? "cancelled" : "timeout", error, session);
            return new(false, "QQ 通知超时或模块已停用，未确认全部送达。");
        }
        catch (Exception error)
        {
            _log.Write("flow", error is OperationCanceledException ? "cancelled" : "failed", error, session);
            throw;
        }
        finally { Leave(); }
    }

    private async Task<DesktopPluginOperationResult> SendFlowCoreAsync(string accountId, string title, string body,
        byte[]? screenshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string text = body.Length == 0 ? "" : title + "\n" + body;
        if (text.Length > QqTransport.MaximumTextLength)
            return new(false, $"通知文字超过 QQ 的 {QqTransport.MaximumTextLength} 字符限制，未发送。");
        if (screenshot != null && !QqTransport.IsSupportedImage(screenshot))
            return new(false, "QQ 截图须为 5 MB 内的 JPEG，未发送。");
        if (text.Length == 0 && screenshot == null) return new(false, "QQ 通知没有可发送内容。");

        var target = ModuleMessaging.Targets().SingleOrDefault(target => target.Id == accountId);
        if (target == null) return new(false, "QQ 通知的目标会话不可用。");
        var bots = await Application.Current.Dispatcher.InvokeAsync(() => Bots);
        var plans = bots.Select(bot => (Bot: bot, Recipients: bot.FlowRecipients(target, text.Length != 0, screenshot != null))).ToArray();
        if (text.Length != 0 && plans.All(plan => plan.Recipients.Text.Length == 0))
            return new(false, "此会话没有允许通知的 QQ 接收方。");
        if (screenshot != null && plans.All(plan => plan.Recipients.Images.Length == 0))
            return new(false, "此会话没有启用自动化截图的 QQ 接收人。");

        int texts = 0, images = 0, failed = 0;
        foreach (var (bot, recipients) in plans)
        {
            var result = await bot.SendFlowNotificationAsync(target, recipients, text, screenshot, ct).ConfigureAwait(false);
            texts += result.Text;
            images += result.Images;
            failed += result.Failed;
        }
        return new(failed == 0, $"QQ 已提交文本 {texts} 条、截图 {images} 张，失败 {failed} 条。");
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
