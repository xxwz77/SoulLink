using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private readonly ConcurrentDictionary<string, byte> _rdpCommandAutoBlocks = new(StringComparer.Ordinal);

    private bool CommandBlocksAutoRdp(string accountId) =>
        Application.Current is App { RdpCommandHost: true } || _rdpCommandAutoBlocks.ContainsKey(accountId);

    private async Task<(bool ok, string msg)> WithSessionOperationAsync(ModuleMessaging.RdpTarget target, bool paired,
        Func<Task<(bool ok, string msg)>> operation)
    {
        string configurationKey = "account:" + target.Id;
        string? identityKey = !paired && RdpSessionOperation.IsLocalHost(target.Host) &&
            RdpSessionOperation.ResolveOwner(target.User) is { } sid ? "windows:" + sid : null;
        if (!_sessionOperations.Add(configurationKey)) return (false, "此 RDP 会话已有操作正在处理。");
        bool identityAcquired = false;
        try
        {
            if (identityKey != null && !(identityAcquired = _sessionOperations.Add(identityKey)))
                return (false, "该 Windows 账号已有 RDP 操作正在处理。");
            return await operation();
        }
        finally
        {
            if (identityAcquired) _sessionOperations.Remove(identityKey!);
            _sessionOperations.Remove(configurationKey);
        }
    }

    internal Task<(bool ok, string msg)> RunRdpCommandAsync(Account account, RdpCommandOperation operation, Func<bool> authorize)
    {
        RebuildUserList();
        var row = _rows.Find(item => ReferenceEquals(item.Account, account));
        if (row == null) return Task.FromResult((false, "找不到目标 RDP 账号。"));

        var target = ModuleMessaging.RdpTarget.From(account);
        var backend = account.RdpBackend;
        var credential = account.PasswordCipher;
        bool Allowed() => Ui(() => !_closedForNativeStartup && RdpSessionOperation.IsAuthorized(authorize) && _rows.Contains(row) &&
            App.Config.Accounts.Contains(account) && AccountScope.IsAllowed(account) &&
            AccountScope.UsesLocalDelivery(account) && !AccountScope.IsPrimaryUser(account) &&
            target.Id != PrimarySessionRemote.AccountId && account.RdpBackend == backend &&
            ModuleMessaging.RdpTarget.From(account) == target && account.PasswordCipher == credential);
        (RdpSessionOperation.Session? session, string? error) Find(bool anyLogin = false)
        {
            var result = RdpSessionOperation.FindCommandTarget(target.User, target.Login, anyLogin ? 0 : target.SessionId);
            return result.session?.Id == SessionService.CurrentSessionId
                ? (null, "不能对运行 SoulLink 的 Windows 会话执行此操作。") : result;
        }

        return WithSessionOperationAsync(target, paired: false, async () =>
        {
            if (!Allowed()) return (false, "会话授权或目标配置已变更。");
            var (session, error) = Find();
            if (error != null) return (false, error);

            bool alreadyBlocked = !_rdpCommandAutoBlocks.TryAdd(target.Id, 0);
            bool keepBlocked = alreadyBlocked;
            bool requestAccepted = false;
            Action? releaseReservation = null;
            try
            {
                if (operation == RdpCommandOperation.Connect)
                {
                    var connected = await ConnectCommandViewAsync(row, Allowed, session, () => Find());
                    if (connected.ok) keepBlocked = false;
                    return connected;
                }

                if (_logoffInProgress && ReferenceEquals(_viewing, row))
                    return (false, "此 RDP 会话正在注销。");

                if (operation == RdpCommandOperation.Restart && session != null &&
                    await CheckCommandBackendAsync(row, Allowed) is { } reason)
                    return (false, reason);

                // Prevent an existing native transport from retrying as Windows ends its session.
                if (session is { State: "Active" } && _nativeTabs.TryGetValue(target.Id, out var tab) &&
                    OwnsNativeTab(tab) && tab.Live is { } live &&
                    live.ReadPictureStatus() is (var status, true))
                {
                    if (!live.ReserveConfirmedLogoff(status.Generation, status.Attempt))
                        return (false, "当前画面已有断开或注销操作。");
                    releaseReservation = () => live.ReleaseConfirmedLogoff(status.Generation, status.Attempt);
                }

                if (operation == RdpCommandOperation.Disconnect)
                {
                    if (session != null)
                    {
                        var disconnected = RdpSessionOperation.DisconnectCommandTarget(session, Allowed);
                        if (!disconnected.ok) return disconnected;
                        requestAccepted = true;
                    }
                    if (Allowed()) await CloseCommandViewAsync(row);
                    keepBlocked = true;
                    return session == null ? (true, "当前没有 RDP 会话。") : (true, "RDP 已断开，Windows 登录仍保留。");
                }

                if (session == null)
                {
                    if (Allowed()) await CloseCommandViewAsync(row);
                    keepBlocked = true;
                    return operation == RdpCommandOperation.Restart
                        ? (false, "没有可重启的 Windows 登录，请使用 connect。")
                        : (true, "Windows 会话已退出。");
                }

                async Task<(bool ok, string reason)> Logoff()
                {
                    var result = await RdpSessionOperation.LogoffLocalAsync(session, Allowed, requireCompletion: true, command: true,
                        accepted: () => requestAccepted = true);
                    if (result.ok)
                    {
                        keepBlocked = true;
                        if (Allowed()) await CloseCommandViewAsync(row);
                    }
                    return result;
                }

                if (operation == RdpCommandOperation.Logoff) return await Logoff();

                var restarted = await RdpSessionOperation.RestartLocalAsync(session, Allowed, Logoff, Find,
                    async () =>
                    {
                        _deployHandled.Remove(target.Id);
                        _sessionSeen.Remove(target.Id);
                        return await ConnectCommandViewAsync(row, Allowed, null, () => Find(anyLogin: true));
                    }, account.Caption);
                if (restarted.ok) keepBlocked = false;
                return restarted;
            }
            finally
            {
                if (!requestAccepted) releaseReservation?.Invoke();
                if (!keepBlocked) _rdpCommandAutoBlocks.TryRemove(target.Id, out _);
            }
        });
    }

    private async Task<(bool ok, string msg)> ConnectCommandViewAsync(UserRow row, Func<bool> allowed,
        RdpSessionOperation.Session? session, Func<(RdpSessionOperation.Session? session, string? error)> find)
    {
        bool ConfirmConnectedLogin()
        {
            var result = find();
            return result.error == null && result.session is { State: "Active" } active && allowed() &&
                (session == null || (active.Id, active.OwnerSid, active.LogonTime) == (session.Id, session.OwnerSid, session.LogonTime));
        }

        if (await CheckCommandBackendAsync(row, allowed) is { } problem) return (false, problem);
        if (RdpBackendPolicy.UsesLegacy(row.Account))
        {
            if (allowed()) LogRdpIntent(row.Account, "command", "submitted");
            var connected = await ConnectOnUiAsync(row, allowed, session);
            if (!connected.ok) return connected;
            return ConfirmConnectedLogin() ? connected : (false, "已打开 RDP 画面，尚未确认目标 Windows 会话。");
        }

        var previous = _nativeTabs.GetValueOrDefault(row.Account.Id);
        bool committed = false;
        long deadline = Environment.TickCount64 + 35000;
        bool Current() => allowed() && (committed || Environment.TickCount64 < deadline);
        await OpenNativeTabAsync(row, automatic: true, commandLogin: Current);
        var tab = _nativeTabs.GetValueOrDefault(row.Account.Id);
        if (tab?.Live is not { } view)
        {
            if (tab != null && !ReferenceEquals(tab, previous)) await CloseCommandViewAsync(row);
            return (false, "SoulLink RDP 无法使用此账号的已保存连接配置。请检查模块、凭据、监听器和画面尺寸。");
        }

        while (Current() && OwnsNativeTab(tab))
        {
            if (view.ReadPictureStatus().Ready && ConfirmConnectedLogin())
            {
                committed = true;
                return (true, "SoulLink RDP 已连接。");
            }
            if (!view.IsOpeningOrConnected) break;
            await Task.Delay(150);
        }
        var status = view.ReadStatus();
        string message = status.State switch
        {
            NativeTabState.PeerRejected => "无法核验 RDP 对端。",
            _ when NativeRdpInitialNegotiation.ReadMessage(status.State) is { } negotiation => negotiation,
            NativeTabState.AuthenticationRejected => "保存的凭据未通过。",
            NativeTabState.SavedCredentialUnavailable => "找不到保存的凭据。",
            NativeTabState.GraphicsCandidateUnavailable => "当前图形模式不可用。",
            _ => "未确认画面和对应的 Windows 登录。"
        };
        if (!ReferenceEquals(tab, previous) && OwnsNativeTab(tab)) await CloseCommandViewAsync(row);
        return (false, "SoulLink RDP 连接未确认。" + message);
    }

    private async Task<string?> CheckCommandBackendAsync(UserRow row, Func<bool> allowed)
    {
        const string changed = "会话授权或目标配置已变更。";
        if (!allowed()) return changed;
        var account = row.Account;
        if (string.IsNullOrEmpty(ConfigStore.GetPassword(account)))
            return "请先在账号配置中保存 RDP 密码。";
        if (account.RdpBackend == RdpClientBackend.Windows) return null;

        // In a cold start the installed experimental modules can become ready after IPC starts.
        long deadline = Environment.TickCount64 + 12000;
        if (account.RdpBackend == RdpClientBackend.FreeRdp)
        {
            if (!Controls.RdpConsole.FreeRdpEligibleFor(account)) return "此账号的配置不可使用 FreeRDP。";
            while (ExperimentalModule.RenderFeature == null && allowed() && Environment.TickCount64 < deadline)
                await Task.Delay(150);
            if (!allowed()) return changed;
            return ExperimentalModule.RenderFeature == null ? ExperimentalModule.FreeRdpUnavailableReason : null;
        }

        if (ManualAgentMode.Enabled) return "手动代理模式下无法通过命令连接 SoulLink RDP。";
        if (_normalDevRdpEnrollment == null) RefreshSoulLinkRdpModule();
        while (_normalDevRdpEnrollment == null && _canUseNativeRdpHost && allowed() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(150);
            RefreshSoulLinkRdpModule();
        }
        if (!allowed()) return changed;
        if (_normalDevRdpEnrollment == null) return NativeRdpUnavailableReason();
        if (ManualDevTarget(account) is not { } raw || ExactNativeTabTarget(raw) is not { } exact ||
            _normalDevRdpEnrollment.Current(exact.Target) == null)
            return "此账号没有可核验的 SoulLink RDP 连接设置。请检查登录名、地址和画面尺寸。";
        return null;
    }

    private async Task CloseCommandViewAsync(UserRow row)
    {
        var tab = _nativeTabs.GetValueOrDefault(row.Account.Id);
        if (tab == null && row.Console == null) return;
        CloseViewPage(row);
        if (tab?.Retirement is { } retirement) await retirement;
    }
}
