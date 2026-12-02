using System.Net.Http;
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
    private readonly QqRdpCommands _rdp = new();
    private QqTransport? _transport;
    private volatile string _status = "正在启动";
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
    internal void Update(BotConfig config) { _config=config; _rdp.Clear(); }
    internal bool TrySuspendForUpdate() => !_rdp.HasPending &&
        (_transport?.TrySuspendForUpdate() ?? true);
    internal void ResumeAfterFailedUpdate() => _transport?.ResumeAfterFailedUpdate();
    internal Task<bool> SyncShortcutMenuAsync(BotConfig expected, CancellationToken ct)
    {
        if (!Started || _transport is not { } transport)
            throw new InvalidOperationException("QQ 机器人未启动，请检查本机回调状态。");
        return transport.SyncShortcutMenuAsync(ct, () => !_token.IsCancellationRequested
            && ReferenceEquals(_config, expected) && _config.ReceivesCommands);
    }
    internal Task<bool> SyncGroupPanelAsync(BotConfig expected, QqDestination group, CancellationToken ct)
    {
        if (!Started || _transport is not { } transport)
            throw new InvalidOperationException("QQ 机器人未启动，请检查本机回调状态。");
        return transport.SyncGroupPanelAsync(group.OpenId, ct, () => !_token.IsCancellationRequested
            && ReferenceEquals(_config, expected) && _config.GroupCommandsEnabled
            && _config.Bindings.Any(binding => binding.Recipient == group));
    }
    internal void Start()
    {
        try
        {
            _transport=new(_config.AppId,SecretBox.Unprotect(_config.Secret),_config.UsesWebhook ? _config.Port : 0,
                DispatchAsync,SetStatus,_http,DispatchGroupAsync,IsGroupBound);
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
        _rdp.Clear();
        if (_transport != null) await _transport.StopAsync().ConfigureAwait(false);
        _transport=null;
        _lifetime.Dispose();
    }
    internal static bool Has(BotConfig config,string openId,MessagingTarget target,BotPermission permission) =>
        config.ReceivesCommands && config.Grants.Any(g => g.OpenId == openId && g.TargetId == target.Id &&
            string.Equals(g.TargetUser,target.User,StringComparison.OrdinalIgnoreCase) && g.Permissions.HasFlag(permission));
    internal bool IsGroupBound(QqGroupSender sender) => !_token.IsCancellationRequested && _config.AllowsGroup(sender);
    internal MessagingTarget[] GroupTargets(QqGroupSender sender) =>
        !IsGroupBound(sender) ? [] : ModuleMessaging.Targets().Where(target => target.Id != QuickActionPlan.PrimaryId &&
            _config.HasGroupRdpPermission(sender, target.Id, target.User)).ToArray();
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
    private static (string Command, string Argument) ParseCommand(string raw)
    {
        var words = raw.Trim().TrimStart('/').Trim().Split([' ','\t','\n','　'], 2,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (words.FirstOrDefault() ?? "", words.ElementAtOrDefault(1) ?? "");
    }

    private async Task DispatchGroupAsync(QqGroupSender sender, string raw, string messageId, CancellationToken request)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_token, request);
        var ct = life.Token;
        if (raw.Length > 512 || ct.IsCancellationRequested || _transport is not { } api || !IsGroupBound(sender)) return;
        var config = _config;
        var (command, arg) = ParseCommand(raw);
        var destination = new QqDestination(QqDestinationKind.Group, sender.GroupOpenId);
        bool CanReply() => !ct.IsCancellationRequested && ReferenceEquals(_config, config) && IsGroupBound(sender);
        Task Reply(string text) => api.SendTextAsync(destination, text, messageId, ct, CanReply);
        try
        {
            if (command is "我的ID" or "绑定" || command == "我的" && arg == "ID")
            {
                await Reply("你的本群机器人用户标识（成员 OpenID）\n" + sender.MemberOpenId);
                return;
            }
            if (!QqRdpCommands.Handles(command)) return;
            var targets = GroupTargets(sender);
            bool StillAllowed(MessagingTarget expected) => CanReply() && GroupTargets(sender).Any(t =>
                t.Id == expected.Id && t.RdpTargetStamp == expected.RdpTargetStamp &&
                string.Equals(t.User, expected.User, StringComparison.OrdinalIgnoreCase));
            var result = await _rdp.ExecuteAsync(new(sender.GroupOpenId, sender.MemberOpenId), command, arg,
                targets, StillAllowed, ModuleMessaging.SetRdpAsync, ct).ConfigureAwait(false);
            if (CanReply()) await Reply(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("QQ群会话指令失败 · " + ex.GetType().Name);
            if (CanReply()) await Reply("操作未确认，请检查目标会话状态和本群授权。");
        }
    }
    private async Task DispatchAsync(string openId,string text,string messageId,CancellationToken ct)
    {
        if (!_config.ReceivesCommands) return;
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
        var (command, arg) = ParseCommand(input);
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
        if (QqRdpCommands.Handles(command))
        {
            var config = _config;
            bool Current() => !ct.IsCancellationRequested && ReferenceEquals(config, _config) && config.ReceivesCommands;
            bool CanControl(MessagingTarget target) => Current() && ModuleMessaging.Targets().Any(t =>
                t.Id == target.Id && t.RdpTargetStamp == target.RdpTargetStamp &&
                string.Equals(t.User, target.User, StringComparison.OrdinalIgnoreCase) &&
                Has(config, openId, t, BotPermission.Rdp));
            var permitted = targets.Where(t => Has(config, openId, t, BotPermission.Rdp)).ToArray();
            var reply = await _rdp.ExecuteAsync(new(null, openId), command, arg, permitted, CanControl, ModuleMessaging.SetRdpAsync, ct);
            if (Current()) await api.SendTextAsync(new(QqDestinationKind.Personal, openId), reply, messageId, ct, Current);
            return;
        }
        if (command != "截图") { await Reply("发送「菜单」查看可用指令。"); return; }
        var target=Resolve(targets,arg);
        var permission=BotPermission.Screenshot;
        if (target==null || !Allowed(openId,target.Id,permission))
        { await Reply("请确认会话标识以及此指令的授权。"); return; }
        bool StillAllowed() => Allowed(openId,target.Id,permission);
        var jpeg=await ModuleMessaging.CaptureAsync(target.Id,StillAllowed,ct);
        if (StillAllowed()) await api.SendImageAsync(openId,jpeg,messageId,ct);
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

    internal QqFlowRecipients FlowRecipients(MessagingTarget target, bool text, bool images) =>
        _config.FlowRecipients(target.Id, target.User, text, images);

    internal async Task<(int Text, int Images, int Failed)> SendFlowNotificationAsync(MessagingTarget target,
        QqFlowRecipients recipients, string text, byte[]? image, CancellationToken ct)
    {
        if (_transport is not { } api || _token.IsCancellationRequested)
            return (0, 0, recipients.Text.Length + recipients.Images.Length);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _token);
        int texts = 0, pictures = 0, failures = 0;
        bool CurrentTarget() => !linked.IsCancellationRequested && ModuleMessaging.Targets().Any(current =>
            current.Id == target.Id && string.Equals(current.User, target.User, StringComparison.OrdinalIgnoreCase));
        foreach (var recipient in recipients.Text)
        {
            bool Authorized()
            {
                var config = _config;
                return CurrentTarget() && (config.Bindings.Any(binding => binding.Recipient == recipient && binding.Matches(target.User)) ||
                    recipient.Kind == QqDestinationKind.Personal && Has(config, recipient.OpenId, target, BotPermission.Notifications));
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                await api.SendTextAsync(recipient, text, null, linked.Token, Authorized).ConfigureAwait(false);
                texts++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failures++; }
        }
        foreach (var recipient in recipients.Images)
        {
            bool Authorized() => CurrentTarget() && Has(_config, recipient, target, BotPermission.FlowPictures);
            try
            {
                ct.ThrowIfCancellationRequested();
                await api.SendImageAsync(recipient, image!, null, linked.Token, Authorized).ConfigureAwait(false);
                pictures++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failures++; }
        }
        return (texts, pictures, failures);
    }
}

internal static class BotText
{
    internal static string TruncateForQq(this string value) => value.Length <= 1500 ? value : value[..1499]+"…";
}
