using System;
using System.Security.Principal;
using System.Threading;
using System.Windows.Threading;
using SoulLink.Models;

namespace SoulLink.Services;

internal sealed record RdpRemoteMaskBinding(RdpSessionOperation.Session Login, SecurityIdentifier Owner,
    RelayClient? Relay, uint AgentPid);

internal interface IRdpRemoteMaskRole
{
    string User { get; }
    bool HasBoundLogin { get; }
    RdpSessionOperation.Session? BoundLogin { get; }
    void ObserveReady(bool hasGraphics);
    RdpRemoteMaskBinding? TryBind(int sessionId, CancellationToken ct, out string error);
    bool StillAuthorized(RdpRemoteMaskBinding binding, CancellationToken ct);
    bool IsSameAuthorizedLogin(RdpRemoteMaskBinding binding, CancellationToken ct);
    bool RelayChanged(RdpRemoteMaskBinding binding);
}

internal sealed class SelectedRdpMaskRole(Account account, RdpSessionOperation.Session login,
    Dispatcher dispatcher, Func<bool> isCurrent) : IRdpRemoteMaskRole
{
    private readonly ModuleMessaging.RdpTarget _address = ModuleMessaging.RdpTarget.From(account);

    public string User => _address.User;
    public bool HasBoundLogin => true;
    public RdpSessionOperation.Session BoundLogin => login;
    public void ObserveReady(bool hasGraphics) { }

    public RdpRemoteMaskBinding? TryBind(int sessionId, CancellationToken ct, out string error)
    {
        error = "所选画面或对应的 Windows 登录已变化。";
        if (sessionId != login.Id || !IsCurrentLogin(ct) ||
            RdpSessionOperation.ResolveOwner(_address.User) != login.OwnerSid ||
            RdpSessionOperation.ResolveOwner(_address.Login) != login.OwnerSid)
            return null;

        error = "所选会话的 SoulLink 代理未连接或未通过登录校验，请检查会话代理。";
        var owner = new SecurityIdentifier(login.OwnerSid);
        var relay = RelayClient.FindLiveForAccount(account, login.Id, out _);
        if (relay == null && RelayClient.FindLiveBySession(login.Id) != null) return null;
        if (relay?.RemoteMaskSupported != true)
        {
            error = "";
            return new(login, owner, null, 0);
        }
        if (!relay.MatchesFileDropPeer(owner, out uint pid)) return null;
        var binding = new RdpRemoteMaskBinding(login, owner, relay, pid);
        if (!StillAuthorized(binding, ct)) return null;
        error = "";
        return binding;
    }

    public bool StillAuthorized(RdpRemoteMaskBinding binding, CancellationToken ct) =>
        IsSameAuthorizedLogin(binding, ct) && (binding.Relay is not { } relay ||
            relay.AccountId == _address.Id && relay.AgentSessionLogon == login.LogonTime &&
            ReferenceEquals(relay, RelayClient.FindLiveBySession(login.Id)) &&
            relay.MatchesFileDropPeer(binding.Owner, out uint pid) &&
            pid == binding.AgentPid && pid == relay.AgentPid) && !ct.IsCancellationRequested;

    public bool IsSameAuthorizedLogin(RdpRemoteMaskBinding binding, CancellationToken ct) =>
        binding.Login == login && IsCurrentLogin(ct);

    public bool RelayChanged(RdpRemoteMaskBinding binding) =>
        binding.Relay != null && !ReferenceEquals(binding.Relay, RelayClient.FindLiveBySession(login.Id));

    private bool IsCurrentLogin(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || dispatcher.HasShutdownStarted ||
            RdpSessionOperation.Inspect(login.Id, requireActualDisconnectedState: true) is not { State: "Active" } current ||
            !SameLogin(login, current) || login.Id == SessionService.CurrentSessionId ||
            !RdpSessionOperation.IsSafeRdp(current, WtsSessionQuery.WTSGetActiveConsoleSessionId())) return false;

        // Cancellation can abort dispatch before the callback returns a value. Default to denied.
        bool authorized = false;
        dispatcher.Invoke(() =>
        {
            authorized = !ct.IsCancellationRequested && isCurrent() && AccountScope.UsesLocalDelivery(account) &&
                AccountScope.IsAllowed(account) && App.Config.Accounts.Contains(account) &&
                ModuleMessaging.RdpTarget.From(account) == _address;
        }, DispatcherPriority.Send, ct);
        return authorized && !ct.IsCancellationRequested;
    }

    // A different, verified Windows logon must not inherit a previous logon's input guard.
    // An absent owner or an old, provisional or unauthorized picture proves nothing.
    internal static bool IsNewLogin(RdpSessionOperation.Session expected, RdpSessionOperation.Session? current,
        bool retained) => retained && current is { Id: > 0, State: "Active", Protocol: 2 } &&
        expected.LogonTime > 0 && current.LogonTime > expected.LogonTime && current.OwnerSid == expected.OwnerSid;

    internal static bool CanReleaseInput(RdpSessionOperation.Session expected, RdpSessionOperation.Session? current,
        bool retained, bool removed, bool sameView) =>
        (removed || sameView) && IsNewLogin(expected, current, retained) ||
        removed && retained && current is { Id: > 0, State: "Active", Protocol: 2, LogonTime: > 0 } &&
        SameLogin(expected, current);

    internal static bool SameLogin(RdpSessionOperation.Session expected, RdpSessionOperation.Session current) =>
        current.Id == expected.Id && current.OwnerSid == expected.OwnerSid && current.LogonTime == expected.LogonTime;
}
