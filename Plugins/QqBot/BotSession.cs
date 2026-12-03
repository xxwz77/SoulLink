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
        return transport.SyncShortcutMenuAsync(ct, () => MenuScopeIsCurrent(expected) && expected.ReceivesCommands,
            ShortcutScope(expected));
    }
    internal Task<bool> SyncGroupPanelAsync(BotConfig expected, QqDestination group, CancellationToken ct)
    {
        if (!Started || _transport is not { } transport)
            throw new InvalidOperationException("QQ 机器人未启动，请检查本机回调状态。");
        return transport.SyncGroupPanelAsync(group.OpenId, ct, () => MenuScopeIsCurrent(expected) && expected.GroupCommandsEnabled
            && expected.Bindings.Any(binding => binding.Recipient == group), ShortcutScope(expected));
    }
    private bool MenuScopeIsCurrent(BotConfig expected) => !_token.IsCancellationRequested &&
        (expected.Scope is not { } scope || ModuleMessaging.Targets().Any(t => scope.Matches(t.Id, t.User))) &&
        ReferenceEquals(_config, expected);
    private static QqShortcutScope ShortcutScope(BotConfig config) => config.Scope == null ? QqShortcutScope.Global :
        config.Scope.TargetId == QuickActionPlan.PrimaryId ? QqShortcutScope.PrimarySession : QqShortcutScope.Session;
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
        if (value.StartsWith("未处理 QQ 群聊 ID 请求：", StringComparison.Ordinal)) LogBus.Warn(value);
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
        config.ReceivesCommands && config.AllowsTarget(target.Id, target.User) && config.Grants.Any(g => g.OpenId == openId && g.TargetId == target.Id &&
            string.Equals(g.TargetUser,target.User,StringComparison.OrdinalIgnoreCase) && g.Permissions.HasFlag(permission));
    internal bool IsGroupBound(QqGroupSender sender) => !_token.IsCancellationRequested && _config.AllowsGroup(sender);
    private MessagingTarget[] GroupTargets(BotConfig config, QqGroupSender sender) =>
        _token.IsCancellationRequested || !config.AllowsGroup(sender) ? [] : ModuleMessaging.Targets().Where(target => target.Id != QuickActionPlan.PrimaryId &&
            config.HasGroupRdpPermission(sender, target.Id, target.User)).ToArray();
    private static bool SameTarget(MessagingTarget left, MessagingTarget right) => left.Id == right.Id &&
        string.Equals(left.User, right.User, StringComparison.OrdinalIgnoreCase);
    private static bool TargetStillExists(MessagingTarget expected) => ModuleMessaging.Targets().Any(t => SameTarget(t, expected));
    private static string SessionStatus(MessagingTarget target) =>
        target.Name + " · " + (target.Online ? "在线" : "离线") + " · " + target.Id;
    private static MessagingTarget? Resolve(MessagingTarget[] targets,string entry)
    {
        var exact = targets.Where(t => t.Id == entry).ToArray();
        if (exact.Length == 1) return exact[0];
        var matches = targets.Where(t => t.Name == entry || string.Equals(t.User, entry, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static (string Command, string Argument) ParseCommand(string raw)
    {
        var words = raw.Trim().TrimStart('/').Trim().Split([' ','\t','\n','　'], 2,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (words.FirstOrDefault() ?? "", words.ElementAtOrDefault(1) ?? "");
    }
    private static string ResolveRdpCommand(BotConfig config, string command, string arg) =>
        config.Scope != null && arg.Length == 0 ? command switch
        {
            "启动本会话" => "启动RDP",
            "注销本会话" => "注销RDP",
            _ => command,
        } : command;

    private async Task ReplyIdentityAsync(Func<Task> reply, string channel, CancellationToken ct)
    {
        try
        {
            await reply().ConfigureAwait(false);
            LogBus.Info($"QQ {channel} ID 回复已确认");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            string detail = QqTransport.LookupFailure(error);
            LogBus.Warn($"QQ {channel} ID 回复失败", detail);
            SetStatus($"QQ {channel} ID 回复失败 · {detail}");
        }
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
            if (QqCommandText.IsIdentityRequest(raw))
            {
                await ReplyIdentityAsync(() => Reply("你的本群机器人用户标识（成员 OpenID）\n" + sender.MemberOpenId), "群聊", ct);
                return;
            }
            if (command == "当前会话" && config.Scope != null)
            {
                var scoped = GroupTargets(config, sender);
                await Reply(scoped is [var target] ? SessionStatus(target) : "你在此对话中没有获准操作的 RDP 会话。");
                return;
            }
            command = ResolveRdpCommand(config, command, arg);
            if (!QqRdpCommands.Handles(command)) return;
            var targets = GroupTargets(config, sender);
            bool StillAllowed(MessagingTarget expected) => GroupTargets(config, sender).Any(t =>
                SameTarget(t, expected) && t.RdpTargetStamp == expected.RdpTargetStamp) && CanReply();
            var result = await _rdp.ExecuteAsync(new(sender.GroupOpenId, sender.MemberOpenId), command, arg,
                targets, StillAllowed, ModuleMessaging.SetRdpAsync, ct, config.Scope != null).ConfigureAwait(false);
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
        var config = _config;
        if (!config.ReceivesCommands) return;
        try { await HandleAsync(config,openId,text,messageId,ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("指令处理失败 · "+ex.GetType().Name);
            bool CanReply() => !_token.IsCancellationRequested &&
                ModuleMessaging.Targets().Any(t => Has(config, openId, t, BotPermission.None)) && ReferenceEquals(_config, config);
            if (_transport is { } api && CanReply())
                await api.SendTextAsync(new(QqDestinationKind.Personal, openId),
                    "操作未完成，请检查会话在线状态、授权和机器人状态。",messageId,ct,CanReply).ConfigureAwait(false);
        }
    }
    private async Task HandleAsync(BotConfig config,string openId,string raw,string messageId,CancellationToken request)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_token,request);
        var ct=life.Token;
        var api=_transport ?? throw new OperationCanceledException();
        bool CanReply() => !ct.IsCancellationRequested && ReferenceEquals(_config, config);
        Task Reply(string text) => api.SendTextAsync(new(QqDestinationKind.Personal, openId),text,messageId,ct,CanReply);
        if (raw.Length > 512 || !CanReply()) return;
        var input=raw.Trim().TrimStart('/').Trim();
        if (QqCommandText.IsIdentityRequest(raw))
        {
            await ReplyIdentityAsync(() => Reply("你的机器人用户标识（OpenID）\n" + openId), "私聊", ct);
            return;
        }
        if (!config.Grants.Any(g => g.OpenId == openId && config.AllowsTarget(g.TargetId, g.TargetUser))) return;
        var targets=ModuleMessaging.Targets().Where(t => Has(config,openId,t,BotPermission.None)).ToArray();
        var (command, arg) = ParseCommand(input);
        bool Allowed(MessagingTarget target, BotPermission permission) =>
            Has(config, openId, target, permission) && TargetStillExists(target) && CanReply();
        if (command is "菜单" or "帮助" or "会话" or "状态" || config.Scope != null && command == "当前会话")
        {
            if (targets.Length == 0) { await Reply("暂无可用的已授权会话。"); return; }
            var items=targets.Select(SessionStatus);
            string screenshotCommand = config.Scope == null ? "截图 会话名" : "截图";
            string rdpCommands = config.Scope == null ? "\n启动RDP 会话名\n注销RDP 会话名" :
                config.Scope.TargetId == QuickActionPlan.PrimaryId ? "" : "\n启动本会话\n注销本会话";
            await Reply(string.Join("\n",items).TruncateForQq() + "\n可用指令按授权执行\n" +
                screenshotCommand + "\n动作列表\n执行 动作名" + rdpCommands);
            return;
        }
        if (command is "动作列表" or "执行")
        {
            bool CanRunOn(string id) => targets.Any(t => t.Id == id && Allowed(t,BotPermission.Actions));
            var actions=ModuleMessaging.Actions().Where(a => a.Targets.Length>0 && a.Targets.All(CanRunOn)).ToArray();
            if (command == "动作列表")
            {
                await Reply(actions.Length == 0 ? "暂无已授权的快捷动作。" :
                    string.Join("\n",actions.Select(a => a.Name+" · "+a.Id)).TruncateForQq());
                return;
            }
            var found=actions.Where(a=>a.Id==arg || a.Name==arg).Take(2).ToArray();
            if (found.Length != 1) { await Reply("请从动作列表选取唯一名称或 ID。"); return; }
            await Reply(await ModuleMessaging.RunAsync(found[0].Id,CanRunOn,ct));
            return;
        }
        command = ResolveRdpCommand(config, command, arg);
        if (QqRdpCommands.Handles(command))
        {
            bool CanControl(MessagingTarget target) => ModuleMessaging.Targets().Any(t =>
                SameTarget(t, target) && t.RdpTargetStamp == target.RdpTargetStamp && Has(config, openId, t, BotPermission.Rdp)) && CanReply();
            var permitted = targets.Where(t => Has(config, openId, t, BotPermission.Rdp)).ToArray();
            var reply = await _rdp.ExecuteAsync(new(null, openId), command, arg, permitted, CanControl,
                ModuleMessaging.SetRdpAsync, ct, config.Scope != null);
            if (CanReply()) await Reply(reply);
            return;
        }
        if (command != "截图") { await Reply("发送「菜单」查看可用指令。"); return; }
        var target=arg.Length == 0 && config.Scope != null ? targets.SingleOrDefault() : Resolve(targets,arg);
        if (target==null || !Allowed(target,BotPermission.Screenshot))
        { await Reply("请确认会话标识以及此指令的授权。"); return; }
        bool StillAllowed() => Allowed(target,BotPermission.Screenshot);
        var jpeg=await ModuleMessaging.CaptureAsync(target.Id,StillAllowed,ct);
        if (StillAllowed()) await api.SendImageAsync(openId,jpeg,messageId,ct,StillAllowed);
    }
    internal static MessagingTarget? ResolveNoticeTarget(string account) => !string.IsNullOrWhiteSpace(account) &&
        ModuleMessaging.Targets().Where(t => string.Equals(t.User, account, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray() is [var target] ? target : null;

    internal async Task NotifyAsync(MessagingTarget? target,string account,string text,CancellationToken ct)
    {
        var api=_transport;
        if (api==null || _token.IsCancellationRequested) return;
        var config = _config;
        if (config.Scope != null && (target == null || !config.AllowsTarget(target.Id, target.User))) return;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,_token);
        var recipients = target is { } source ? config.FlowRecipients(source.Id, source.User, text: true, images: false).Text :
            config.Bindings.Where(b => b.Matches(account)).Select(b => b.Recipient).Where(r => r.IsValid).Distinct().ToArray();
        int sent = 0, failed = 0;
        foreach (var recipient in recipients)
        {
            if (linked.IsCancellationRequested) return;
            bool Authorized()
            {
                if (config.Scope != null && (target == null || ResolveNoticeTarget(account) is not { } current || !SameTarget(current, target)))
                    return false;
                return (config.Bindings.Any(b => b.Recipient == recipient && b.Matches(account)) ||
                    recipient.Kind == QqDestinationKind.Personal && target != null &&
                    Has(config, recipient.OpenId, target, BotPermission.Notifications) && TargetStillExists(target)) && ReferenceEquals(_config, config);
            }
            try
            {
                if (!Authorized()) continue;
                await api.SendTextAsync(recipient,text.TruncateForQq(),null,linked.Token,Authorized).ConfigureAwait(false);
                sent++;
            }
            catch (Exception) when (linked.IsCancellationRequested) { return; }
            catch (Exception) { failed++; }
        }
        if (sent+failed > 0) SetStatus(failed == 0 ? $"QQ 通知已发送至 {sent} 个接收方。" : $"QQ 通知已发送至 {sent} 个接收方，{failed} 个发送失败。");
    }
    internal async Task<(int Sent,int Failed)> SendFlowPicturesAsync(string id)
    {
        if (ModuleMessaging.Targets().SingleOrDefault(t => t.Id == id) is not { } target) return (0,0);
        var config = _config;
        var recipients = config.FlowRecipients(target.Id, target.User, text: false, images: true).Images;
        if (recipients.Length==0) return (0,0);
        var api=_transport;
        if (api==null || _token.IsCancellationRequested) return (0,recipients.Length);
        bool Allowed(string openId) => !_token.IsCancellationRequested &&
            Has(config, openId, target, BotPermission.FlowPictures) && TargetStillExists(target) && ReferenceEquals(_config, config);
        byte[] jpeg;
        try { jpeg=await ModuleMessaging.CaptureAsync(id,()=>recipients.Any(Allowed),_token); }
        catch { return (0,recipients.Length); }
        int sent=0;
        foreach(var r in recipients)
        {
            if (!Allowed(r)) continue;
            try { await api.SendImageAsync(r,jpeg,null,_token,() => Allowed(r)).ConfigureAwait(false); sent++; }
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
        bool CurrentTarget() => !linked.IsCancellationRequested && TargetStillExists(target);
        foreach (var recipient in recipients.Text)
        {
            bool Authorized()
            {
                var config = _config;
                return config.AllowsTarget(target.Id, target.User) && CurrentTarget() &&
                    (config.Bindings.Any(binding => binding.Recipient == recipient && binding.Matches(target.User)) ||
                    recipient.Kind == QqDestinationKind.Personal && Has(config, recipient.OpenId, target, BotPermission.Notifications)) &&
                    ReferenceEquals(_config, config);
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
