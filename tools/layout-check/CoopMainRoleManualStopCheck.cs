using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Views;

string temporary = Directory.CreateTempSubdirectory("SoulLink-CoopManualStop-").FullName;
try
{
    DateTime day = new(2026, 12, 12);
    var timed = new TestClock(day.AddHours(4));
    var gatedSeat = new CoopSelection(Guid.NewGuid(), CoopPresenceAccess.RoomId, LocalRole.Main);
    var timedRules = new TestRules { Window = new(new(4, 0), new(12, 0), Guid.NewGuid()), CheckSolo = true };
    var timedAccess = new CoopPresenceAccess(temporary, timed, gatedSeat, timedRules);
    await timedAccess.Scan();
    Check(timedAccess.Writes.Count == 0 && timedAccess.Preparations == 0, "start time alone cannot start standby");
    Check(await timedAccess.JoinOnlineAsync(gatedSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Rejected &&
        timedAccess.ExplainRejectedManualJoin(gatedSeat).Contains("单人狗粮"), "manual guest join requires completion");
    var today = new AccountState("synthetic", true, DogfoodEndingRoute.EndingA, "2026/12/12");
    foreach (var bad in new[] { today with { DogfoodDate = "2026/12/11" }, today with { AccountId = "other" },
        today with { DogfoodRoute = DogfoodEndingRoute.Unknown }, today with { DogfoodValid = false } })
    {
        AccountStateCenter.Value = bad;
        await timedAccess.Scan();
        Check(timedAccess.Preparations == 0, "wrong day, wrong account or incomplete result remains offline");
    }
    AccountStateCenter.Value = today;
    AccountStateCenter.IsSnapshotCurrent = false;
    Check(await timedAccess.JoinScheduledOnlineAsync(gatedSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Rejected,
        "stale snapshot cannot requeue");
    AccountStateCenter.IsSnapshotCurrent = true;
    timed.Now = day.AddHours(6);
    await timedAccess.Scan();
    Check(timedAccess.Writes.SequenceEqual([LocalRole.Alternate]), "later completion triggers standby inside the window");
    timed.Now = day.AddHours(12);
    await timedAccess.Scan();
    Check(timedAccess.Writes.SequenceEqual([LocalRole.Alternate, LocalRole.Main]), "confirmed guest can still switch to host");
    // Exercise the same leave operation used by scheduled role changes and targeted automation.
    var leaveSeat = gatedSeat with { Seat = Guid.NewGuid() };
    var leaveClock = new TestClock(day.AddHours(6));
    var leaveRules = new TestRules { Window = timedRules.Window };
    var leave = new CoopPresenceAccess(temporary, leaveClock, leaveSeat, leaveRules);
    await leave.Scan();
    var leaveCommand = Guid.NewGuid();
    Check(leave.Writes.SequenceEqual([LocalRole.Alternate]) &&
        await leave.OfflineWaitingAsync(leaveSeat, leaveCommand, () => true, default) &&
        leave.StoppedUntilNextStart(leaveSeat) == leaveRules.Window!.Start,
        "targeted exit of a standby lease stops the configured main role");
    Check(await leave.OfflineWaitingAsync(leaveSeat, leaveCommand, () => true, default) && leave.IdleLeaves == 1,
        "replaying a confirmed waiting exit does not issue another write");
    leaveClock.Now = day.AddHours(13);
    await leave.Scan();
    Check(leave.Writes.Count == 1, "targeted standby exit suppresses the same cycle's host phase");
    var reopened = new CoopPresenceAccess(temporary, leaveClock, leaveSeat, leaveRules);
    await reopened.Scan();
    Check(reopened.Writes.Count == 0 && reopened.StoppedUntilNextStart(leaveSeat) == leaveRules.Window.Start,
        "targeted exit survives restart in the same cycle");
    leaveClock.Now = day.AddDays(1).AddHours(4);
    await reopened.Scan();
    Check(reopened.Writes.SequenceEqual([LocalRole.Alternate]), "targeted exit expires on the next cycle");
    Console.WriteLine("PASS targeted standby exit, receipt replay, same-cycle hold, restart and next cycle.");
    var missed = new CoopPresenceAccess(temporary, timed, gatedSeat with { Seat = Guid.NewGuid() },
        new TestRules { Window = timedRules.Window, CheckSolo = true });
    await missed.Scan();
    Check(missed.Writes.Count == 0, "missing standby phase never jumps directly to host");
    timed.Now = day.AddDays(1).AddHours(4);
    await missed.Scan();
    Check(missed.Writes.Count == 0, "yesterday cannot unlock a new business day");
    AccountStateCenter.Value = today with { DogfoodRoute = DogfoodEndingRoute.EndingB, DogfoodDate = "2026/12/13" };
    await missed.Scan();
    Check(missed.Writes.SequenceEqual([LocalRole.Alternate]), "route B is also a completed solo run");

    var clock = new TestClock(day.AddHours(5).AddMinutes(20));
    var seat = new CoopSelection(Guid.NewGuid(), CoopPresenceAccess.RoomId, LocalRole.Main);
    var rules = new TestRules { Window = new(new(5, 20), new(11, 0), Guid.NewGuid()) };
    Check(!rules.Window.AllowsJoin(day.AddHours(18), guestConfirmed: false, stopped: true, manual: true),
        "manual join skips the automatic stop but still requires the configured standby phase");
    var access = new CoopPresenceAccess(temporary, clock, seat, rules);
    await access.Scan();
    Check(access.Writes.SequenceEqual([LocalRole.Alternate]), "05:20 automatically joins as standby");
    clock.Now = day.AddHours(11);
    await access.Scan();
    Check(access.Writes.SequenceEqual([LocalRole.Alternate, LocalRole.Main]), "11:00 automatically switches to host");

    clock.Now = day.AddHours(17);
    access.DropLease();
    await access.Scan();
    Check(access.Writes.Count == 3 && access.Writes[^1] == LocalRole.Main, "an ordinary lease loss still retries");
    clock.Now = day.AddHours(18).AddMinutes(40);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var leaving = access.ManualStopBoundaryAsync(entered, finish.Task);
    await entered.Task;
    var queued = access.JoinScheduledOnlineAsync(seat, Guid.NewGuid(), () => true, default);
    Check(!queued.IsCompleted, "an automatic join waits behind the manual stop");
    await access.Scan();
    finish.SetResult();
    await leaving;
    Check(await queued == CoopWriteOutcome.Rejected && access.Writes.Count == 3,
        "an already queued automatic join observes the manual stop after releasing the lock");
    await access.Scan();
    Check(access.Writes.Count == 3 && access.Preparations == 3, "18:40 offline suppresses local preparation and rejoin");

    access = new CoopPresenceAccess(temporary, clock, seat, rules);
    clock.Now = day.AddDays(1).AddHours(1);
    await access.Scan();
    Check(access.Writes.Count == 0 && access.Preparations == 0, "restart and midnight preserve the same stopped cycle");
    Check(await access.JoinOnlineAsync(seat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Confirmed &&
        access.Writes.SequenceEqual([LocalRole.Main]), "user can explicitly rejoin while the cycle is stopped");
    access.DropLease();
    await access.Scan();
    Check(access.Writes.Count == 1, "manual join does not clear the automatic stop");

    clock.Now = day.AddDays(1).AddHours(5).AddMinutes(20);
    await access.Scan();
    Check(access.Writes.SequenceEqual([LocalRole.Main, LocalRole.Alternate]), "next cycle automatically joins at 05:20");
    clock.Now = day.AddDays(1).AddHours(11);
    await access.Scan();
    Check(access.Writes[^1] == LocalRole.Main && access.Writes.Count == 3, "next cycle still switches to host");

    rules.HoldAfterRide = true;
    access.DropLeaseAfterRide(clock.Now);
    await access.Scan();
    Check(access.Writes.Count == 3, "an existing post-ride hold remains in force");
    rules.HoldAfterRide = false;

    var standbySeat = seat with { Seat = Guid.NewGuid() };
    var restarted = new CoopPresenceAccess(temporary, clock, standbySeat, rules);
    restarted.RestoreRejectedStandbyWithPendingRelease(canceled: false);
    Check(restarted.CurrentLeaseRole(standbySeat).Role == LocalRole.Alternate,
        "restart keeps the prior standby role until its persisted release can be settled");
    await restarted.Scan();
    Check(restarted.Writes.Count == 0, "pending release still blocks switching role");
    restarted.RestoreRejectedStandbyWithPendingRelease(canceled: true);
    clock.Now = day.AddDays(2).AddHours(5).AddMinutes(20);
    await restarted.Scan();
    Check(restarted.Writes.SequenceEqual([LocalRole.Alternate]),
        "a canceled historical release cannot block the following standby phase");

    var otherSeat = seat with { Seat = Guid.NewGuid() };
    var other = new CoopPresenceAccess(temporary, clock, otherSeat, new TestRules());
    Check(await other.JoinScheduledOnlineAsync(otherSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Confirmed,
        "an ordinary scheduled tree without a main role window can still join");
    var alternateSeat = otherSeat with { Seat = Guid.NewGuid(), Role = LocalRole.Alternate };
    var alternate = new CoopPresenceAccess(temporary, clock, alternateSeat, new TestRules());
    var failedRide = Guid.NewGuid();
    alternate.GuestResult(failedRide);
    alternate.GuestResult(failedRide);
    Check(!alternate.Paused, "replayed receipts are one failure");
    alternate.GuestResult(Guid.NewGuid(), success: true);
    alternate.GuestResult(Guid.NewGuid());
    Check(!alternate.Paused, "successful positioning resets the streak");
    alternate.GuestResult(Guid.NewGuid());
    Check(alternate.Paused && await alternate.JoinScheduledOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default)
        == CoopWriteOutcome.Rejected, "two consecutive failed rides suspend only automatic guest joins");
    alternate.JoinResult = CoopWriteOutcome.Rejected;
    Check(await alternate.JoinOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default)
        == CoopWriteOutcome.Rejected && alternate.Paused, "rejected manual join keeps the pause");
    alternate.JoinResult = CoopWriteOutcome.Confirmed;
    alternate.ManuallyStoppedAlternateDay = DateOnly.FromDateTime(clock.Now);
    Check(await alternate.JoinScheduledOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Rejected &&
        await alternate.JoinOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Confirmed,
        "a stopped alternate rejects a stale automatic join and keeps explicit manual join");
    Check(!alternate.Paused && alternate.ManuallyStoppedAlternateDay == null, "confirmed manual login resumes alternate cycling");
    alternate.DropLease();
    Check(await alternate.JoinScheduledOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Confirmed,
        "same-day requeue succeeds after manual login");
    alternate.DropLease();
    alternate.ManuallyStoppedAlternateDay = DateOnly.FromDateTime(clock.Now);
    Check(await alternate.JoinOnlineAsync(alternateSeat, Guid.NewGuid(), () => false, default) == CoopWriteOutcome.Rejected &&
        alternate.ManuallyStoppedAlternateDay != null, "rejected login cannot resume the schedule");
    alternate.JoinResult = CoopWriteOutcome.Unknown;
    var uncertain = Guid.NewGuid();
    Check(await alternate.JoinOnlineAsync(alternateSeat, uncertain, () => true, default) == CoopWriteOutcome.Unknown &&
        alternate.ManuallyStoppedAlternateDay != null && alternate.ResumeCommand == uncertain, "uncertain manual login waits for its own receipt");
    alternate.DropLease();
    alternate.ConfirmDelayed(Guid.NewGuid());
    await alternate.JoinOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default);
    Check(alternate.ManuallyStoppedAlternateDay != null, "an unrelated lease cannot resume the schedule");
    alternate.ConfirmDelayed(uncertain);
    await alternate.JoinOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default);
    Check(alternate.ManuallyStoppedAlternateDay == null && alternate.ResumeCommand == Guid.Empty,
        "a verified delayed receipt resumes the same manual request");
    alternate.DropLease();
    alternate.ManuallyStoppedAlternateDay = DateOnly.FromDateTime(clock.Now);
    alternate.JoinResult = CoopWriteOutcome.Confirmed;
    clock.Now = clock.Now.AddDays(1);
    Check(await alternate.JoinScheduledOnlineAsync(alternateSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Confirmed,
        "the alternate's next schedule can dispatch");
    var canceled = new CoopPresenceAccess(temporary, clock, otherSeat, new TestRules());
    canceled.RestoreCanceledLease();
    Check(await canceled.JoinOnlineAsync(otherSeat, Guid.NewGuid(), () => true, default) == CoopWriteOutcome.Unknown &&
        canceled.Writes.Count == 0, "a positive readback of a canceled lease does not report a new join or send another write");
    Console.WriteLine("PASS main role solo prerequisites, business day rollover, manual stop, restart, concurrent join, next cycle and lease retry.");
}
finally { Directory.Delete(temporary, recursive: true); }

static void Check(bool condition, string explanation)
{
    if (!condition) throw new InvalidOperationException(explanation);
}

internal sealed class TestClock(DateTime now) : TimeProvider
{
    internal DateTime Now = now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
}

internal sealed class TestRules : ICoopMainRoleWindowSource, IServiceProvider
{
    internal bool CheckSolo;
    public object? GetService(Type type) => CheckSolo && type == typeof(Func<string, DateTime, string>)
        ? (Func<string, DateTime, string?>)CoopSoloPrerequisite.WaitingReason : null;
    internal CoopMainRoleWindow? Window { get; init; }
    internal bool HoldAfterRide;
    private DateOnly? _confirmed;
    public CoopMainRoleWindow? RoleWindow(CoopMainOnlineKey key, string accountId) => Window;
    public bool GuestCycleConfirmed(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) => _confirmed == cycle;
    public void ConfirmGuestCycle(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) => _confirmed = cycle;
    public bool HoldRoleWindowAfterRide(CoopPresenceAccess access, CoopSelection selection, CoopPresenceRide ride) => HoldAfterRide;
}

namespace SoulLink.CoopDogfood.Native
{
    internal enum LocalRole { Main, Alternate }
    internal enum CoopWriteOutcome { Rejected, Confirmed, Pending, Unknown, Denied, RoleMismatch }
    internal sealed record CoopSelection(Guid Seat, Guid Room, LocalRole Role);
}

namespace SoulLink.Services
{
    internal enum DogfoodEndingRoute { Unknown, EndingA, EndingB }
    internal sealed record AccountState(string AccountId, bool DogfoodValid, DogfoodEndingRoute DogfoodRoute, string DogfoodDate);
    internal static class AccountStateCenter
    {
        internal static bool IsSnapshotCurrent = true;
        internal static AccountState? Value;
        internal static AccountState? Get(string accountId) => Value;
    }
    internal static class DogfoodRecordReader
    {
        internal static DateTime CurrentBusinessDay(DateTime now) => now.AddHours(-4).Date;
    }
    internal sealed record CoopMainOnlineKey(string FlowId)
    {
        internal static bool TryFrom(CoopSelection selection, out CoopMainOnlineKey key)
        {
            key = new(selection.Seat.ToString("N"));
            return selection.Role == LocalRole.Main;
        }
    }
    internal sealed record CoopRideMember;
    internal sealed record BgiCoopSeatEvidence;
    internal static class App
    {
        internal static bool IsCoopClient => false;
        internal static bool CoopClientAuthorized => false;
    }
    internal static class RemoteLink
    {
        internal static (bool SignedIn, bool Unused) State => (true, false);
    }
    internal static class ApplicationLog
    {
        internal static void Write(string category, string message)
        {
            if (!message.StartsWith("feature=coop_presence phase=manual_join ", StringComparison.Ordinal) &&
                !message.StartsWith("feature=coop_presence phase=manual_reconcile ", StringComparison.Ordinal))
                throw new InvalidOperationException(message);
        }
    }
    internal static class CoopModuleActivity
    {
        internal static void Write(string account, Guid seat, string action, string status, string? reason = null) { }
    }
}

namespace SoulLink.Views
{
    internal sealed record CoopAlternateScheduleSettings;
    internal sealed record CoopPresenceRide(Guid Lease, DateTimeOffset StartedAt, Guid CompletedOnlineCommand);

    internal sealed partial class CoopPresenceAccess : ICoopScheduledSessionRules
    {
        private sealed record Profile(Guid Seat, string LocalAccountId, bool Main, string GroupName, string StandbyGroupName);
        private sealed record Online(CoopWriteOutcome Status, Guid CommandId, Guid Lease, bool RecheckRequired = false);
        private sealed record Release(bool Closed);
        private sealed record Slot(CoopSelection Selection, Online Online, bool Canceled = false, Release? GuestRelease = null,
            CoopPresenceRide? PresenceRide = null)
        {
            internal bool HasPendingPresenceGuestRelease => !Canceled && Selection.Role == LocalRole.Alternate &&
                GuestRelease is { Closed: false } && PresenceRide != null;
        }
        private sealed record Assignment(Guid LeaseId);
        private readonly Dictionary<Guid, Assignment> _pushedAssignments = [];
        private readonly SemaphoreSlim _roleGate = new(1);
        private readonly SemaphoreSlim _writeGate = new(1);
        private readonly TestClock _clock;
        private readonly TestRules _rideRules;
        private readonly Profile _profile;
        private readonly FixtureHost Host;
        private Slot? _slot;

        internal static readonly Guid RoomId = Guid.NewGuid();
        internal List<LocalRole> Writes { get; } = [];
        internal int Preparations { get; private set; }
        internal DateOnly? ManuallyStoppedAlternateDay { get; set; }
        internal CoopWriteOutcome JoinResult = CoopWriteOutcome.Confirmed;
        private readonly object _gate = new();
        internal Guid ResumeCommand;
        internal void ConfirmDelayed(Guid command) =>
            _slot = new(Seat(_profile).Selection, new(CoopWriteOutcome.Confirmed, command, Guid.NewGuid()));
        private sealed record AlternatePlan(DateOnly? ManuallyStoppedDay, Guid ManualResumeCommand,
            DateOnly? StartedDay = null, Guid ScheduleOnlineCommand = default, GuestFailures? Failures = null);
        private GuestFailures? _failures;
        internal bool Paused => _failures?.Paused == true;
        internal void GuestResult(Guid ride, bool success = false) =>
            RecordGuestResult(Seat(_profile, LocalRole.Alternate).Selection, _profile, ride, success);
        private AlternatePlan ReadAlternatePlan(Profile _) => new(ManuallyStoppedAlternateDay, ResumeCommand, Failures: _failures);
        private bool ReplaceAlternatePlan(CoopSelection selection, Profile profile, AlternatePlan before, AlternatePlan after)
        {
            if (ReadAlternatePlan(profile) != before) return false;
            ManuallyStoppedAlternateDay = after.ManuallyStoppedDay;
            ResumeCommand = after.ManualResumeCommand;
            _failures = after.Failures;
            return true;
        }
        private ICoopScheduledSessionRules ScheduledSessionRules => this;

        internal CoopPresenceAccess(string root, TestClock clock, CoopSelection selection, TestRules rules)
        {
            _clock = clock;
            _rideRules = rules;
            _profile = new(selection.Seat, "synthetic", selection.Role == LocalRole.Main, "host", rules.Window != null ? "guest" : "");
            _mainRoleManualStops = new(root);
            Host = new(this);
        }

        internal Task Scan() => MaintainMainRoleWindowAsync(Seat(_profile).Selection, default);
        internal void DropLease() => _slot = null;
        internal void DropLeaseAfterRide(DateTime started) => _slot = new(Seat(_profile).Selection,
            new(CoopWriteOutcome.Rejected, Guid.NewGuid(), Guid.Empty),
            PresenceRide: new(Guid.NewGuid(), new DateTimeOffset(started, TimeSpan.Zero), Guid.NewGuid()));
        internal void RestoreRejectedStandbyWithPendingRelease(bool canceled) => _slot = new(Seat(_profile, LocalRole.Alternate).Selection,
            new(CoopWriteOutcome.Rejected, Guid.NewGuid(), Guid.Empty), Canceled: canceled, GuestRelease: new(false),
            PresenceRide: new(Guid.NewGuid(), _clock.GetUtcNow(), Guid.Empty));
        internal void RestoreCanceledLease() => _slot = new(Seat(_profile).Selection,
            new(CoopWriteOutcome.Confirmed, Guid.NewGuid(), Guid.NewGuid()), Canceled: true);

        internal async Task ManualStopBoundaryAsync(TaskCompletionSource entered, Task finish)
        {
            await _roleGate.WaitAsync();
            try
            {
                if (!RecordMainRoleManualStop(_profile)) throw new InvalidOperationException("Missing role window");
                entered.SetResult();
                await finish;
                DropLease();
            }
            finally { _roleGate.Release(); }
        }

        private Profile? Find(CoopSelection selection) => selection.Seat == _profile.Seat ? _profile : null;
        private static (CoopSelection Selection, Profile Profile) Seat(Profile profile, LocalRole? role = null)
            => (new(profile.Seat, RoomId, role ?? (profile.Main ? LocalRole.Main : LocalRole.Alternate)), profile);
        private bool AlternateScheduleManuallyStopped(CoopSelection selection, Profile profile)
            => ManuallyStoppedAlternateDay == DateOnly.FromDateTime(_clock.Now);
        private static bool AutomaticOnlineStopped(CoopSelection _, Profile __) => false;
        private Slot? ReadSlot(CoopSelection _) => _slot;
        private Guid? ReadLease(CoopSelection _) => _slot is { Canceled: false, Online: { Status: CoopWriteOutcome.Confirmed } online }
            ? online.Lease : null;
        private SemaphoreSlim RoleGate(CoopSelection _) => _roleGate;
        private SemaphoreSlim WriteGate(CoopSelection _) => _writeGate;
        private static bool HasUniqueSessionBinding(CoopSelection _) => true;
        private static bool HasRoleImage(CoopSelection _) => true;
        private bool HasHostedAssignment(CoopSelection selection) =>
            _pushedAssignments.TryGetValue(selection.Seat, out var assignment) && assignment.LeaseId == ReadLease(selection);
        private static bool RecordAlternateWaitingStop(CoopSelection selection, Profile profile) =>
            throw new InvalidOperationException("A main role in standby must not stop an alternate schedule.");
        internal int IdleLeaves { get; private set; }
        private static bool HasLaunchProfile(Profile _, LocalRole role) => true;
        private static bool HasCompletedHostedRide(CoopSelection _, Guid command) => false;

        private Task<HttpResponseMessage> SendAsync(Profile profile, string action, Guid command, Guid? lease, CancellationToken ct,
            LocalRole effectiveRole = LocalRole.Main)
        {
            ct.ThrowIfCancellationRequested();
            if (action != "idle-offline" || command == Guid.Empty || profile != _profile ||
                _slot is not { Canceled: false, Online.Status: CoopWriteOutcome.Confirmed } slot ||
                slot.Selection.Role != effectiveRole || slot.Online.Lease != lease)
                throw new InvalidOperationException("Expected a request for the current idle lease and effective role.");
            // Keep the original online command available for the production receipt check.
            _slot = slot with { Online = slot.Online with { Status = CoopWriteOutcome.Rejected } };
            IdleLeaves++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }

        public Task<int?> PrepareScheduledSessionAsync(string accountId, Guid seat, Func<bool> current, CancellationToken ct)
        {
            if (!current()) return Task.FromResult<int?>(null);
            Preparations++;
            return Task.FromResult<int?>(1);
        }

        private sealed class FixtureHost(CoopPresenceAccess access)
        {
            internal Guid? ReadVerifiedOnline(CoopSelection selection, Guid command) =>
                access._slot?.Online.CommandId == command ? access.ReadLease(selection) : null;
            internal (CoopWriteOutcome Online, Guid CommandId) Read(CoopSelection _)
                => (access._slot is { Canceled: true, Online.Status: CoopWriteOutcome.Confirmed }
                        ? CoopWriteOutcome.Unknown : access._slot?.Online.Status ?? CoopWriteOutcome.Rejected,
                    access._slot?.Online.CommandId ?? Guid.Empty);
            internal Task<CoopWriteOutcome> ReconcileOnlineAsync(CoopSelection selection, Func<bool> authorize, CancellationToken ct)
                => Task.FromResult(access._slot?.Online.Status ?? CoopWriteOutcome.Rejected);
            internal Task<CoopWriteOutcome> ReconcileOnlineAsync(CoopSelection selection, Guid command, Func<bool> authorize, CancellationToken ct)
                => ReconcileOnlineAsync(selection, authorize, ct);
            internal Task<CoopWriteOutcome> ResumeRosterAsync(CoopSelection selection, Guid command, Func<bool> authorize, CancellationToken ct, Guid original) =>
                throw new InvalidOperationException("ordinary joins must not resume a canceled roster");
            internal Task<CoopWriteOutcome> SetOnlineAsync(CoopSelection selection, Guid command, Func<bool> authorize, CancellationToken ct)
            {
                if (!authorize()) return Task.FromResult(CoopWriteOutcome.Rejected);
                access.Writes.Add(selection.Role);
                access._slot = new(selection, new(access.JoinResult, command, Guid.NewGuid()));
                return Task.FromResult(access.JoinResult);
            }
        }
    }
}
