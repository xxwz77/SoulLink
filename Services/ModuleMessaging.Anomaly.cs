using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Relay;

namespace SoulLink.Services;

public static partial class ModuleMessaging
{
    internal sealed record AnomalyTarget(string Id, string Name, string User, string Binding);

    internal static AnomalyTarget[] AnomalyTargets() => Application.Current.Dispatcher.Invoke(() =>
        WebServer.MessagingScreenshotTargets()
            .Select(target => new AnomalyTarget(target.Id, target.Name, target.User, ReadAnomalyBinding(target.Id) ?? ""))
            .Where(target => target.Binding.Length > 0).ToArray());

    private static RdpTarget? AnomalyConfiguration(string id) => id == PrimarySessionRemote.AccountId
        ? !AccountScope.OnlyAutomationAccounts(App.Config)
            ? new(id, SessionService.CurrentUser, "", "", 0, 0, null) : null
        : WebServer.MessagingScreenshotAccount(id) is { } account
            ? RdpTarget.From(account) with { SessionId = 0 } : null;

    private static string? ReadAnomalyBinding(string id) =>
        AnomalyConfiguration(id) is { } target && RdpSessionOperation.ResolveOwner(target.User) is { } owner
        && (id == PrimarySessionRemote.AccountId || RdpSessionOperation.ResolveOwner(target.Login) == owner)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join('\n', id, owner, target.Host, target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)))))
            : null;

    internal sealed class AnomalySession
    {
        private readonly string _id;
        private readonly string _binding;
        private readonly int _session;
        private readonly long _logon;
        private readonly SecurityIdentifier _owner;
        private readonly RelayClient? _relay;
        internal (int Session, long Logon) Identity => (_session, _logon);

        internal AnomalySession(string id, string binding, int session, long logon, SecurityIdentifier owner, RelayClient? relay)
        {
            _id = id;
            _binding = binding;
            _session = session;
            _logon = logon;
            _owner = owner;
            _relay = relay;
        }

        private bool SameSession() =>
            WtsSessionQuery.ReadIdentity(_session)?.LogonTime == _logon
            && QuickActionPlan.MatchesSessionOwner(_session, _owner.Value)
            && (_relay is { } relay
                ? relay.AccountId == _id && ReferenceEquals(RelayClient.FindLiveBySession(_session), relay)
                    && relay.AgentSessionLogon == _logon && relay.MatchesFileDropPeer(_owner, out uint pid) && pid == relay.AgentPid
                : PrimarySessionRemote.GetLocalScreenshotSession() == _session);

        private bool Allowed(Func<bool> armed, CancellationToken token) =>
            !token.IsCancellationRequested && QuickActionPlan.IsAuthorized(armed)
            && Application.Current.Dispatcher.Invoke(() => ReadAnomalyBinding(_id) == _binding
                && (_relay == null || _relay.IsRemoteControlEnabled && AccountStateCenter.Get(_id)?.SessionId == _session))
            && SameSession();

        internal Task<SessionStillCapture.Frame> CaptureAsync(Func<bool> armed, CancellationToken token) =>
            CaptureSessionAsync(_id, () => Allowed(armed, token), waitForRelay: false, expectedSession: _session,
                forAutomation: false, userTag: "", trigger: "", token);

        internal async Task SendAsync(string command, string button, int x, int y, int count,
            int width, int height, Func<bool> armed, CancellationToken token)
        {
            if (command is not ("key" or "click")) throw new ArgumentOutOfRangeException(nameof(command));
            if (command == "click" && (x < 0 || x >= width || y < 0 || y >= height))
                throw new InvalidOperationException("点击位置超出识别画面。");
            bool StillAllowed() => Allowed(armed, token);
            if (!StillAllowed()) throw new OperationCanceledException("目标会话或授权已变更。");
            if (_relay is { } relay)
            {
                var ready = await relay.SendAsync(new { Cmd = "inputready" }, 1000, token, StillAllowed).ConfigureAwait(false);
                if (ready?.Ok != true || ready.SessionId != _session || ready.ScreenWidth != width || ready.ScreenHeight != height)
                    throw new InvalidOperationException("目标桌面不可操作，或分辨率已变化。");
                if (command == "click")
                {
                    var position = await relay.SendAsync(new { Cmd = "move", X = x, Y = y }, 1000, token, StillAllowed)
                        .ConfigureAwait(false);
                    if (position?.Ok != true || position.X != x || position.Y != y)
                        throw new InvalidOperationException("无法定位目标鼠标坐标。");
                }
                var result = await relay.SendAsync(new { Cmd = command, Button = button, X = x, Y = y, Count = count, Move = 1 },
                    1500, token, StillAllowed).ConfigureAwait(false);
                if (result?.Ok != true) throw new InvalidOperationException("会话代理未确认输入。");
                return;
            }

            var local = RelayAgent.Execute(new() { Cmd = "inputready" });
            if (!local.Ok || local.SessionId != _session || local.ScreenWidth != width || local.ScreenHeight != height)
                throw new InvalidOperationException("目标桌面不可操作，或分辨率已变化。");
            if (!StillAllowed()) throw new OperationCanceledException("目标会话或授权已变更。");
            if (command == "click" && !NativeInput.SetCursorPos(x, y))
                throw new InvalidOperationException("无法定位目标鼠标坐标。");
            if (!RelayAgent.Execute(new() { Cmd = command, Button = button, Count = count }).Ok)
                throw new InvalidOperationException("Windows 未确认输入。");
        }
    }

    internal static AnomalySession OpenAnomalySession(string id, string binding)
    {
        var selected = Application.Current.Dispatcher.Invoke(() =>
        {
            var target = AnomalyConfiguration(id);
            int? session = id == PrimarySessionRemote.AccountId ? PrimarySessionRemote.GetLocalScreenshotSession()
                : AccountStateCenter.Get(id)?.SessionId;
            if (target == null || ReadAnomalyBinding(id) != binding || session is not > 0)
                throw new InvalidOperationException("目标会话未上线，或已变更，请核对后重新选择。");
            return (Target: target, Session: session.Value);
        });
        var owner = RdpSessionOperation.ResolveOwner(selected.Target.User);
        if (owner == null || !QuickActionPlan.MatchesSessionOwner(selected.Session, owner)
            || WtsSessionQuery.ReadIdentity(selected.Session) is not { LogonTime: > 0 } identity)
            throw new InvalidOperationException("无法核实目标 Windows 登录。");
        var relay = id == PrimarySessionRemote.AccountId ? null : RelayClient.FindLiveBySession(selected.Session);
        if (id != PrimarySessionRemote.AccountId && (relay?.AccountId != id || !relay.IsRemoteControlEnabled))
            throw new InvalidOperationException("目标会话代理未就绪，或会话远控已关闭。");
        return new(id, binding, selected.Session, identity.LogonTime, new SecurityIdentifier(owner), relay);
    }
}
