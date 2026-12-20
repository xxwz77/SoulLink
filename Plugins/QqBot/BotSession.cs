using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class BotSession
{
    private volatile BotConfig _config;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _token;
    private readonly HttpClient _http;
    private readonly Action _changed;
    private readonly Func<long> _clock;
    private readonly QqRdpCommands _rdp;
    private static readonly Func<MessagingTarget[]> ScreenshotTargets = BindHost<Func<MessagingTarget[]>>("ScreenshotTargets") ?? ModuleMessaging.Targets;
    private static readonly Func<string, Func<bool>, CancellationToken, Task<byte[]>> CaptureStartup =
        BindHost<Func<string, Func<bool>, CancellationToken, Task<byte[]>>>("CaptureWhenReadyAsync") ?? ModuleMessaging.CaptureAsync;
    private static readonly Func<string, string?>? ReadLogoffStamp = BindHost<Func<string, string?>>("GetRdpLogoffStamp");
    private static readonly Func<string, string?>? ReadRestartStamp = BindHost<Func<string, string?>>("GetRdpRestartStamp");
    private static readonly Func<string, Func<bool>, CancellationToken, string, Task<(bool Completed, string Message)>>? RestartRdpResult =
        BindHost<Func<string, Func<bool>, CancellationToken, string, Task<(bool Completed, string Message)>>>("RestartRdpResultAsync");
    private static readonly Func<string, bool, Func<bool>, CancellationToken, string?, Task<(bool Completed, string Message)>>? SetRdpResult =
        BindHost<Func<string, bool, Func<bool>, CancellationToken, string?, Task<(bool Completed, string Message)>>>("SetRdpResultAsync");
    private readonly ConcurrentDictionary<string, PrivateSelection> _privateSelections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActionScreenshotOffer> _actionScreenshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActionPage> _actionPages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<QqGroupSender, MessagingTarget> _groupSelections = new();
    private readonly ConcurrentDictionary<QqGroupSender, PendingChoice> _groupChoices = new();
    private readonly ConcurrentDictionary<QqGroupSender, ActionPage> _groupActionPages = new();
    private sealed record ActionScreenshotOffer(BotConfig Config, MessagingTarget Target, string Nonce, long Expires);
    private sealed record ActionPage(BotConfig Config, MessagingTarget Target, MessagingAction[] Items, int Page, string Nonce, long Expires, bool TextOnly);
    private readonly object _menuLock = new();
    private Task _menuWorker = Task.CompletedTask;
    private bool _menuPending, _menuRunning, _menuSuspended;
    private volatile ShortcutMenuState _shortcutMenu = new(false, false, "");
    private QqTransport? _transport;
    private sealed record OperationStatus(BotConfig Config, string Text);
    private volatile OperationStatus? _status;
    private volatile string _connectionStatus = "";
    private volatile string _receiverStatus = "";
    internal BotConfig Config => _config;
    internal string Status => _status is { } state && ReferenceEquals(state.Config, _config) ? state.Text : "";
    internal string ConnectionStatus => _connectionStatus;
    internal string ReceiverStatus => _receiverStatus;
    internal ShortcutMenuState ShortcutMenu => _shortcutMenu;
    internal bool Started { get; private set; }
    internal QqTransport? BindingTransport => Started ? _transport : null;
    internal sealed record ShortcutMenuState(bool Pending, bool Confirmed, string Text);

    // Repository modules can also be loaded by desktop hosts released before these APIs were added.
    private static T? BindHost<T>(string method) where T : Delegate => typeof(ModuleMessaging)
        .GetMethod(method, BindingFlags.Public | BindingFlags.Static)?.CreateDelegate<T>();

    private static async Task<(bool Completed, string Message)> RunRdpAsync(string id, bool start, Func<bool> allowed,
        CancellationToken ct, string? logoffStamp)
    {
        if (SetRdpResult != null) return await SetRdpResult(id, start, allowed, ct, logoffStamp).ConfigureAwait(false);
        if (!start) return (false, "请更新 SoulLink 主程序后使用 QQ 注销功能。");
        return (false, await ModuleMessaging.SetRdpAsync(id, true, allowed, ct).ConfigureAwait(false));
    }

    private async Task DeliverRdpReplyAsync(BotConfig config, QqRdpCommands.Reply result, Func<Task> send, CancellationToken ct)
    {
        try
        {
            await send().ConfigureAwait(false);
            result.PromptDelivered?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            string detail = QqTransport.LookupFailure(error);
            SetStatus("QQ RDP 回执发送失败 · " + detail, config);
            LogBus.Warn("QQ RDP 回执发送失败", detail);
        }
    }

    internal BotSession(BotConfig config,CancellationToken lifetime,HttpClient http,Action changed)
        : this(config, lifetime, http, changed, static () => Environment.TickCount64) { }

    internal BotSession(BotConfig config, CancellationToken lifetime, HttpClient http, Action changed, Func<long> clock)
    {
        _config=config;
        _lifetime=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _token=_lifetime.Token;
        _http=http;
        _changed=changed;
        _clock=clock;
        _rdp = new(clock);
    }
    internal void Update(BotConfig config)
    {
        var previous = _config;
        _status = null;
        _config = config;
        _rdp.Clear();
        _privateSelections.Clear();
        _actionScreenshots.Clear();
        _actionPages.Clear();
        _groupSelections.Clear();
        _overviewOffers.Clear();
        _groupChoices.Clear();
        _groupActionPages.Clear();
        if (config.ReceivesCommands && (!previous.ReceivesCommands || !SameScope(previous.Scope, config.Scope)))
            RequestShortcutMenuSync(refreshAfterCurrent: true);
    }

    internal bool TrySuspendForUpdate()
    {
        lock (_menuLock)
        {
            if (!_menuWorker.IsCompleted || _rdp.HasPending || _transport?.TrySuspendForUpdate() == false) return false;
            _menuSuspended = true;
            return true;
        }
    }

    internal void ResumeAfterFailedUpdate()
    {
        lock (_menuLock)
        {
            _menuSuspended = false;
            _transport?.ResumeAfterFailedUpdate();
        }
    }

    internal Task SendBindingReplyAsync(BotConfig saved, QqBindingMatch match, CancellationToken ct)
    {
        if (!Started || _transport is not { } transport || string.IsNullOrWhiteSpace(match.MessageId))
            throw new InvalidOperationException("QQ 机器人未就绪，无法回复绑定消息。");
        string text = match.Recipient.Kind == QqDestinationKind.Group
            ? "SoulLink 已保存本群绑定。" + (match.GroupMemberOpenId is { } member &&
                saved.GroupManagers?.Contains(new(match.Recipient.OpenId, member)) == true
                ? "发送绑定码的成员已设为管理员。" : "可在 SoulLink 的 QQ 设置添加群管理员。")
            : "SoulLink 已绑定当前对话。";
        return transport.SendTextAsync(match.Recipient, text, match.MessageId, ct,
            () => !_token.IsCancellationRequested && ReferenceEquals(_config, saved));
    }

    internal void RequestShortcutMenuSync(bool refreshAfterCurrent = false)
    {
        lock (_menuLock)
        {
            if (_menuSuspended || _token.IsCancellationRequested || !Started || !_config.ReceivesCommands) return;
            if (_menuRunning && !refreshAfterCurrent) return;
            _menuPending = true;
            _shortcutMenu = new(true, false, "正在检查 QQ 私聊菜单…");
            if (!_menuRunning)
            {
                _menuRunning = true;
                _menuWorker = Task.Run(PublishShortcutMenuAsync);
            }
        }
        _changed();
    }

    private async Task PublishShortcutMenuAsync()
    {
        while (true)
        {
            BotConfig expected;
            QqTransport transport;
            lock (_menuLock)
            {
                if (!_menuPending || _token.IsCancellationRequested ||
                    !_config.ReceivesCommands || _transport is not { } current)
                {
                    _menuRunning = false;
                    return;
                }
                _menuPending = false;
                expected = _config;
                transport = current;
            }

            ShortcutMenuState result;
            try
            {
                await transport.SyncShortcutMenuAsync(_token, () => ShortcutMenuIsCurrent(expected),
                    ShortcutScope(expected)).ConfigureAwait(false);
                result = new(false, true, "QQ 平台已确认私聊菜单。");
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested)
            {
                lock (_menuLock) _menuRunning = false;
                return;
            }
            catch (Exception error)
            {
                string detail = error is InvalidOperationException or InvalidDataException
                    ? error.Message : QqTransport.LookupFailure(error);
                result = new(false, false, "QQ 私聊菜单未同步 · " + detail);
            }

            lock (_menuLock)
            {
                if (_menuPending) continue;
                if (_config.ReceivesCommands && SameScope(expected.Scope, _config.Scope)) _shortcutMenu = result;
                else _shortcutMenu = new(false, false, "");
            }
            _changed();
            if (result.Confirmed) LogBus.Info(result.Text);
            else LogBus.Warn(result.Text);
        }
    }

    private bool ShortcutMenuIsCurrent(BotConfig expected)
    {
        bool current() => !_token.IsCancellationRequested && _config.ReceivesCommands && SameScope(expected.Scope, _config.Scope);
        return current() && (expected.Scope is not { } scope ||
            ModuleMessaging.Targets().Any(target => scope.Matches(target.Id, target.User))) && current();
    }

    private static bool SameScope(BotTargetScope? first, BotTargetScope? second) =>
        first == null ? second == null : second != null && first.Matches(second.TargetId, second.TargetUser);
    internal Task<bool> SyncGroupPanelAsync(BotConfig expected, QqDestination group, CancellationToken ct)
    {
        if (!Started || _transport is not { } transport)
            throw new InvalidOperationException("QQ 机器人未启动，请检查设置页的连接状态。");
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
                DispatchAsync,SetStatus,_http,DispatchGroupAsync,AcceptsGroupMessage,gatewayStatus: SetGatewayStatus,
                receiverStatus: SetReceiverStatus, onInteraction: DispatchInteractionAsync);
            _transport.Start(receiveGateway: _config.ReceivesMessages);
            Started=true;
            RequestShortcutMenuSync();
        }
        catch (Exception ex) { SetReceiverStatus("QQ 机器人启动失败 · " + ex.GetType().Name); }
    }

    private void SetStatus(string value) => SetStatus(value, _config);

    private void SetStatus(string value, BotConfig config)
    {
        if (!ReferenceEquals(config, _config) ||
            _status is { } current && ReferenceEquals(current.Config, config) && current.Text == value) return;
        _status = new(config, value);
        if (value.StartsWith("未处理 QQ 群聊 ID 请求：", StringComparison.Ordinal)) LogBus.Warn(value);
        _changed();
    }

    private void SetReceiverStatus(string value)
    {
        if (value == _receiverStatus) return;
        _receiverStatus = value;
        _changed();
    }

    private void SetGatewayStatus(string value)
    {
        if (value == _connectionStatus) return;
        _connectionStatus = value;
        LogBus.Info(value);
        _changed();
    }
    internal async Task StopAsync()
    {
        Task menu;
        lock (_menuLock)
        {
            Started = false;
            _menuPending = false;
            menu = _menuWorker;
        }
        _lifetime.Cancel();
        _rdp.Clear();
        _privateSelections.Clear();
        _actionScreenshots.Clear();
        _actionPages.Clear();
        _groupSelections.Clear();
        _overviewOffers.Clear();
        _groupChoices.Clear();
        _groupActionPages.Clear();
        await Task.WhenAll(menu, _transport?.StopAsync() ?? Task.CompletedTask).ConfigureAwait(false);
        _transport=null;
        _lifetime.Dispose();
    }
    internal static bool Has(BotConfig config,string openId,MessagingTarget target,BotPermission permission) =>
        config.ReceivesCommands && config.AllowsTarget(target.Id, target.User) &&
        (config.IsPrivateManager(openId) || config.HasLegacyPrivatePermission(openId, target.Id, target.User, permission));
    private bool AcceptsGroupMessage(QqGroupSender sender, string text) =>
        !_token.IsCancellationRequested && _config.AcceptsGroupMessage(sender, text);
    private MessagingTarget[] GroupTargets(BotConfig config, QqGroupSender sender) =>
        _token.IsCancellationRequested || !config.AllowsGroup(sender) ? [] : ModuleMessaging.Targets().Where(target => target.Id != QuickActionPlan.PrimaryId &&
            config.HasGroupRdpPermission(sender, target.Id, target.User)).ToArray();
    private static bool SameTarget(MessagingTarget left, MessagingTarget right) => left.Id == right.Id &&
        string.Equals(left.User, right.User, StringComparison.OrdinalIgnoreCase);
    private static bool SameSelectedTarget(MessagingTarget left, MessagingTarget right) =>
        SameTarget(left, right) && left.RdpTargetStamp == right.RdpTargetStamp;
    private static bool TargetStillExists(MessagingTarget expected) => ModuleMessaging.Targets().Any(t => SameTarget(t, expected));
    private static string SessionStatus(MessagingTarget target) =>
        target.Name + " · " + (target.Online ? "在线" : "离线");
    private static MessagingTarget? Resolve(MessagingTarget[] targets,string entry)
    {
        var exact = targets.Where(t => t.Id == entry).ToArray();
        if (exact.Length == 1) return exact[0];
        var matches = targets.Where(t => string.Equals(t.Name, entry, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.User, entry, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static (string Command, string Argument) ParseCommand(string raw)
    {
        var words = QqCommandText.Normalize(raw).Split([' ','\t','\n','　'], 2,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words is ["启动" or "注销" or "重启", var suffix])
        {
            var restart = suffix.Split([' ', '\t', '\n', '　'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (restart.FirstOrDefault()?.Equals("RDP", StringComparison.OrdinalIgnoreCase) == true)
                return (words[0] + "RDP", restart.ElementAtOrDefault(1) ?? "");
        }
        string command = words.FirstOrDefault() ?? "";
        if (command.EndsWith("RDP", StringComparison.OrdinalIgnoreCase)) command = command[..^3] + "RDP";
        return (command, words.ElementAtOrDefault(1) ?? "");
    }
    private static string ResolveRdpCommand(BotConfig config, string command, string arg) =>
        config.Scope != null && arg.Length == 0 ? command switch
        {
            "启动本会话" => "启动RDP",
            "注销本会话" => "注销RDP",
            "重启本会话" => "重启RDP",
            _ => command,
        } : command;

    private async Task ReplyPublicCommandAsync(Func<Task> reply, string channel, string kind, BotConfig config, CancellationToken ct)
    {
        try
        {
            await reply().ConfigureAwait(false);
            LogBus.Info($"QQ {channel} {kind} 回复已确认");
            if (!ct.IsCancellationRequested) SetStatus($"QQ {channel} {kind} 回复已发送。", config);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            string detail = QqTransport.LookupFailure(error);
            LogBus.Warn($"QQ {channel} {kind} 回复失败", detail);
            SetStatus($"QQ {channel} {kind} 回复失败 · {detail}", config);
        }
    }

    private static string PrivateHelp(BotConfig config, string openId)
    {
        var lines = new List<string>
        {
            "SoulLink 私聊指令",
            "我的ID：查看自己的机器人用户标识（OpenID）。",
            "绑定私聊：在 SoulLink 的 QQ 设置点「生成绑定 ID」，在 60 秒内把它发到本私聊。",
        };
        if (!CanUsePrivateManagement(config, openId))
        {
            if (IsPrivateRecipient(config, openId)) lines.Add(PrivateManagementHelp(config, openId));
            return string.Join("\n", lines);
        }
        var targets = PrivateTargets(config, openId);
        if (targets.Length == 0)
        {
            lines.Add("暂无可用的已授权会话，请检查 SoulLink 的管理范围。");
            return string.Join("\n", lines);
        }
        bool Can(BotPermission permission) => targets.Any(target => Has(config, openId, target, permission));
        bool screenshots = Can(BotPermission.Screenshot), actions = Can(BotPermission.Actions);
        bool rdp = targets.Any(target => target.Id != QuickActionPlan.PrimaryId && Has(config, openId, target, BotPermission.Rdp));
        lines.Add(config.Scope == null ? "选择会话：点聊天底部「选会话」。状态：查看已选会话。" :
            "当前会话：查看已指定的会话。");
        lines.Add("配置组状态 / 运行概况：发送当前会话的图片，也可在指令后指定会话名。");
        if (screenshots)
            lines.Add(config.Scope == null ? "截图：查看已选会话。也可发送「截图 会话名或ID」。" : "截图：查看当前会话截图。");
        if (actions)
            lines.Add("快捷动作：查看所选会话的动作。发送「执行 动作名」运行它。");
        if (rdp && config.Scope == null)
        {
            lines.Add("启动RDP / 注销RDP / 重启RDP：操作已选会话，也可在指令后指定会话名称或 ID。");
            lines.Add("确认注销 / 确认重启：收到提示后，在原对话于 60 秒内确认。");
        }
        else if (rdp) AddRdpHelp(lines, scoped: true);
        return string.Join("\n", lines);
    }

    private static bool IsPrivateRecipient(BotConfig config, string openId) =>
        config.Bindings.Any(binding => binding.Recipient == new QqDestination(QqDestinationKind.Personal, openId));

    private static bool CanUsePrivateManagement(BotConfig config, string openId)
    {
        const BotPermission commands = BotPermission.Screenshot | BotPermission.Actions | BotPermission.Rdp;
        return config.IsPrivateManager(openId) || config.Grants.Any(grant => grant.OpenId == openId &&
            (grant.Permissions & commands) != 0 && config.AllowsTarget(grant.TargetId, grant.TargetUser));
    }

    private static MessagingTarget[] PrivateTargets(BotConfig config, string openId)
    {
        var pictures = ScreenshotTargets().Where(target => Has(config, openId, target, BotPermission.Screenshot)).ToArray();
        var pictureIds = pictures.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        return ModuleMessaging.Targets().Where(target => pictureIds.Contains(target.Id) || Has(config, openId, target, BotPermission.Actions) ||
                target.Id != QuickActionPlan.PrimaryId && Has(config, openId, target, BotPermission.Rdp))
            .Concat(pictures).DistinctBy(target => target.Id).ToArray();
    }

    private static string PrivateManagementHelp(BotConfig config, string openId) => IsPrivateRecipient(config, openId)
        ? "此私聊已绑定通知接收，尚无会话管理权限。请在 SoulLink 的 QQ 设置将此接收方设为管理员，或检查旧版会话授权。"
        : "此私聊还没有会话管理权限。请在 SoulLink 的 QQ 设置点「生成绑定 ID」，再把绑定 ID 发到本私聊，或请管理员授权。";

    private static bool IsPrivateManagementCommand(string command) => command is "选择会话" or "会话" or "状态" or "当前会话" or
        "截图" or "动作列表" or "执行" or "启动本会话" or "注销本会话" or "重启本会话" or "配置组状态" or "运行概况" or "运行卡片"
        || QqRdpCommands.Handles(command) || IsPickerCommand(command);

    private static bool TryChoiceNumber(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static MessagingTarget? CurrentChoice(MessagingTarget[] targets, MessagingTarget? choice) =>
        choice != null && targets.Where(target => SameSelectedTarget(target, choice)).Take(2).ToArray() is [var target] ? target : null;

    private string GroupHelp(BotConfig config, QqGroupSender sender)
    {
        var lines = new List<string>
        {
            "SoulLink 群聊菜单",
        };
        if (!config.AllowsGroup(sender))
        {
            lines.Add("本群尚未绑定。在 SoulLink 的 QQ 设置点「生成绑定 ID」，在 60 秒内 @机器人发送该 ID。");
            lines.Add("我的ID：查看自己的群成员标识。");
            return string.Join("\n", lines);
        }
        lines.Add("本群已绑定。");
        if (config.GroupManagers?.Contains(sender) == true)
            lines.Add("截图到本群 / 快捷动作 / 配置组状态 / 运行概况：使用当前会话，结果发到本群。");
        // Group replies can be read by everyone, including when a manager asks for help.
        if (GroupTargets(config, sender).Length != 0)
        {
            lines.Add(config.Scope != null ? "当前会话：查看已指定的会话状态。" : "选会话：查看并切换你有权操作的会话。");
            lines.Add("RDP：展开启动、重启和注销。");
            AddRdpHelp(lines, config.Scope != null);
        }
        else if (config.GroupManagers?.Contains(sender) == true)
            lines.Add("你是本群管理员，当前没有可操作的 RDP 会话。请检查机器人的管理范围。");
        else
            lines.Add("当前成员没有可用的群聊管理权限。请在 SoulLink 的 QQ 设置核对群管理员或会话授权。");
        lines.Add("我的ID：查看自己的群成员标识。");
        return string.Join("\n", lines);
    }

    private static void AddRdpHelp(List<string> lines, bool scoped)
    {
        lines.Add(scoped ? "启动本会话 / 重启本会话 / 注销本会话：操作已指定的会话。" :
            "启动RDP / 重启RDP / 注销RDP：按提示指定有权限的会话。");
        lines.Add("确认注销 / 确认重启：收到提示后，在原对话于 60 秒内确认。");
    }

    private async Task DispatchGroupAsync(QqGroupSender sender, string raw, string messageId, CancellationToken request)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_token, request);
        var ct = life.Token;
        var config = _config;
        bool CanReply() => !ct.IsCancellationRequested && ReferenceEquals(_config, config) && config.AcceptsGroupMessage(sender, raw);
        if (raw.Length > 512 || _transport is not { } api || !CanReply()) return;
        var (command, arg) = ParseCommand(raw);
        var destination = new QqDestination(QqDestinationKind.Group, sender.GroupOpenId);
        Task Reply(string text) => api.SendTextAsync(destination, text, messageId, ct, CanReply);
        bool CanManageGroup() => CanReply() && config.GroupManagers?.Contains(sender) == true;
        Task Card(string title, QqTransport.ChoiceButton[][] rows, Func<bool> allowed, string fallback) =>
            api.SendGroupChoicesAsync(destination, title, messageId, rows, ct, allowed, fallback);
        static QqTransport.ChoiceButton Button(string label, string command) => new(label, command, SendCommand: true);
        MessagingTarget[] Selectable() => CanManageGroup()
            ? ModuleMessaging.Targets().Where(target => config.AllowsTarget(target.Id, target.User)).ToArray()
            : GroupTargets(config, sender);
        bool CanSelect(MessagingTarget target) => CanReply() && CurrentChoice(Selectable(), target) != null;

        Task ReplyGroupMenuAsync(MessagingTarget? chosen = null)
        {
            _groupSelections.TryGetValue(sender, out var saved);
            var current = chosen ?? CurrentChoice(Selectable(), saved);
            string heading = current == null ? "SoulLink 群聊菜单" : $"已选择 {SessionStatus(current)}。";
            string help = current == null ? GroupHelp(config, sender) : heading + "\n" + GroupHelp(config, sender);
            var eligible = GroupTargets(config, sender);
            bool showRdp = current == null ? eligible.Length != 0 : CurrentChoice(eligible, current) != null;
            bool groupManager = CanManageGroup();
            if (!showRdp && !groupManager) return Reply(help);

            var rows = new List<QqTransport.ChoiceButton[]>
            {
                config.Scope == null ? [Button("选会话", "选会话"), Button("当前会话", "当前会话")]
                    : [Button("当前会话", "当前会话")]
            };
            if (groupManager) rows.Add([Button("截图到本群", "截图到本群"), Button("快捷动作", "快捷动作")]);
            if (groupManager) rows.Add([Button("配置组状态", "配置组状态"), Button("运行概况", "运行概况")]);
            rows.Add(showRdp ? [Button("RDP", "RDP"), Button("我的 ID", "我的ID")] : [Button("我的 ID", "我的ID")]);
            bool CanShowControls() => CanReply() && (!groupManager || CanManageGroup()) && (current == null || CanSelect(current))
                && (!showRdp || (current == null ? GroupTargets(config, sender).Length != 0
                    : CurrentChoice(GroupTargets(config, sender), current) != null));
            return Card(heading, rows.ToArray(), CanShowControls, help);
        }
        try
        {
            if (QqCommandText.IsIdentityRequest(raw))
            {
                await ReplyPublicCommandAsync(() => Reply("你的本群机器人用户标识（成员 OpenID）\n" + sender.MemberOpenId), "群聊", "ID", config, ct);
                return;
            }
            if (QqCommandText.IsHelpRequest(raw))
            {
                await ReplyPublicCommandAsync(() => ReplyGroupMenuAsync(), "群聊", "菜单", config, ct);
                return;
            }
            var targets = GroupTargets(config, sender);
            var owner = new QqCommandOwner(sender.GroupOpenId, sender.MemberOpenId);
            bool StillAllowed(MessagingTarget expected) => GroupTargets(config, sender).Any(t => SameSelectedTarget(t, expected)) && CanReply();
            var selectable = Selectable();
            _groupSelections.TryGetValue(sender, out var previous);
            var activeChoice = CurrentChoice(selectable, previous);
            var selected = CurrentChoice(targets, activeChoice) ?? (activeChoice == null && targets is [var only] ? only : null);
            if (previous != null && activeChoice == null) _groupSelections.TryRemove(sender, out _);

            if (command is "选会话" or "选择会话" or "会话列表" or "群会话按钮" or "群会话翻页")
            {
                await HandleGroupSelectionAsync(config, sender, command, arg, selectable, CanSelect, Reply,
                    (heading, rows, fallback, allowed) => Card(heading, rows, allowed, fallback), ReplyGroupMenuAsync);
                return;
            }
            if (command == "当前会话")
            {
                var current = activeChoice ?? (selectable is [var sole] ? sole : null);
                if (current != null && CanSelect(current)) await Reply(SessionStatus(current));
                else await Reply(selectable.Length == 0 ? "你在此对话中没有获准操作的 RDP 会话。" : "尚未选定会话，请 @机器人 发送「选会话」。");
                return;
            }
            if (command is "配置组状态" or "运行概况" or "运行卡片")
            {
                if (!CanManageGroup()) { await Reply("在群里查看运行数据需要 SoulLink 的群管理员权限。"); return; }
                var target = activeChoice ?? (selectable is [var sole] ? sole : null);
                await ReplyOverviewAsync(owner, command, arg, selectable, target, api, destination, messageId, ct,
                    item => CanManageGroup() && CanSelect(item), Reply,
                    () => HandleGroupSelectionAsync(config, sender, "选会话", "", selectable, CanSelect, Reply,
                        (heading, rows, fallback, allowed) => Card(heading, rows, allowed, fallback), ReplyGroupMenuAsync));
                return;
            }
            if (command.Equals("RDP", StringComparison.OrdinalIgnoreCase) && arg.Length == 0)
            {
                if (targets.Length == 0) { await Reply("你在此群没有获准操作的 RDP 会话。"); return; }
                bool scoped = config.Scope != null;
                string title = selected == null ? "RDP · 请先选择会话" : "RDP · " + SessionStatus(selected);
                var rows = new List<QqTransport.ChoiceButton[]>();
                if (selected == null) rows.Add([Button("选会话", "选会话")]);
                rows.Add([Button("启动 RDP", scoped ? "启动本会话" : "启动RDP"),
                    Button("重启 RDP", scoped ? "重启本会话" : "重启RDP")]);
                rows.Add([Button("注销 RDP", scoped ? "注销本会话" : "注销RDP"), Button("返回菜单", "菜单")]);
                await Card(title, rows.ToArray(), () => CanReply() && GroupTargets(config, sender).Length != 0,
                    title + "\n" + (scoped ? "启动本会话 / 重启本会话 / 注销本会话" : "启动RDP / 重启RDP / 注销RDP"));
                return;
            }
            if (command is "截图" or "截图到本群" or "快捷动作" or "动作列表" or "群动作按钮" or "群动作翻页" or "群动作")
            {
                await HandleGroupToolsAsync(config, sender, command, arg, activeChoice, api, destination, messageId, ct,
                    CanManageGroup, Reply, Card);
                return;
            }
            command = ResolveRdpCommand(config, command, arg);
            if (!QqRdpCommands.Handles(command)) return;
            if (command == "注销RDP" && ReadLogoffStamp == null)
            {
                await Reply("请更新 SoulLink 主程序后使用 QQ 注销功能。");
                return;
            }
            if (arg.Length == 0 && config.Scope == null && (command is "启动RDP" or "重启RDP" or "注销RDP"))
            {
                if (selected != null) arg = selected.Id;
                else if (targets.Length > 0)
                {
                    await HandleGroupSelectionAsync(config, sender, "选会话", "", targets, StillAllowed, Reply,
                        (heading, rows, fallback, allowed) => Card(heading, rows, allowed, fallback),
                        ReplyGroupMenuAsync, "请先选择会话，选中后会打开功能菜单。");
                    return;
                }
            }
            var result = await _rdp.ExecuteAsync(owner, command, arg,
                targets, StillAllowed, id => ReadLogoffStamp?.Invoke(id), RunRdpAsync, ct, config.Scope != null,
                ReadRestartStamp, RestartRdpResult).ConfigureAwait(false);
            bool CanSendResult() => CanReply() && (result.Target == null || StillAllowed(result.Target));
            if (CanSendResult())
            {
                string text = result.StartupCompleted
                    ? result.Text + "\n如需截图，请在已获截图授权的私聊发送「截图」。"
                    : result.Text;
                await DeliverRdpReplyAsync(config, result, () => api.SendTextAsync(destination, text, messageId, ct, CanSendResult), ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("QQ群会话指令失败 · " + ex.GetType().Name, config);
            if (CanReply()) await Reply("操作未确认，请检查目标会话状态和本群授权。");
        }
    }
    private Task DispatchAsync(string openId, string text, string messageId, CancellationToken ct) =>
        DispatchPrivateAsync(openId, text, messageId, ct, interaction: false);

    private Task DispatchInteractionAsync(string openId, string text, string eventId, CancellationToken ct) =>
        DispatchPrivateAsync(openId, text, eventId, ct, interaction: true);

    private async Task DispatchPrivateAsync(string openId, string text, string messageId, CancellationToken ct, bool interaction)
    {
        var config = _config;
        if (!config.ReceivesCommands) return;
        try { await HandleAsync(config, openId, text, messageId, ct, interaction).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("指令处理失败 · "+ex.GetType().Name, config);
            bool CanReply() => !_token.IsCancellationRequested &&
                ModuleMessaging.Targets().Any(t => Has(config, openId, t, BotPermission.None)) && ReferenceEquals(_config, config);
            if (_transport is { } api && CanReply())
                await api.SendTextAsync(new(QqDestinationKind.Personal, openId),
                    "操作未完成，请检查会话在线状态、授权和机器人状态。", messageId, ct, CanReply, interaction: interaction).ConfigureAwait(false);
        }
    }
    private async Task HandleAsync(BotConfig config, string openId, string raw, string messageId, CancellationToken request, bool interaction)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_token,request);
        var ct=life.Token;
        var api=_transport ?? throw new OperationCanceledException();
        bool CanReply() => !ct.IsCancellationRequested && ReferenceEquals(_config, config);
        var destination = new QqDestination(QqDestinationKind.Personal, openId);
        Task Reply(string text, int msgSeq = 1) => api.SendTextAsync(destination, text, messageId, ct, CanReply, msgSeq, interaction);
        if (raw.Length > 512 || !CanReply()) return;
        var (command, arg) = ParseCommand(raw);
        bool actionShotReply = command is "动作截图按钮" or "5秒后截图" or "10秒后截图";
        bool actionPickerReply = command is "快捷动作按钮" or "快捷动作翻页" or "动作下一页" or "执行第";
        bool standaloneSelection = command is "选择会话" or "会话";
        if (arg.Length != 0 && command is ("会话列表" or "选择第1项" or "选择第2项" or "会话下一页" or "确认选择")) return;
        if (command is "选择第1项" or "选择第2项" or "确认选择")
        {
            if (CanUsePrivateManagement(config, openId)) await Reply("这个旧菜单已停用，请点底部「选会话」或发送「选择会话」。");
            return;
        }
        _privateSelections.TryGetValue(openId, out var selection);
        if (!ReferenceEquals(selection?.Config, config)) selection = null;
        var pending = selection?.Pending;
        if (command is "会话按钮" or "会话翻页" && (pending == null || pending.Expires <= _clock() ||
            (command == "会话按钮" ? !TryInlinePicker(arg, pending.Nonce, out _) : arg != pending.Nonce)))
        {
            if (CanUsePrivateManagement(config, openId)) await Reply("该会话按钮已失效，请重新打开会话列表。");
            return;
        }
        if (!actionShotReply && !actionPickerReply && selection != null && pending != null &&
            !_privateSelections.TryUpdate(openId, selection with { Pending = null }, selection)) pending = null;
        if (QqCommandText.IsIdentityRequest(raw))
        {
            await ReplyPublicCommandAsync(() => Reply("你的机器人用户标识（OpenID）\n" + openId), "私聊", "ID", config, ct);
            return;
        }
        if (QqCommandText.IsHelpRequest(raw))
        {
            string help = PrivateHelp(config, openId);
            await ReplyPublicCommandAsync(() => CanUsePrivateManagement(config, openId) && PrivateTargets(config, openId).Length > 0
                ? api.SendPrivateChoicesAsync(openId, help, messageId,
                    [[new("配置组状态", "配置组状态", SendCommand: true), new("运行概况", "运行概况", SendCommand: true)]],
                    ct, () => CanReply() && CanUsePrivateManagement(config, openId), fallbackText: help, interaction: interaction)
                : Reply(help),
                "私聊", "菜单", config, ct);
            return;
        }
        if (!CanUsePrivateManagement(config, openId))
        {
            if (IsPrivateManagementCommand(command)) await Reply(PrivateManagementHelp(config, openId));
            return;
        }
        if (standaloneSelection)
        {
            if (pending?.Purpose != ChoicePurpose.Select || !TryChoiceNumber(arg, out _)) pending = null;
            _actionPages.TryRemove(openId, out _);
            _actionScreenshots.TryRemove(openId, out _);
            _rdp.Cancel(new(null, openId));
        }
        if (arg.Length == 0 && command is ("取消" or "取消选择" or "取消截图"))
        {
            bool cancelledLogoff = command == "取消" && _rdp.Cancel(new(null, openId));
            await Reply(pending == null && !cancelledLogoff ? "当前没有等待选择或确认的请求。" : "已取消本次请求。需要时请重新发送指令。");
            return;
        }
        bool expired = pending != null && pending.Expires <= _clock();
        if (expired) pending = null;
        bool numberReply = arg.Length == 0 && TryChoiceNumber(command, out _);
        if (numberReply && (config.Scope != null || pending == null))
        {
            if (expired) await Reply("会话选择已超时，请重新发送原指令。");
            return;
        }
        var targets = PrivateTargets(config, openId);
        var selected = targets is [var single] ? single : config.Scope == null ? CurrentChoice(targets, selection?.Selected) : null;
        if (selection is { Selected: not null } && selected == null) _privateSelections.TryRemove(openId, out _);
        const string noTargets = "暂无可用的已授权会话，请检查 SoulLink 的管理范围及会话授权。";
        Task Choices(MessagingTarget[] available, string hint = "", ChoicePurpose purpose = ChoicePurpose.Select,
            PendingChoice? page = null, bool textOnly = false) =>
            available.Length == 0 ? Reply(noTargets) : OfferPrivateTargetsAsync(config, openId, available, selected,
                (text, fallback, buttons, current) => textOnly
                    ? api.SendTextAsync(destination, fallback, messageId, ct, current, interaction: interaction)
                    : api.SendPrivateChoicesAsync(openId, text, messageId, buttons, ct, current, fallbackText: fallback, interaction: interaction),
                Allowed, hint, purpose, page);

        bool Allowed(MessagingTarget target, BotPermission permission) =>
            Has(config, openId, target, permission) && CanReply() && (permission switch
            {
                BotPermission.Screenshot => ScreenshotTargets(),
                BotPermission.None => PrivateTargets(config, openId),
                _ => ModuleMessaging.Targets(),
            }).Any(current => SameSelectedTarget(current, target));

        MessagingTarget[] RdpTargets() => ModuleMessaging.Targets().Where(target => target.Id != QuickActionPlan.PrimaryId &&
            Has(config, openId, target, BotPermission.Rdp)).ToArray();

        MessagingTarget[] ChoiceTargets(ChoicePurpose purpose) => purpose switch
        {
            ChoicePurpose.Screenshot => ScreenshotTargets().Where(target => Allowed(target, BotPermission.Screenshot)).ToArray(),
            ChoicePurpose.Restart => RdpTargets(),
            ChoicePurpose.Actions => targets.Where(target => Allowed(target, BotPermission.Actions)).ToArray(),
            _ => targets,
        };

        bool CanRunOn(string id) => targets.Any(target => target.Id == id && Allowed(target, BotPermission.Actions));

        MessagingAction[] AvailableActions() => ModuleMessaging.Actions()
            .Where(action => action.Targets.Length > 0 && action.Targets.All(CanRunOn)).ToArray();

        async Task ReplyActions(MessagingTarget target, string heading, int page = 0, bool textOnly = false)
        {
            var actions = AvailableActions().Where(action => action.Targets.Contains(target.Id)).ToArray();
            if (actions.Length == 0)
            {
                _actionPages.TryRemove(openId, out _);
                await api.SendTextAsync(destination, heading + "此会话暂无已授权的快捷动作。",
                    messageId, ct, () => Allowed(target, BotPermission.Actions), interaction: interaction);
                return;
            }

            int pages = (actions.Length + ActionPageSize - 1) / ActionPageSize;
            page %= pages;
            var items = actions.Skip(page * ActionPageSize).Take(ActionPageSize).ToArray();
            var labels = items.Select(action => Compact(action.Name, 24)).ToArray();
            foreach (var group in labels.Select((label, index) => (Label: label, Index: index)).GroupBy(item => item.Label))
                if (group.Count() > 1)
                    foreach (var item in group) labels[item.Index] = $"{item.Index + 1}. {item.Label}";
            foreach (var entry in _actionPages)
                if (entry.Value.Expires <= _clock()) _actionPages.TryRemove(entry);
            var offered = new ActionPage(config, target, items, page, ChoiceNonce(), _clock() + 120_000, textOnly);
            var rows = labels.Select((label, index) => new QqTransport.ChoiceButton(
                label, $"快捷动作按钮 {offered.Nonce}.{index + 1}", SendCommand: true)).Chunk(2).ToList();
            var text = heading + (pages == 1 ? "请选择要执行的快捷动作" : $"请选择要执行的快捷动作（{page + 1}/{pages}）");
            var fallback = text + "\n" + string.Join("\n", items.Select((item, index) => $"{index + 1}. {Compact(item.Name, 55)}"))
                + "\n发送「执行第 1」以执行第 1 项。";
            if (pages > 1)
            {
                rows.Add([new("下一页", "快捷动作翻页 " + offered.Nonce, SendCommand: true)]);
                fallback += "发送「动作下一页」可翻页。";
            }
            bool CanShow() => Allowed(target, BotPermission.Actions) && items.All(action => action.Targets.All(CanRunOn));
            if (textOnly)
                await api.SendTextAsync(destination, fallback.TruncateForQq(), messageId, ct, CanShow, interaction: interaction);
            else
                await api.SendPrivateChoicesAsync(openId, text.TruncateForQq(), messageId, rows.ToArray(), ct, CanShow,
                    fallbackText: fallback.TruncateForQq(), interaction: interaction);
            if (CanReply()) _actionPages[openId] = offered;
        }

        Task ReplyForTarget(MessagingTarget target, string text) => api.SendTextAsync(new(QqDestinationKind.Personal, openId),
            text, messageId, ct, () => Allowed(target, BotPermission.None), interaction: interaction);

        async Task ReplyScreenshotAsync(MessagingTarget target, bool afterStart = false, string? restartedLogin = null,
            CancellationToken? captureToken = null)
        {
            var replyToken = captureToken ?? ct;
            int imageSequence = afterStart ? 2 : 1;
            bool StillAllowed() => !replyToken.IsCancellationRequested && Allowed(target, BotPermission.Screenshot)
                && (!captureToken.HasValue || Allowed(target, BotPermission.Actions)) && (!afterStart || Allowed(target, BotPermission.Rdp))
                && (restartedLogin == null || ReadRestartStamp?.Invoke(target.Id) == restartedLogin);
            string failure;
            try
            {
                if (StillAllowed())
                {
                    var capture = afterStart ? CaptureStartup : ModuleMessaging.CaptureAsync;
                    var jpeg = await capture(target.Id, StillAllowed, replyToken).ConfigureAwait(false);
                    if (StillAllowed())
                    {
                        await api.SendImageAsync(openId, jpeg, messageId, replyToken, StillAllowed, imageSequence, interaction).ConfigureAwait(false);
                        LogBus.Info(afterStart ? "QQ 私聊启动截图回复已确认" : "QQ 私聊截图回复已确认");
                        return;
                    }
                }
                failure = "会话或截图授权已变化，未发送截图。";
            }
            catch (OperationCanceledException) when (replyToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                failure = QqTransport.ScreenshotFailure(error);
                SetStatus(failure, config);
                LogBus.Warn("QQ 私聊截图未送达", failure);
            }
            if (CanReply() && !replyToken.IsCancellationRequested)
                await api.SendTextAsync(destination, afterStart
                    ? (restartedLogin != null ? "RDP 已重启，首张截图未送达。" : "RDP 已启动，首张截图未送达。") + failure
                    : failure, messageId, replyToken, CanReply, imageSequence + 1, interaction);
        }

        async Task SendDelayedScreenshotAsync(MessagingTarget target, int seconds)
        {
            using var delayed = CancellationTokenSource.CreateLinkedTokenSource(_token, request);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), delayed.Token).ConfigureAwait(false);
                await ReplyScreenshotAsync(target, captureToken: delayed.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (delayed.IsCancellationRequested || !CanReply()) { }
            catch (Exception error) { LogBus.Warn("QQ 延时截图回复未送达", QqTransport.ScreenshotFailure(error)); }
        }

        if (actionShotReply)
        {
            int seconds = command switch { "5秒后截图" when arg.Length == 0 => 5, "10秒后截图" when arg.Length == 0 => 10, _ => 0 };
            if (_actionScreenshots.TryGetValue(openId, out var offer) && ReferenceEquals(offer.Config, config)
                && offer.Expires > _clock())
            {
                if (command == "动作截图按钮")
                    seconds = arg == offer.Nonce + ".5" ? 5 : arg == offer.Nonce + ".10" ? 10 : 0;
                if (seconds != 0 && _actionScreenshots.TryRemove(new(openId, offer)))
                {
                    if (Allowed(offer.Target, BotPermission.Actions) && Allowed(offer.Target, BotPermission.Screenshot))
                        _ = SendDelayedScreenshotAsync(offer.Target, seconds);
                    else await Reply("会话或截图授权已变化，未发送截图。");
                    return;
                }
            }
            await Reply("截图选项已失效。");
            return;
        }

        async Task ReplyRdpResultAsync(string operation, string argument, MessagingTarget[] permitted)
        {
            bool CanControl(MessagingTarget target) => Allowed(target, BotPermission.Rdp);
            var result = await _rdp.ExecuteAsync(new(null, openId), operation, argument, permitted, CanControl,
                id => ReadLogoffStamp?.Invoke(id), RunRdpAsync, ct, config.Scope != null, ReadRestartStamp, RestartRdpResult);
            bool CanSendResult() => CanReply() && (result.Target == null || CanControl(result.Target));
            if (!CanSendResult()) return;
            var started = result.StartupCompleted ? result.Target : null;
            bool sendPicture = started != null && Allowed(started, BotPermission.Screenshot);
            string? restartedLogin = result.Restarted && sendPicture ? ReadRestartStamp?.Invoke(started!.Id) : null;
            if (result.Restarted && restartedLogin == null) sendPicture = false;
            string text = started != null && !sendPicture ? result.Text + (Has(config, openId, started, BotPermission.Screenshot)
                ? "\n此会话暂无法截图。" : "\n此会话未授权在本私聊发送截图。") : result.Text;
            await DeliverRdpReplyAsync(config, result, () => result.ConfirmButton is { } confirm
                ? api.SendPrivateChoicesAsync(openId, text, messageId,
                    [[new(confirm.StartsWith("确认重启 ", StringComparison.Ordinal) ? "确认重启" : "确认注销", confirm, SendCommand: true)]],
                    ct, CanSendResult, interaction: interaction)
                : api.SendTextAsync(destination, text, messageId, ct, CanSendResult, msgSeq: 1, interaction: interaction), ct)
                .ConfigureAwait(false);
            if (sendPicture) await ReplyScreenshotAsync(started!, afterStart: true, restartedLogin: restartedLogin);
        }

        if (command is "选择会话" or "会话" || numberReply || IsPickerCommand(command))
        {
            if (config.Scope != null || targets.Length == 1 && pending == null)
            {
                string direct = config.Scope != null ? "此机器人已指定会话，无需选择。" : "当前只有一个可用会话，无需选择。";
                if (selected == null) await Reply(noTargets);
                else await ReplyForTarget(selected, $"{direct}\n{SessionStatus(selected)}");
                return;
            }
            if (command == "会话列表")
            {
                var purposeForText = pending?.Purpose ?? ChoicePurpose.Select;
                await Choices(ChoiceTargets(purposeForText), pending?.Hint ?? "", purposeForText, textOnly: true);
                return;
            }
            if (command is "下一页" or "会话下一页" or "会话翻页")
            {
                if (pending == null) { await Reply("请先打开「选会话」。"); return; }
                var permitted = ChoiceTargets(pending.Purpose);
                BotPermission pagePermission = ChoicePermission(pending.Purpose);
                var refreshed = pending.Eligible.Select(target => CurrentOffered(permitted, target))
                    .OfType<MessagingTarget>().Where(target => Allowed(target, pagePermission)).ToArray();
                if (refreshed.Length != pending.Eligible.Length)
                {
                    await Reply("会话列表已变化，请重新打开会话列表。");
                    return;
                }
                await Choices(refreshed, pending.Hint, pending.Purpose,
                    pending with { Eligible = refreshed, Page = (pending.Page + 1) % pending.Pages, Nonce = ChoiceNonce() },
                    textOnly: !interaction && command != "会话翻页");
                return;
            }
            string choice = numberReply ? command : arg;
            if (choice.Length == 0 && !IsPickerCommand(command))
            {
                await Choices(targets);
                return;
            }
            var purpose = numberReply || IsPickerCommand(command)
                ? pending?.Purpose ?? ChoicePurpose.Select : ChoicePurpose.Select;
            BotPermission permission = ChoicePermission(purpose);
            var available = ChoiceTargets(purpose);
            MessagingTarget? chosen;
            if (command == "会话按钮")
                chosen = pending != null && TryInlinePicker(arg, pending.Nonce, out int index)
                    ? CurrentOffered(available, pending.Visible.ElementAtOrDefault(index - 1)) : null;
            else if (TryChoiceNumber(choice, out int number))
                chosen = pending != null && number > 0 && number <= pending.Visible.Length
                    ? CurrentOffered(available, pending.Visible[number - 1]) : null;
            else if (purpose != ChoicePurpose.Select)
                chosen = CurrentOffered(available, Resolve(pending!.Eligible, choice));
            else chosen = Resolve(targets, choice);
            if (chosen == null || !Allowed(chosen, permission))
            {
                await Choices(targets, purpose switch
                {
                    ChoicePurpose.Screenshot => "所选会话已变化或不可用。本次截图请求已取消，请重新发送「截图」。",
                    ChoicePurpose.Status => "所选会话已变化或不可用。本次状态请求已取消，请重新发送「状态」。",
                    ChoicePurpose.Restart => "所选会话或 RDP 授权已变化。本次重启已取消，请重新发送「重启RDP」。",
                    ChoicePurpose.Actions => "所选会话或快捷动作授权已变化，请重新打开「快捷动作」。",
                    _ => "所选会话不可用或不唯一，请从当前列表重新选择。"
                });
                return;
            }
            if (selected == null || !SameSelectedTarget(selected, chosen)) _rdp.Cancel(new(null, openId));
            _actionPages.TryRemove(openId, out _);
            _privateSelections[openId] = new(config, chosen, null);
            if (purpose == ChoicePurpose.Screenshot) await ReplyScreenshotAsync(chosen);
            else if (purpose == ChoicePurpose.Status) await ReplyForTarget(chosen, SessionStatus(chosen));
            else if (purpose == ChoicePurpose.Restart) await ReplyRdpResultAsync("重启RDP", chosen.Id, available);
            else if (purpose == ChoicePurpose.Actions)
                await ReplyActions(chosen, $"已选择 {SessionStatus(chosen)}。\n");
            else
                await api.SendPrivateChoicesAsync(openId, $"已选择 {SessionStatus(chosen)}。", messageId,
                    [[new("配置组状态", "配置组状态", SendCommand: true), new("运行概况", "运行概况", SendCommand: true)],
                     [new("返回菜单", "菜单", SendCommand: true)]], ct,
                    () => Allowed(chosen, BotPermission.None), interaction: interaction);
            return;
        }
        if (command is "配置组状态" or "运行概况" or "运行卡片")
        {
            await ReplyOverviewAsync(new(null, openId), command, arg, targets, selected, api, destination, messageId, ct,
                item => Allowed(item, BotPermission.None), text => Reply(text), () => Choices(targets), interaction);
            return;
        }
        if (command is "状态" or "当前会话")
        {
            var statusTarget = arg.Length == 0 ? selected : Resolve(targets, arg);
            if (statusTarget == null || !Allowed(statusTarget, BotPermission.None))
            {
                if (config.Scope != null)
                    await Reply(arg.Length == 0 ? noTargets : "无法确认该会话或相应授权。");
                else await Choices(targets, arg.Length == 0 ? "尚未选定可用的会话。" : "无法确认该会话或相应授权。",
                    arg.Length == 0 ? ChoicePurpose.Status : ChoicePurpose.Select);
                return;
            }
            await ReplyForTarget(statusTarget, SessionStatus(statusTarget));
            return;
        }
        if (actionPickerReply || command is "动作列表" or "执行")
        {
            if (command == "动作列表")
            {
                var eligible = ChoiceTargets(ChoicePurpose.Actions);
                bool textOnly = arg == "文字";
                bool useCurrent = arg.Length == 0 || textOnly;
                var actionTarget = useCurrent ? CurrentChoice(eligible, selected) : Resolve(eligible, arg);
                if (textOnly && _actionPages.TryGetValue(openId, out var lastPage) &&
                    ReferenceEquals(lastPage.Config, config) && lastPage.Expires > _clock())
                    actionTarget = CurrentChoice(eligible, lastPage.Target) ?? actionTarget;
                if (actionTarget == null && useCurrent && eligible is [var only]) actionTarget = only;
                if (actionTarget != null) await ReplyActions(actionTarget, $"{actionTarget.Name}\n", textOnly: textOnly);
                else if (eligible.Length == 0) await Reply("暂无已授权的快捷动作。");
                else await Choices(eligible, "请选择要查看快捷动作的会话。", ChoicePurpose.Actions);
                return;
            }
            var actions = AvailableActions();
            MessagingAction action;
            MessagingTarget? actionSession = selected;
            if (actionPickerReply)
            {
                if (!_actionPages.TryGetValue(openId, out var page) || !ReferenceEquals(page.Config, config)
                    || page.Expires <= _clock() || !Allowed(page.Target, BotPermission.Actions))
                { await Reply("快捷动作列表已失效，请重新打开。"); return; }
                if ((command == "快捷动作翻页" && arg == page.Nonce) ||
                    (!interaction && command == "动作下一页" && arg.Length == 0))
                {
                    await ReplyActions(page.Target, $"{page.Target.Name}\n", page.Page + 1, page.TextOnly);
                    return;
                }
                int index;
                bool matched = command == "快捷动作按钮" ? TryInlinePicker(arg, page.Nonce, out index, ActionPageSize)
                    : TryChoiceNumber(arg, out index) && !interaction && command == "执行第";
                var item = matched && index > 0 && index <= page.Items.Length ? page.Items[index - 1] : null;
                var current = item == null ? [] : actions.Where(candidate => candidate.Id == item.Id &&
                    candidate.Name == item.Name && candidate.Targets.Contains(page.Target.Id) &&
                    candidate.Targets.SequenceEqual(item.Targets)).Take(2).ToArray();
                if (current is not [var matchedAction] || !_actionPages.TryRemove(new(openId, page)))
                { await Reply("快捷动作已变更或按钮已失效，请重新打开列表。"); return; }
                action = matchedAction;
                actionSession = page.Target;
            }
            else
            {
                var found = actions.Where(item => item.Id == arg).Take(2).ToArray();
                if (found.Length == 0)
                    found = actions.Where(item => item.Name == arg && (selected == null || item.Targets.Contains(selected.Id))).Take(2).ToArray();
                if (found.Length != 1) { await Reply("请从动作列表选取唯一名称或 ID。"); return; }
                action = found[0];
                _actionPages.TryRemove(openId, out _);
            }
            _actionScreenshots.TryRemove(openId, out _);
            var result = await ModuleMessaging.RunAsync(action.Id, CanRunOn, ct);
            var screenshotTarget = actionSession != null && action.Targets.Contains(actionSession.Id) ? actionSession
                : action.Targets is [var actionAccount] ? Resolve(targets, actionAccount) : null;
            if (!result.StartsWith("已执行 · ", StringComparison.Ordinal) || screenshotTarget == null ||
                !Allowed(screenshotTarget, BotPermission.Actions) || !Allowed(screenshotTarget, BotPermission.Screenshot))
            {
                await Reply(result);
                return;
            }
            foreach (var entry in _actionScreenshots)
                if (entry.Value.Expires <= _clock()) _actionScreenshots.TryRemove(entry);
            var screenshotOffer = new ActionScreenshotOffer(config, screenshotTarget, ChoiceNonce(), _clock() + 60_000);
            string prompt = result + $"\n要看「{screenshotTarget.Name}」的截图吗？请在 60 秒内选择。";
            await api.SendPrivateChoicesAsync(openId, prompt, messageId,
                [[new("5 秒后截图", "动作截图按钮 " + screenshotOffer.Nonce + ".5", SendCommand: true),
                  new("10 秒后截图", "动作截图按钮 " + screenshotOffer.Nonce + ".10", SendCommand: true)]],
                ct, CanReply, fallbackText: prompt + "\n可回复「5秒后截图」或「10秒后截图」。", interaction: interaction);
            if (CanReply()) _actionScreenshots[openId] = screenshotOffer;
            return;
        }
        if (arg.Length == 0)
            command = command switch { "启动本会话" => "启动RDP", "注销本会话" => "注销RDP", "重启本会话" => "重启RDP", _ => command };
        if (QqRdpCommands.Handles(command))
        {
            if (command == "注销RDP" && ReadLogoffStamp == null)
            {
                await Reply("请更新 SoulLink 主程序后使用 QQ 注销功能。");
                return;
            }
            var permitted = RdpTargets();
            if (config.Scope == null && arg.Length == 0 && command is ("启动RDP" or "注销RDP" or "重启RDP"))
            {
                var current = CurrentChoice(permitted, selected) ?? (command == "重启RDP" && permitted is [var only] ? only : null);
                if (current == null)
                {
                    if (command == "重启RDP")
                    {
                        _rdp.Cancel(new(null, openId));
                        await Choices(permitted, "请选择要重启的 RDP 会话。", ChoicePurpose.Restart);
                    }
                    else await Choices(permitted, "请先选择有 RDP 授权的会话，再发送 RDP 指令。");
                    return;
                }
                arg = current.Id;
            }
            await ReplyRdpResultAsync(command, arg, permitted);
            return;
        }
        if (command != "截图") { await Reply("发送「菜单」查看可用指令。"); return; }
        var pictureTargets = ScreenshotTargets().Where(t => Has(config, openId, t, BotPermission.Screenshot)).ToArray();
        var target = arg.Length == 0 ? CurrentChoice(pictureTargets, selected) : Resolve(pictureTargets, arg);
        if (target==null || !Allowed(target,BotPermission.Screenshot))
        {
            if (config.Scope == null && arg.Length == 0)
                await Choices(pictureTargets,
                    "请先选择有截图授权的会话。", ChoicePurpose.Screenshot);
            else await Reply("请确认会话标识以及此指令的授权。");
            return;
        }
        await ReplyScreenshotAsync(target);
    }
    internal static MessagingTarget? ResolveNoticeTarget(string account) => !string.IsNullOrWhiteSpace(account) &&
        ModuleMessaging.Targets().Where(t => string.Equals(t.User, account, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray() is [var target] ? target : null;

    internal async Task<(int Sent, int Failed, Exception? Error)> NotifyAsync(
        MessagingTarget? target, string account, string text, CancellationToken ct)
    {
        var api=_transport;
        if (api==null || _token.IsCancellationRequested) return default;
        var config = _config;
        if (config.Scope != null && (target == null || !config.AllowsTarget(target.Id, target.User))) return default;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,_token);
        var recipients = config.FlowRecipients(target?.Id, account, text: true, images: false).Text;
        int sent = 0, failed = 0;
        Exception? firstFailure = null;
        foreach (var recipient in recipients)
        {
            if (linked.IsCancellationRequested) return (sent, failed, new OperationCanceledException());
            bool Authorized()
            {
                if (config.Scope != null && (target == null || ResolveNoticeTarget(account) is not { } current || !SameTarget(current, target)))
                    return false;
                return ReferenceEquals(_config, config) && (target == null || TargetStillExists(target)) &&
                    config.AllowsNotification(recipient, target?.Id, account);
            }
            try
            {
                if (!Authorized()) continue;
                await api.SendTextAsync(recipient,text.TruncateForQq(),null,linked.Token,Authorized).ConfigureAwait(false);
                sent++;
            }
            catch (Exception) when (linked.IsCancellationRequested) { return (sent, failed, new OperationCanceledException()); }
            catch (Exception error) { failed++; firstFailure ??= error; }
        }
        if (sent+failed > 0) SetStatus(failed == 0 ? $"QQ 通知已发送至 {sent} 个接收方。" : $"QQ 通知已发送至 {sent} 个接收方，{failed} 个发送失败。");
        return (sent, failed, firstFailure);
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
            config.AllowsFlowPicture(openId, target.Id, target.User) && TargetStillExists(target) && ReferenceEquals(_config, config);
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
                return CurrentTarget() && config.AllowsNotification(recipient, target.Id, target.User) &&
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
            bool Authorized()
            {
                var config = _config;
                return CurrentTarget() && config.AllowsFlowPicture(recipient, target.Id, target.User) &&
                    ReferenceEquals(_config, config);
            }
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
