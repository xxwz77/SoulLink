using SoulLink.CoopDogfood.Native;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;
using SoulLink.Views;
using static SoulLink.Views.CoopRideAttribution;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

var host = new CoopRideHistoryMember(Guid.NewGuid(), "房主甲", "main", 1, null);
var waiting = new CoopRideHistoryMember(Guid.NewGuid(), "被取消乙", "alternate", 0, null);
var guest = new CoopRideHistoryMember(Guid.NewGuid(), "上报丙", "alternate", 0, ["guest-start-failed"]);
var other = new CoopRideHistoryMember(Guid.NewGuid(), "等待丁", "alternate", 0, ["guest-join-waiting"]);
var ride = new CoopRideHistoryItem("failed", "guest-start-failed", null, [host, waiting, guest, other]);
Check(Describe(ride) == (null, "故障定位 · 小号 上报丙（自报启动失败）"), "One matching self-report identifies the source");
Check(Describe(ride with { Members = [host, waiting with { JoinReports = guest.JoinReports }, guest, other] })
    .Summary.StartsWith("多名小号"), "Two reports cannot identify a single actor");
foreach (string reason in new[] { "explicit-player-failure", "coop-prohibited" })
{
    var verified = Describe(ride with { OutcomeReason = reason, ResponsibleSeat = guest.Seat });
    Check(verified.Responsible == guest.Seat && verified.Summary.StartsWith("已判责"), "Keep verified ruling for " + reason);
}
foreach (var code in new[] { "guest-start-failed", "guest-route-failed", "guest-executor-failed", "guest-template-unavailable" })
{
    var reporter = guest with { JoinReports = [code] };
    var item = ride with { OutcomeReason = code, Members = [host, reporter, waiting, other] };
    var (responsible, source) = Describe(item);
    Check(responsible == null && source.Contains(guest.Name) && !source.Contains(waiting.Name) &&
        !source.Contains(other.Name), "Only the reporting guest is named for " + code);
    Check(MissingEntry(reporter) == (code != "guest-route-failed"), "Route failure confirms entry");
}
Check(!MissingEntry(guest with { ObservedPosition = 2 }) &&
    !MissingEntry(guest with { JoinReports = ["guest-entered"] }) &&
    !MissingEntry(waiting with { ObservedPosition = null }), "Entry evidence and absent legacy field");
Check(!Describe(ride with { OutcomeReason = "guest-executor-failed" }).Summary.Contains(guest.Name),
    "An unrelated error cannot identify a guest");
Check(Describe(ride with { ResponsibleSeat = host.Seat }).Responsible == host.Seat &&
    Describe(ride with { ResponsibleSeat = Guid.NewGuid() }).Responsible == null, "Verified member takes priority");
Check(Describe(ride with { Outcome = "succeeded", ResponsibleSeat = host.Seat }) == (null, ""),
    "Success never accuses a member");
foreach (string reason in new[] { "readiness-timeout", "join-timeout", "placeholder-timeout" })
{
    var result = Describe(ride with { OutcomeReason = reason });
    Check(result.Responsible == null && result.Summary.Contains("超时") && !result.Summary.Contains(waiting.Name),
        "Timeout alone is inconclusive");
}
foreach (string reason in new[] { "group-failed", "script-failed", "host-offline" })
{
    var result = Describe(ride with { OutcomeReason = reason });
    Check(result.Responsible == null && result.Summary.Contains(host.Name), "Host evidence for " + reason);
}

var selection = new CoopSelection(LocalRole.Alternate, Guid.NewGuid());
var request = new CoopPresenceRide("test", Guid.NewGuid());
var access = new CoopPresenceAccess();
var settings = new CoopLaunchSettings();
bool current = true;
CoopPausedGuestClose? Capture() => CoopPausedGuestClose.Capture(access, selection, request, settings, () => current);
async Task VerifyExit(string name, Action? change = null, bool expected = false)
{
    access = new();
    settings = new();
    current = true;
    BgiTaskPreparer.Reset();
    using var target = Capture() ?? throw new InvalidOperationException("No captured game");
    change?.Invoke();
    await target.AfterLeaveAsync(default);
    Check(BgiTaskPreparer.Closed == expected, name);
}
await VerifyExit("Two failures, confirmed offline and leave, same game", expected: true);
await VerifyExit("Changed release", () => current = false);
await VerifyExit("Manual rejoin", () => access.Offline = false);
await VerifyExit("Account or session rebound", () => access.Unique = false);
await VerifyExit("Disabled cleanup", () => access.CloseGame = false);
await VerifyExit("New owner", () => FlowRunner.SameOwner = false);
await VerifyExit("Original game already exited", () => CoopAlternateIdleClose.Game.HasExited = true);
await VerifyExit("New BGI task", () => BgiTaskPreparer.Busy = true);
await VerifyExit("Dispatch invalidates close after releasing its lock",
    () => settings.Standby.For("test").DispatchAsync(default).GetAwaiter().GetResult().Dispose());
await VerifyExit("Owner changed immediately before exit", () => BgiTaskPreparer.BeforeExit = () => FlowRunner.SameOwner = false);
BgiTaskPreparer.Reset();
access.Paused = false;
Check(Capture() == null, "Another guest failed or this guest will requeue");
access.Paused = true;
access.CloseGame = false;
Check(Capture() == null, "Unchecked close");
access.CloseGame = true;
access.Main = true;
Check(Capture() == null, "Main role in guest window");
Console.WriteLine($"Coop guest exit and history checks passed ({checks}).");

// No process, network, Windows session or application data access in this fixture.
namespace SoulLink.CoopDogfood.Native
{
    internal enum LocalRole { Main, Alternate }
    internal enum CoopWriteOutcome { Confirmed, Rejected }
    internal record CoopSelection(LocalRole Role, Guid Seat);
    internal record CoopPresenceRide(string LocalAccountId, Guid OnlineCommand);
}
namespace SoulLink.Views
{
    internal record CoopRideHistoryMember(Guid Seat, string Name, string Role, int? ObservedPosition, string[]? JoinReports);
    internal record CoopRideHistoryItem(string Outcome, string OutcomeReason, Guid? ResponsibleSeat, CoopRideHistoryMember[] Members);
    internal record Role(bool Main, string LocalAccountId);
    internal record Schedule(bool CloseGame);
    internal sealed class CoopPresenceAccess
    {
        internal bool Main;
        internal bool CloseGame = true, Paused = true, Offline = true, Unique = true;
        internal CoopPresenceAccess Host => this;
        internal CoopWriteOutcome ReadOnline(CoopSelection s, Guid command) => Offline ? CoopWriteOutcome.Rejected : CoopWriteOutcome.Confirmed;
        internal Schedule ReadAlternateSchedule(CoopSelection s) => new(CloseGame);
        internal Role ReadRoleSettings(CoopSelection s) => new(Main, "test");
        internal bool HasUniqueSessionBinding(CoopSelection s) => Unique;
        internal bool IsAuthorized(CoopSelection s) => true;
    }
}
namespace SoulLink.Services
{
    internal static class App { internal static readonly object Config = new(); }
    internal record Account(string Id, int SessionId);
    internal record State(int SessionId, bool HasSession = true, bool LocalRuntimeSource = true, bool LanLogSource = false);
    internal static class AccountStateCenter
    {
        internal static State Get(string id) => new(7);
        internal static bool IsSnapshotCurrent => true;
    }
    internal static class AccountScope
    {
        internal static bool UsesLocalDelivery(Account account) => true;
        internal static bool IsAllowed(Account account, object config) => true;
    }
    internal static class CoopRideLaunch { internal static Account[] LocalAccounts() => [new("test", 7)]; }
    internal static class CoopModuleActivity { internal static void Write(string id, Guid seat, string action, string result, string detail) { } }
    internal static class FlowRunner
    {
        internal static bool SameOwner;
        internal static Func<bool>? BindLocalSession(string id, int session, object config, Func<bool> current, out string sid)
        {
            sid = "fixture";
            return () => session == 7 && SameOwner && current();
        }
    }
    internal static class BgiTaskPreparer
    {
        internal static bool Closed, Busy;
        internal static Action? BeforeExit;
        internal static void Reset() { Closed = Busy = false; FlowRunner.SameOwner = true; BeforeExit = null; }
        internal static bool HasRunningProcess(int session) => Busy;
        internal static Task<bool> CloseSessionGameAsync(int session, Func<bool> allowed, CancellationToken ct)
        {
            BeforeExit?.Invoke();
            Closed = allowed() && session == 7;
            CoopAlternateIdleClose.Game.HasExited = Closed;
            return Task.FromResult(Closed);
        }
    }
}
namespace SoulLink.Plugins.CoopDogfood
{
    internal sealed class CoopLaunchSettings
    {
        internal StandbyInterlock Standby { get; } = new();
        internal bool IndependentGuest(string id) => true;
    }
    internal static class CoopRideRules
    {
        internal static bool GuestPaused(CoopPresenceAccess access, CoopSelection selection) => access.Paused;
    }
    internal sealed class Process : IDisposable
    {
        internal bool HasExited;
        public void Dispose() { }
    }
    internal static class CoopAlternateIdleClose
    {
        internal static Process Game = new();
        internal static Process? OpenSessionGame(int session, string sid) => Game = new();
    }
}
