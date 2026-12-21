global using SoulLink.Services.CoopDispatch;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Win32.SafeHandles;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

internal static class App
{
    internal static object Config { get; } = new();
    internal static bool IsCoopClient { get; set; }
    internal static bool CoopClientAuthorized => true;
}

namespace SoulLink.Relay
{
    internal static class SessionExplorer { internal const string BgiCommand = "roleBgiStartV4"; }
    internal static class BgiSessionLaunch
    {
        internal static bool TryExecutable(string path, out string absolute)
        {
            absolute = path;
            return Path.IsPathFullyQualified(path);
        }
    }
}

namespace SoulLink.Services
{
    internal sealed record CoopRideMember(Guid Seat, string Uid, int Position);
    internal sealed record CoopRideRequest(string AccountId, string Group, Guid Ride, Guid Seat, CoopRideMember[] Members);
    internal static class AccountScope
    {
        internal static bool IsPrimaryUser(CoopRideLaunch.LocalAccount account, object config) => false;
    }
    internal static class WtsSessionQuery
    {
        internal sealed record Login(long LogonTime);
        internal static Login ReadIdentity(int sessionId) => new(42);
    }
    internal static class LanAgentLogs
    {
        internal static string RecordAccountFor(CoopRideLaunch.LocalAccount account) => account.UserName;
    }
    internal static class RunRecordStore
    {
        internal static Task<BgiCoopSeatEvidence> ReadNativeCoopSeatAsync(string user, string group, string uid,
            DateTimeOffset start, DateTimeOffset end, CancellationToken ct) => Task.FromResult(default(BgiCoopSeatEvidence));
    }
    internal static class CoopMainOnlineRuntime
    {
        internal static AutomationFlow? Flow;
        internal static bool Available => true;
        internal static AutomationFlow? FindFlow(CoopMainOnlineKey key) => Flow?.Id == key.FlowId ? Flow : null;
        internal static bool IsCurrentDailyHostedRun(AutomationFlow flow) => flow.Enabled && !flow.Paused;
    }

    internal sealed record CoopMainRoleWindow(LocalRole Role)
    {
        internal LocalRole RoleAt(DateTime localTime) => Role;
        internal DateOnly Cycle(DateTime localTime) => DateOnly.FromDateTime(localTime);
    }

    internal static class CoopRideLaunch
    {
        internal sealed record LocalAccount(string Id, string UserName);
        private static readonly SemaphoreSlim Installation = new(1, 1);
        internal static LocalAccount[] LocalAccounts() => [new("local", "Ordinary Fixture User")];
        internal static SemaphoreSlim InstallationGate(string executable) => Installation;
    }

    internal static class BgiPathResolver
    {
        internal static string Executable = "";
        internal static string GetPath(string user) => Executable;
        internal static string GetBoundPath(string user) => Executable;
        internal static bool HasSharedBoundDirectory(string user, string executable) => false;
    }

    internal static class SessionService
    {
        internal sealed record Session(int Id);
        internal static int CurrentSessionId => 42;
        internal static Task<Session[]> QueryAsync() => Task.FromResult<Session[]>([new(CurrentSessionId)]);
        internal static Session? Find(Session[] sessions, string user) => sessions.SingleOrDefault();
    }

    public static partial class FlowRunner
    {
        internal static Func<bool> BindLocalSession(string id, int sessionId, object config, Func<bool> allowed, out string sid)
        {
            sid = "S-1-5-21-Fixture";
            return allowed;
        }
    }

    public static partial class BgiDataCenter
    {
        internal static string[] ListConfigs(string account, string type) =>
            type == "OneDragon" ? ["本车失败", "手动 日常", "定时 日常"] : ["正常后续"];
    }

    internal static class RelayClient
    {
        internal sealed record RelayResponse(bool Ok, string Info, uint BgiChildPid, bool? BgiForegroundConfirmed,
            long? BgiReadyStartUtcTicks = null, string Message = "");
    }

    internal static class SystemLauncher
    {
        internal sealed record Result(bool Ok = false, string Message = "", int Pid = 0, bool SessionMismatch = false, bool BgiAlreadyRunning = false,
            string DispatchRoute = "", bool? BgiForegroundConfirmed = null, bool BgiWindowReady = false);
        internal static readonly List<string> Launches = [];
        internal static Action? BeforeDispatch;
        internal static Task<Result> LaunchRoleBgiAsync(int sessionId, string ownerSid, string exe, string arguments,
            string path, bool closeGame, int waitSeconds, Func<bool> allowed, CancellationToken ct,
            Func<Func<bool>, bool>? prepareAfterStop = null)
        {
            BeforeDispatch?.Invoke();
            if (!allowed() || prepareAfterStop?.Invoke(allowed) == false) return Task.FromResult(new Result(false, "Fixture rejected"));
            Launches.Add(arguments);
            return Task.FromResult(new Result(true, "Fixture started", 1234));
        }
    }

    internal static class BgiTaskPreparer
    {
        internal static int FindBgiPid(int sessionId, string exe) => 0;
        internal static bool HasRunningProcess(int sessionId, string exe) => false;
    }

    internal static class BgiProcessProbe
    {
        internal static long StartedTicks;
        internal static long ReadStartedTicks(SafeProcessHandle process) => StartedTicks;
        internal static int ReadSessionId(int pid) => SessionService.CurrentSessionId;
        internal static bool IsProcessReadError(Exception ex) => false;
        internal static bool TryRead<T>(System.Diagnostics.Process candidate, Func<SafeProcessHandle, T> read, out T value)
            => throw new NotSupportedException();
        internal static SafeProcessHandle TryOpenLive(int pid) => new(new IntPtr(pid), ownsHandle: false);
        internal static string ReadImage(SafeProcessHandle process) => BgiPathResolver.Executable;
        internal static bool Exited;
        internal static bool MatchesLiveSession(SafeProcessHandle process, int pid, int session, long startedTicksUtc) => !Exited;
    }

    internal static class BrokerSecurity
    {
        internal static (string Sid, int SessionId) InspectProcess(int pid) => ("S-1-5-21-Fixture", SessionService.CurrentSessionId);
    }

    internal static class ApplicationLog
    {
        internal static void Write(string category, string text) { }
    }

    internal static class CoopModuleActivity
    {
        internal static void Write(string account, Guid seat, string action, string result, string? reason, int? sessionId = null) { }
    }
}

namespace SoulLink.Views
{
    internal sealed partial class CoopPresenceAccess(NativeCoopHost host, CoopSelection configured, INativeCoopJournal journal,
        INativeCoopPorts ports)
    {
        internal sealed record LocalRoleSettings(bool Main, string LocalAccountId);
        internal sealed record RoleStatus(LocalRoleSettings Settings, CoopPresenceRide? Ride, bool RideIsCurrent);
        internal sealed record Seat(CoopSelection Selection);
        private sealed record Profile(bool Main, string LocalAccountId, string Uid);
        private sealed record Notice(Guid LeaseId);
        private sealed record PresenceError(string? Error);
        private readonly Profile _profile = new(configured.Role == LocalRole.Main, "local", "123456789");
        private readonly SemaphoreSlim _write = new(1, 1);
        private SemaphoreSlim WriteGate(CoopSelection selection) => _write;
        internal CoopSelection? Standby { get; set; }
        internal CoopSelection CurrentLeaseRole(CoopSelection selection) => Standby ?? selection;
        internal Func<Guid, Guid, LocalRole, HttpStatusCode>? IdleRequest { get; set; }
        internal bool AlternateStopped { get; private set; }
        private bool RecordMainRoleManualStop(Profile profile) => StoppedWindow = true;
        private bool RecordAlternateWaitingStop(CoopSelection selection, Profile profile) => AlternateStopped = true;
        private readonly TimeProvider _clock = TimeProvider.System;
        private readonly SemaphoreSlim _role = new(1, 1);
        private readonly ConcurrentDictionary<Guid, Notice> _pushedAssignments = new();
        private readonly ConcurrentDictionary<Guid, Notice> _pushedTerminations = new();
        private readonly bool _assignmentStreamReady = true;
        internal NativeCoopHost Host { get; } = host;
        internal bool RideIsCurrent;
        internal CoopHostedRideFailure? VerifiedFailure;
        internal CoopMainRoleWindow? Window { get; set; }
        internal bool StoppedWindow { get; set; }
        internal bool Eligible = true;
        internal bool AssignOnWaitingRead { get; set; }
        internal bool SignaledToAwait { get; private set; }

        internal void PushAssignment(Guid lease) => _pushedAssignments[configured.Seat] = new(lease);
        private RoomState? ReadSlot(CoopSelection selection) => journal.Read(selection.Account).Rooms.GetValueOrDefault(selection.Room);
        private OnlineReceipt? ReadLease(CoopSelection selection) => ReadSlot(selection)?.Online is { } online
            ? Host.ReadVerifiedOnline(selection, online.CommandId) : null;
        private Profile? Find(CoopSelection selection) => IsAuthorized(selection) ? _profile : null;
        private CoopMainRoleWindow? RoleWindow(Profile profile) => Window;
        private bool RoleWindowManuallyStopped(Profile profile, CoopMainRoleWindow window, DateTime now) => StoppedWindow;
        private SemaphoreSlim RoleGate(CoopSelection selection) => _role;
        internal Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection selection, OnlineCommand command, Func<bool> current, CancellationToken ct) =>
            ports.ReadOnlineAsync(selection, command, current, ct);
        private Task<HttpResponseMessage> SendAsync(Profile profile, string action, Guid command, Guid? lease,
            CancellationToken ct, LocalRole effectiveRole)
        {
            if (action == "idle-offline" && IdleRequest != null)
                return Task.FromResult(new HttpResponseMessage(IdleRequest(command, lease!.Value, effectiveRole)));
            if (AssignOnWaitingRead && lease.HasValue)
            {
                PushAssignment(lease.Value);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            SignaledToAwait = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                { Content = JsonContent.Create(new PresenceError("assignment_not_found")) });
        }

        internal Seat[] AuthorizedSeats() => [new(configured)];
        internal bool IsAuthorized(CoopSelection selection) => Eligible && (selection == configured || selection == Standby);
        internal bool HasUniqueSessionBinding(CoopSelection selection) => IsAuthorized(selection);
        internal LocalRoleSettings? ReadRoleSettings(CoopSelection selection) => IsAuthorized(selection) ? new(true, "local") : null;
        internal RoleStatus? ReadRoleStatus(CoopSelection selection) => ReadRoleSettings(selection) is { } settings
            ? new(settings, Host.GameSeats.ReadPresenceRide(selection), RideIsCurrent) : null;
        internal CoopManualHostTasks? _rideRules;
        private readonly bool _rideRulesSuspended = false;
        internal string? ReadModerationReason(CoopSelection selection) => ReadSlot(selection)?.Online?.TerminalReason;
        internal CoopHostedRideFailure? ReadHostedRideSettlement(CoopSelection selection, string account, Guid command, bool refresh) =>
            Host.GameSeats.ReadSettledHostedRide(selection, command) is { } ride && ride.LocalAccountId == account &&
                ride.CompletedOnlineCommand != command ? VerifiedFailure : CoopHostedRideFailure.None;
    }
}
