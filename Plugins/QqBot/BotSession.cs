using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed class BotSession
{
    private volatile BotConfig _config;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _token;
    private readonly HttpClient _http;
    private readonly Action _changed;
    private readonly ConcurrentDictionary<string,Confirmation> _confirmations = new(StringComparer.Ordinal);
    private QqTransport? _transport;
    private volatile string _status = "正在启动";
    private sealed record Confirmation(string Target,string Code,long Deadline);
    internal BotConfig Config => _config;
    internal string Status => _status;
    internal bool Started { get; private set; }

    internal BotSession(BotConfig config,CancellationToken lifetime,HttpClient http,Action changed)
    {
        _config=config;
        _lifetime=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _token=_lifetime.Token;
        _http=http;
        _changed=changed;
    }
    internal void Update(BotConfig config) { _config=config; _confirmations.Clear(); }
    internal bool TrySuspendForUpdate() => !_confirmations.Values.Any(c=>c.Deadline>=Environment.TickCount64) &&
        (_transport?.TrySuspendForUpdate() ?? true);
    internal void ResumeAfterFailedUpdate() => _transport?.ResumeAfterFailedUpdate();
    internal void Start()
    {
        try
        {
            _transport=new(_config.AppId,SecretBox.Unprotect(_config.Secret),_config.ReceivesCommands ? _config.Port : 0,
                DispatchAsync,SetStatus,_http);
            _transport.Start();
            Started=true;
        }
        catch (Exception ex) { SetStatus("启动失败 · " + ex.GetType().Name); }
    }
    private void SetStatus(string value)
    {
        if (value == _status) return;
        _status=value;
        _changed();
    }
    internal async Task StopAsync()
    {
        Started=false;
        _lifetime.Cancel();
        _confirmations.Clear();
        if (_transport != null) await _transport.StopAsync().ConfigureAwait(false);
        _transport=null;
        _lifetime.Dispose();
    }
    internal static bool Has(BotConfig config,string openId,MessagingTarget target,BotPermission permission) =>
        config.ReceivesCommands && config.Grants.Any(g => g.OpenId == openId && g.TargetId == target.Id &&
            string.Equals(g.TargetUser,target.User,StringComparison.OrdinalIgnoreCase) && g.Permissions.HasFlag(permission));
    private bool Allowed(string openId,string id,BotPermission permission) =>
        !_lifetime.IsCancellationRequested && ModuleMessaging.Targets().Any(t=>t.Id==id && Has(_config,openId,t,permission));
    private string[] Recipients(string id,BotPermission permission)
    {
        var config = _config;
        return config.ReceivesCommands ? config.Grants.Where(g => g.TargetId == id && g.Permissions.HasFlag(permission))
            .Select(g => g.OpenId).Distinct().ToArray() : [];
    }
    private static MessagingTarget? Resolve(MessagingTarget[] targets,string entry)
    {
        var exact = targets.Where(t => t.Id == entry).ToArray();
        if (exact.Length == 1) return exact[0];
        var matches = targets.Where(t => t.Name == entry || t.User == entry).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private async Task DispatchAsync(string openId,string text,string messageId,CancellationToken ct)
    {
        try { await HandleAsync(openId,text,messageId,ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("指令处理失败 · "+ex.GetType().Name);
            if (_transport != null && !_lifetime.IsCancellationRequested && _config.Grants.Any(g=>g.OpenId==openId))
                await _transport.SendTextAsync(openId,"操作未完成，请检查会话在线状态、授权和机器人状态。",messageId,ct).ConfigureAwait(false);
        }
    }
    private async Task HandleAsync(string openId,string raw,string messageId,CancellationToken request)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_token,request);
        var ct=life.Token;
        var api=_transport ?? throw new OperationCanceledException();
        Task Reply(string text) => api.SendTextAsync(openId,text,messageId,ct);
        if (raw.Length > 512 || ct.IsCancellationRequested) return;
        var input=raw.Trim().TrimStart('/').Trim();
        if (input is "我的ID" or "我的 ID" or "绑定")
        { await Reply("你的机器人用户标识（OpenID）\n"+openId); return; }
        if (!_config.Grants.Any(g => g.OpenId == openId)) return;
        var targets=ModuleMessaging.Targets().Where(t => Has(_config,openId,t,BotPermission.None)).ToArray();
        var words=input.Split([' ','\t','\n','　'],2,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        string command=words.FirstOrDefault() ?? "", arg=words.ElementAtOrDefault(1) ?? "";
        if (command is "菜单" or "帮助" or "会话" or "状态")
        {
            var items=targets.Select(t => t.Name+" · "+(t.Online?"在线":"离线")+" · "+t.Id);
            await Reply(string.Join("\n",items).TruncateForQq() + "\n可用指令按授权执行\n截图 会话名\n动作列表\n执行 动作名\n启动RDP 会话名\n注销RDP 会话名");
            return;
        }
        if (command is "动作列表" or "执行")
        {
            var actions=ModuleMessaging.Actions().Where(a => a.Targets.Length>0 &&
                a.Targets.All(id => targets.Any(t=>t.Id==id) && Allowed(openId,id,BotPermission.Actions))).ToArray();
            if (command == "动作列表")
            {
                await Reply(actions.Length == 0 ? "暂无已授权的快捷动作。" :
                    string.Join("\n",actions.Select(a => a.Name+" · "+a.Id)).TruncateForQq());
                return;
            }
            var found=actions.Where(a=>a.Id==arg || a.Name==arg).Take(2).ToArray();
            if (found.Length != 1) { await Reply("请从动作列表选取唯一名称或 ID。"); return; }
            await Reply(await ModuleMessaging.RunAsync(found[0].Id,id=>Allowed(openId,id,BotPermission.Actions),ct));
            return;
        }
        if (command == "确认注销")
        {
            if (!_confirmations.TryRemove(openId,out var confirm) || confirm.Code != arg ||
                confirm.Deadline < Environment.TickCount64 || !Allowed(openId,confirm.Target,BotPermission.Rdp))
            { await Reply("确认码无效，请重新发起注销。"); return; }
            await Reply(await ModuleMessaging.SetRdpAsync(confirm.Target,false,()=>Allowed(openId,confirm.Target,BotPermission.Rdp),ct));
            return;
        }
        if (command is not ("截图" or "启动RDP" or "注销RDP")) { await Reply("发送「菜单」查看可用指令。"); return; }
        var target=Resolve(targets,arg);
        var permission=command=="截图" ? BotPermission.Screenshot : BotPermission.Rdp;
        if (target==null || !Allowed(openId,target.Id,permission))
        { await Reply("请确认会话标识以及此指令的授权。"); return; }
        bool StillAllowed() => Allowed(openId,target.Id,permission);
        if (command=="截图")
        {
            var jpeg=await ModuleMessaging.CaptureAsync(target.Id,StillAllowed,ct);
            if (StillAllowed()) await api.SendImageAsync(openId,jpeg,messageId,ct);
        }
        else if (target.Id == QuickActionPlan.PrimaryId) await Reply("主会话不支持 RDP 登录或注销。");
        else if (command=="启动RDP") await Reply(await ModuleMessaging.SetRdpAsync(target.Id,true,StillAllowed,ct));
        else
        {
            var code=RandomNumberGenerator.GetInt32(100000,1000000).ToString();
            _confirmations[openId]=new(target.Id,code,Environment.TickCount64+60000);
            await Reply($"注销「{target.Name}」将关闭此会话中的程序。60 秒内回复「确认注销 {code}」。");
        }
    }
    internal async Task NotifyAsync(MessagingTarget? legacy,string account,string text,CancellationToken ct)
    {
        var api=_transport;
        if (api==null || _token.IsCancellationRequested) return;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,_token);
        var recipients = _config.Bindings.Where(b => b.Matches(account)).Select(b => b.Recipient).ToArray();
        var old = legacy == null ? [] : Recipients(legacy.Id,BotPermission.Notifications)
            .Select(id => new QqDestination(QqDestinationKind.Personal,id)).ToArray();
        int sent = 0, failed = 0;
        foreach (var recipient in recipients.Union(old))
        {
            if (linked.IsCancellationRequested) return;
            bool isBound = _config.Bindings.Any(b => b.Recipient == recipient && b.Matches(account));
            bool hasLegacyGrant = recipient.Kind == QqDestinationKind.Personal && legacy != null &&
                Has(_config,recipient.OpenId,legacy,BotPermission.Notifications) && ModuleMessaging.Targets().Any(t =>
                    t.Id == legacy.Id && string.Equals(t.User,legacy.User,StringComparison.OrdinalIgnoreCase));
            if (!isBound && !hasLegacyGrant) continue;
            try
            {
                await api.SendTextAsync(recipient,text.TruncateForQq(),null,linked.Token).ConfigureAwait(false);
                sent++;
            }
            catch (Exception) when (linked.IsCancellationRequested) { return; }
            catch (Exception) { failed++; }
        }
        if (sent+failed > 0) SetStatus(failed == 0 ? $"QQ 通知已发送至 {sent} 个接收方。" : $"QQ 通知已发送至 {sent} 个接收方，{failed} 个发送失败。");
    }
    internal async Task<(int Sent,int Failed)> SendFlowPicturesAsync(string id)
    {
        var recipients=Recipients(id,BotPermission.FlowPictures);
        if (recipients.Length==0) return (0,0);
        var api=_transport;
        if (api==null || _lifetime.IsCancellationRequested) return (0,recipients.Length);
        byte[] jpeg;
        try { jpeg=await ModuleMessaging.CaptureAsync(id,()=>recipients.Any(r=>Allowed(r,id,BotPermission.FlowPictures)),_token); }
        catch { return (0,recipients.Length); }
        int sent=0;
        foreach(var r in recipients)
        {
            if (!Allowed(r,id,BotPermission.FlowPictures) || !ModuleMessaging.Targets().Any(t=>t.Id==id)) continue;
            try { await api.SendImageAsync(r,jpeg,null,_token).ConfigureAwait(false); sent++; }
            catch (Exception ex) { SetStatus("截图发送失败 · "+ex.GetType().Name); }
        }
        return (sent,recipients.Length-sent);
    }
}

internal static class BotText
{
    internal static string TruncateForQq(this string value) => value.Length <= 1500 ? value : value[..1499]+"…";
}
