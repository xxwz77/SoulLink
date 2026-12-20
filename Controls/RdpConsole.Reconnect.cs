using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;
using Session = SoulLink.Services.RdpSessionOperation.Session;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    private CancellationTokenSource? _localReconnect;
    private Session? _verifiedConnectedLogin;
    internal event Action? RemoteMaskLoginChanged;

    private void SetVerifiedConnectedLogin(Session? login)
    {
        if (_verifiedConnectedLogin == login) return;
        _verifiedConnectedLogin = login;
        RemoteMaskLoginChanged?.Invoke();
    }

    internal Session? ReadRemoteMaskLogin(Account account) =>
        account.RdpBackend == RdpClientBackend.Windows && _localSessionConnection && !UsesFreeRdp && MatchesConnectedTarget(account) &&
        _verifiedConnectedLogin is { State: "Active" } login ? login : null;

    internal Session? ReadCaptureLogin(Account account) =>
        RdpBackendPolicy.UsesLegacy(account) && (account.RdpBackend == RdpClientBackend.FreeRdp) == UsesFreeRdp &&
        MatchesConnectedTarget(account) && UsesLocalSession(account) &&
        _verifiedConnectedLogin is { State: "Active" } login && login.Id == CurrentSessionId ? login : null;

    internal async Task<(bool ok, string message)> ReconnectLocalAsync(Account account, AppSettings settings,
        Func<bool>? authorize)
    {
        if(!RdpBackendPolicy.UsesLegacy(account))return (false,RdpBackendPolicy.ManualRequired);
        if (_connectionAttempt != null || _localReconnect != null)
            return (false, "画面正在连接，请稍候。");

        var target = ModuleMessaging.RdpTarget.From(account);
        var backend = account.RdpBackend;
        string? passwordCipher = account.PasswordCipher;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(RdpSessionOperation.DesktopExitToken);
        CancellationToken token = cancellation.Token;
        bool Allowed() => !_disposed && !token.IsCancellationRequested && UsesLocalSession(account)
            && !AccountScope.IsPrimaryUser(account) && AccountScope.IsAllowed(account)
            && account.RdpBackend == backend && account.PasswordCipher == passwordCipher
            && ModuleMessaging.RdpTarget.From(account) == target && RdpSessionOperation.IsAuthorized(authorize);

        (bool ok, string message) Refuse(string reason)
        {
            ApplicationLog.Write("RDP", $"画面重连 · {reason}", account.UserName);
            return (false, reason);
        }

        if (!Allowed()) return Refuse(RdpReconnectSession.Cancelled);
        bool hasTransport = UsesFreeRdp || ReadNativeConnectionState() != 0;
        var knownLogin = hasTransport ? _verifiedConnectedLogin : null;
        int pinnedId = hasTransport ? knownLogin?.Id ?? CurrentSessionId : target.SessionId;
        if (hasTransport && (_connectedTarget != target || pinnedId <= 0 ||
            (target.SessionId > 0 && pinnedId != target.SessionId)))
            return Refuse("无法确认当前画面对应的原 Windows 登录，已停止重连。");

        int generation = ConnectionGeneration;
        _localReconnect = cancellation;
        try
        {
            var captured = await RdpReconnectSession.WaitAsync(
                () => RdpReconnectSession.Inspect(target.User, target.Login, pinnedId,
                    RdpReconnectSession.Stage.Capture, knownLogin),
                () => Allowed() && ConnectionGeneration == generation,
                "无法确认一个现有的非控制台 Windows 登录，已停止重连。", token);
            if (captured.Session is not { } original)
                return Refuse(captured.Refusal ?? RdpReconnectSession.Cancelled);

            if (!Allowed() || ConnectionGeneration != generation)
                return Refuse(RdpReconnectSession.Cancelled);
            ApplicationLog.Write("RDP", $"画面重连 · 已锁定原 Windows 登录 · 会话 {original.Id}", account.UserName);
            if (hasTransport) DisconnectTransport();

            try { await _freeRdpClose.WaitAsync(RdpReconnectSession.CheckTimeout, token); }
            catch (TimeoutException) { return Refuse("旧 FreeRDP 画面尚未关闭，已停止重连。"); }
            if (!await WaitForNativeDisconnectAsync(Allowed, token, RdpReconnectSession.CheckTimeout))
                return Refuse(Allowed() ? "旧 Windows RDP 画面尚未断开，已停止重连。" : RdpReconnectSession.Cancelled);

            // Both backends wait for this exact login to reach WTSDisconnected
            // immediately before dialing. Let Windows settle during host preparation.
            var result = await ConnectCoreAsync(account, settings, original.Id, Allowed, original, token);
            return result.ok ? result : Refuse(result.message);
        }
        catch (OperationCanceledException)
        {
            return Refuse(RdpReconnectSession.Cancelled);
        }
        finally
        {
            _localReconnect = null;
        }
    }

    private static Task<RdpReconnectSession.Review> CheckReconnectAsync(ModuleMessaging.RdpTarget target,
        Session expected, RdpReconnectSession.Stage stage, Func<bool> authorize, CancellationToken token)
        => RdpReconnectSession.WaitAsync(
            () => RdpReconnectSession.Inspect(target.User, target.Login, expected.Id, stage, expected), authorize,
            stage == RdpReconnectSession.Stage.Disconnected
                ? "原 Windows 登录未在限时内进入断开状态，已停止重连。"
                : "未确认原 Windows 登录重新进入活动状态，已关闭本次画面。", token);

    private static void LogReconnectSuccess(Account account, Session session)
        => ApplicationLog.Write("RDP", $"画面重连 · 原 Windows 登录保持一致 · 会话 {session.Id}", account.UserName);
}
