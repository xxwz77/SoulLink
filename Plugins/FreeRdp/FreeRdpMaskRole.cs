using System;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed class FreeRdpMaskRole(Account account) : IRdpRemoteMaskRole
{
    private readonly ModuleMessaging.RdpTarget _configuredTarget = ModuleMessaging.RdpTarget.From(account);
    private Task<RdpSessionOperation.Session?>? _boundLogin;
    private long _nextBindAt;
    public bool HasBoundLogin => _boundLogin is { IsCompletedSuccessfully: true, Result: not null };
    public RdpSessionOperation.Session? BoundLogin => _boundLogin is { IsCompletedSuccessfully: true } login
        ? login.Result : null;

    public string User => _configuredTarget.User;
    internal int SessionId => AccountStateCenter.Get(_configuredTarget.Id)?.SessionId ?? 0;

    internal static RdpRemoteMaskLease? CreateLease(Account account, string host)
    {
        const string resource = "SoulLink.FreeRdp.RemoteMask.exe";
        var assembly = typeof(FreeRdpMaskRole).Assembly;
        return assembly.GetManifestResourceInfo(resource) != null && CanUseHost(account, host)
            ? new(new FreeRdpMaskRole(account), () => RdpRemoteMaskHelper.Open(assembly, resource))
            : null;
    }

    internal static bool CanUseHost(Account account, string host) =>
        RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account))
        && !string.IsNullOrWhiteSpace(host) && RdpSessionOperation.IsLocalHost(host);

    internal static bool IsConfigured(ModuleMessaging.RdpTarget target, Account? current,
        bool allowed, bool remoteControl, bool moduleEnabled) =>
        allowed && remoteControl && moduleEnabled && current != null && target == ModuleMessaging.RdpTarget.From(current)
        && CanUseHost(current, string.IsNullOrWhiteSpace(target.Host) ? "localhost" : target.Host);

    internal static bool SameActiveLogin(RdpSessionOperation.Session expected, RdpSessionOperation.Session? current,
        uint console, int roleSessionId) =>
        current is { State: "Active" } && current.Id == roleSessionId && expected.Id == current.Id
        && expected.OwnerSid == current.OwnerSid && expected.LogonTime == current.LogonTime
        && RdpSessionOperation.IsSafeRdp(current, console);

    public void ObserveReady(bool hasGraphics)
    {
        long now = Environment.TickCount64;
        if (_boundLogin is { IsFaulted: true } failed && now >= _nextBindAt)
        {
            ApplicationLog.Write("RDP", "远端遮罩无法核对登录 · " + failed.Exception!.GetBaseException().GetType().Name, User);
            _boundLogin = null;
            _nextBindAt = now + 5000;
        }
        if (now < _nextBindAt) return;
        if (_boundLogin is { } previous && (!previous.IsCompleted || HasBoundLogin || !hasGraphics))
            return;

        int sessionId = SessionId;
        if (sessionId > 0 && (_configuredTarget.SessionId == 0 || _configuredTarget.SessionId == sessionId))
        {
            _nextBindAt = now + 2000;
            _boundLogin = Task.Run(() => RdpSessionOperation.FindLocal(_configuredTarget.User, _configuredTarget.Login, sessionId).session);
        }
    }

    public RdpRemoteMaskBinding? TryBind(int sessionId, CancellationToken ct, out string error)
    {
        error = "目标账号未授权远控、配置已变更，或 Experimental / FreeRDP 未启用。";
        var currentAccount = ReadAuthorizedAccount(ct);
        if (currentAccount == null) return null;

        error = "无法核对目标的同机 RDP 登录，或登录已变化，请重新连接画面。";
        if (SessionId != sessionId || _configuredTarget.SessionId > 0 && _configuredTarget.SessionId != sessionId)
            return null;
        if (_boundLogin?.GetAwaiter().GetResult() is not { } login || login.Id != sessionId) return null;

        error = "目标会话代理未投送，或代理身份与本次登录不一致。";
        if (RelayClient.FindLiveForAccount(currentAccount, sessionId, out _) is not { } relay) return null;
        var owner = new SecurityIdentifier(login.OwnerSid);
        if (!relay.MatchesFileDropPeer(owner, out uint agentPid)) return null;
        var binding = new RdpRemoteMaskBinding(login, owner, relay, agentPid);
        if (!StillAuthorized(binding, ct)) return null;
        error = "";
        return binding;
    }

    public bool StillAuthorized(RdpRemoteMaskBinding binding, CancellationToken ct)
    {
        if (!IsSameAuthorizedLogin(binding, ct)) return false;
        int id = binding.Login.Id;
        return binding.Relay is { } relay &&
            relay.AccountId == _configuredTarget.Id && relay.AgentSessionLogon == binding.Login.LogonTime
            && relay.IsRemoteControlEnabled && ReferenceEquals(relay, RelayClient.FindLiveBySession(id))
            && relay.MatchesFileDropPeer(binding.Owner, out uint pid) && pid == binding.AgentPid && pid == relay.AgentPid
            && !ct.IsCancellationRequested;
    }

    public bool IsSameAuthorizedLogin(RdpRemoteMaskBinding binding, CancellationToken ct) => ReadAuthorizedAccount(ct) != null &&
        SameActiveLogin(binding.Login, RdpSessionOperation.Inspect(binding.Login.Id), WtsSessionQuery.WTSGetActiveConsoleSessionId(), SessionId);

    public bool RelayChanged(RdpRemoteMaskBinding previous) => previous.Relay?.IsConnected != true ||
        !ReferenceEquals(previous.Relay, RelayClient.FindLiveBySession(previous.Login.Id));

    private Account? ReadAuthorizedAccount(CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (ct.IsCancellationRequested || dispatcher == null || dispatcher.HasShutdownStarted) return null;
        return dispatcher.Invoke(() =>
        {
            var config = App.Config;
            var current = config.Accounts.Find(candidate => candidate.Id == _configuredTarget.Id);
            return IsConfigured(_configuredTarget, current, AccountScope.IsAllowed(current, config),
                    config.Settings.IsRemoteControlEnabledFor(_configuredTarget.Id), ExperimentalModule.RenderFeature != null)
                ? current : null;
        }, DispatcherPriority.Send, ct);
    }
}
