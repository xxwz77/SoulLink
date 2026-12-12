using System.Net;
using System.Net.Http.Json;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

using var fixture = new RetryFixture();
var first = fixture.Open();
var failed = await first.StartRide();
fixture.Replies.Enqueue(Reply.NoResponse);
await first.CaptureAndReport(failed, "script-failed");
Check(fixture.Attempts.Count == 1 && fixture.Pending().Single().Matches(failed),
    "explicit failure is persisted before an unacknowledged first send");
var original = fixture.Pending().Single();
var reopenedQueue = new CoopHostFailureQueue(fixture.Root, fixture.Clock);
Check(reopenedQueue.Pending(original.Binding with { Binding = Guid.NewGuid() }, original.LocalAccountId, original.HostUid).Length == 0 &&
    reopenedQueue.Pending(original.Binding, "other-local", original.HostUid).Length == 0 &&
    reopenedQueue.Pending(original.Binding, original.LocalAccountId, "123456780").Length == 0,
    "a role rebind, different local account or different host UID cannot use the original evidence");
await first.Settle(failed);
var recovered = fixture.Open();
Check(recovered.HostedFailure(failed) == null,
    "a restart holds the role window while the signed failure is still pending");
var newer = await recovered.StartRide();
Check(newer.Lease != failed.Lease && newer.Ride != failed.Ride, "a newer room lease is deliberately installed");

fixture.Replies.Enqueue(Reply.UnspecifiedConflict);
await recovered.Scan();
Check(fixture.Attempts.Count == 2 && fixture.Pending().Single().Matches(failed),
    "generic outcome conflict cannot discard the recorded failure");
fixture.Replies.Enqueue(Reply.WrongReason);
await recovered.Scan();
Check(fixture.Attempts.Count == 3 && fixture.Pending().Single().Matches(failed),
    "a signed but different reason cannot acknowledge the failure");
fixture.Replies.Enqueue(Reply.Accepted);
await recovered.Scan();
Check(fixture.Attempts.Count == 4 && fixture.Pending().Length == 0 &&
    fixture.Attempts.All(attempt => attempt == fixture.Attempts[0]) &&
    fixture.Attempts[0].Lease == failed.Lease && fixture.Attempts[0].Ride == failed.Ride,
    "all retries use the original ride, lease and idempotency command, then remove the acknowledged evidence");
await fixture.Open().Scan();
Check(fixture.Attempts.Count == 4, "no replay after acknowledging and reopening the queue");

await recovered.Cancel(newer);
Check(!recovered.Capture(newer, "group-failed"), "manual cancellation cannot be recorded as a host failure");
var ring = await recovered.StartRide();
Check(!recovered.Capture(ring with { Execution = Guid.NewGuid() }, "group-failed") &&
    !recovered.Capture(newer, "group-failed"), "a changed execution or lease cannot create a report");
Check(recovered.Capture(ring, "group-failed"), "another verified ride can queue independent evidence");
fixture.Clock.Utc += TimeSpan.FromHours(3);
await fixture.Open().Scan();
Check(fixture.Attempts.Count == 4, "a queued outcome is no longer sent at the three-hour boundary");

fixture.Clock.Utc += TimeSpan.FromSeconds(1);
await recovered.Settle(ring);
var normal = await recovered.StartRide();
RunRecordStore.NormalOutcome = new(normal.Ride, new("succeeded", "all-routes-completed", 7));
fixture.Replies.Enqueue(Reply.Accepted);
await recovered.Scan();
Check(fixture.Attempts.Count == 5 && fixture.Attempts[^1] is { Outcome: "succeeded", Reason: "all-routes-completed" } &&
    fixture.Pending().Length == 0, "ordinary signed successful outcomes still report through the existing path");
Console.WriteLine("PASS: lost failure receipt, retry after restart and newer lease, exact acknowledgment, cancellation, deadline and normal outcomes.");

static void Check(bool condition, string explanation)
{
    if (!condition) throw new InvalidOperationException(explanation);
}

internal enum Reply { NoResponse, UnspecifiedConflict, WrongReason, Accepted }
internal sealed record Attempt(Guid Ride, Guid Lease, Guid Command, string Outcome, string Reason);

internal sealed class RetryFixture : IDisposable, INativeCoopPorts, IModuleEntitlementSource, INativeCoopJournal
{
    internal readonly string Root = Directory.CreateTempSubdirectory("SoulLink-CoopHostFailureRetry-").FullName;
    internal readonly FixtureClock Clock = new();
    internal readonly Queue<Reply> Replies = [];
    internal readonly List<Attempt> Attempts = [];
    internal readonly CoopSelection Selection = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        LocalRole.Main, false, "fixture", LobbyRoomCategory.Main, Guid.NewGuid());
    internal const string HostUid = "123456789";
    internal const string LocalAccount = "ordinary-fixture";
    internal Guid ExpiredLease;
    private AccountState _state = AccountState.Empty;

    internal CoopPresenceAccess Open() => new(this);
    internal CoopHostFailureQueue.Evidence[] Pending()
    {
        CoopMainOnlineKey.TryFrom(Selection, out var key);
        return new CoopHostFailureQueue(Root, Clock).Pending(key, LocalAccount, HostUid);
    }

    public ModuleEntitlement Read(Guid account) => new(EntitlementStatus.Granted, Selection.EntitlementGeneration, Clock.Utc.AddMinutes(30));
    AccountState INativeCoopJournal.Read(Guid account) => _state;
    public bool TrySave(Guid account, long expectedRevision, AccountState replacement)
    {
        if (_state.Revision != expectedRevision) return false;
        _state = replacement;
        return true;
    }
    public Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand online, Func<bool> authorized, CancellationToken ct)
        => Task.FromResult<OnlineReceipt?>(authorized() ? new(target.Room, target.Seat, online.CommandId,
            OnlineVerdict.LeaseConfirmed, Guid.NewGuid(), Clock.Utc.AddMinutes(20), 1, target.RoomCategory) : null);
    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand online, Func<bool> authorized, CancellationToken ct)
        => Task.FromResult<OnlineReceipt?>(authorized() && ExpiredLease != Guid.Empty ? new(target.Room, target.Seat, online.CommandId,
            OnlineVerdict.LeaseNoLongerCurrent, ExpiredLease, default, 2, target.RoomCategory) : null);
    public Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection target, DepartureCommand command, Func<bool> authorized, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection target, DepartureCommand command, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<RunnerReply> StartNativeAsync(NativeCommand command, Func<bool> authorized, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<NativeEvidence?> ReadNativeAsync(NativeCommand command, CancellationToken ct) => throw new NotSupportedException();
    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed class FixtureClock : TimeProvider
{
    internal DateTimeOffset Utc = new(2026, 12, 12, 11, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Utc;
}

namespace SoulLink.Services
{
    internal readonly record struct CoopMainOnlineKey(Guid Account, Guid Binding, Guid Room, Guid Seat)
    {
        internal bool IsValid => Account != Guid.Empty && Binding != Guid.Empty && Room != Guid.Empty && Seat != Guid.Empty;
        internal static bool TryFrom(CoopSelection selection, out CoopMainOnlineKey key)
        {
            key = new(selection.Account, selection.EntitlementGeneration, selection.Room, selection.Seat);
            return selection.Role == LocalRole.Main && key.IsValid;
        }
    }
    internal static class CoopMainOnlinePlan
    {
        internal static bool? HostedRideFailedOutcome(string? outcome, string? reason) => outcome == "failed";
    }
    internal sealed record FixtureAccount(string Id);
    internal static class AccountScope
    {
        internal static FixtureAccount[] Accounts() => [new(RetryFixture.LocalAccount)];
        internal static bool UsesLocalDelivery(FixtureAccount _) => true;
    }
    internal static class LanAgentLogs
    {
        internal static string RecordAccountFor(FixtureAccount account) => account.Id;
    }
    internal sealed record LoggedOutcome(string Outcome, string Reason, long Sequence);
    internal sealed record OutcomeEvidence(Guid Ride, LoggedOutcome Result);
    internal static class RunRecordStore
    {
        internal static OutcomeEvidence? NormalOutcome;
        internal static Task<OutcomeEvidence?> ReadCoopOutcomeAsync(string account, Guid ride, Guid execution, string uid,
            DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
            => Task.FromResult(NormalOutcome?.Ride == ride ? NormalOutcome : null);
    }
    internal static class ApplicationLog
    {
        internal static void Write(string category, string message) { }
    }
}

namespace SoulLink.Views
{
    internal sealed record CoopOwnerHistoryScope;
    internal sealed record HistoryMember(bool IsMine, int Position, Guid Seat, string Uid);
    internal sealed record HistoryEntry(Guid RideId, HistoryMember[] Members, string Outcome, string OutcomeReason, DateTimeOffset DepartedAt);
    internal sealed record HistoryPage(HistoryEntry[] Rides, string? NextBefore);

    internal sealed partial class CoopPresenceAccess
    {
        private sealed record Profile(string Uid, string LocalAccountId, bool Main, Guid RoleGeneration);
        private sealed record SeatRow(CoopSelection Selection);
        private sealed record PresenceError(string Error);
        private readonly RetryFixture _fixture;
        private readonly TimeProvider _clock;
        private readonly Profile _profile;
        private readonly NativeCoopHost Host;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _heartbeatLife = new();
        private readonly bool _heartbeatStopped = false, _rideRulesSuspended = false;

        internal CoopPresenceAccess(RetryFixture fixture)
        {
            _fixture = fixture;
            _clock = fixture.Clock;
            _profile = new(RetryFixture.HostUid, RetryFixture.LocalAccount, true, fixture.Selection.EntitlementGeneration);
            _hostFailureQueue = new(fixture.Root, fixture.Clock);
            Host = new(fixture, fixture, fixture, fixture.Clock);
        }

        internal async Task<CoopPresenceRide> StartRide()
        {
            var selection = _fixture.Selection;
            Guid command = Guid.NewGuid();
            if (await Host.SetOnlineAsync(selection, command, () => true) != CoopWriteOutcome.Confirmed)
                throw new InvalidOperationException("Could not seed a lease");
            var lease = Host.ReadVerifiedOnline(selection, command)!.LeaseId;
            var ride = Host.GameSeats.ReservePresenceRide(selection, Guid.NewGuid(), lease, _profile.LocalAccountId,
                "fixture group", () => true, _profile.Uid)!;
            Host.GameSeats.MarkPresenceDispatch(selection, ride, () => true);
            return Host.GameSeats.ReadPresenceRide(selection)!;
        }

        internal bool Capture(CoopPresenceRide ride, string reason) =>
            QueueHostFailure(_fixture.Selection, _profile, ride, reason, () => true);

        internal async Task CaptureAndReport(CoopPresenceRide ride, string reason)
        {
            if (!Capture(ride, reason)) throw new InvalidOperationException("Could not capture the host failure");
            try
            {
                await ReportPendingRideOutcomeAsync(_fixture.Selection, _profile, ride.Ride, ride.Execution, ride.Lease, null, default);
            }
            catch (HttpRequestException) { }
        }

        internal Task Scan() => MaintainRideOutcomesAsync(_fixture.Selection, default);
        internal bool? HostedFailure(CoopPresenceRide ride) => ReadHostedRideFailure(_fixture.Selection, _profile.LocalAccountId, ride.OnlineCommand, false);
        internal Task Settle(CoopPresenceRide ride)
        {
            _fixture.ExpiredLease = ride.Lease;
            return Host.ReconcileOnlineAsync(_fixture.Selection, ride.OnlineCommand, () => true);
        }

        internal Task Cancel(CoopPresenceRide ride)
        {
            Host.CancelRoom(_fixture.Selection);
            return Settle(ride);
        }

        private Profile? Find(CoopSelection selection) => selection == _fixture.Selection ? _profile : null;
        private SeatRow Seat(Profile profile) => new(_fixture.Selection);
        private bool IsAuthorized(CoopSelection selection) => Find(selection) != null;
        private RoomState? ReadSlot(CoopSelection selection) =>
            ((INativeCoopJournal)_fixture).Read(selection.Account).Rooms.GetValueOrDefault(selection.Room);
        private static CoopOwnerHistoryScope? CurrentOwnerHistoryScope() => null;
        private static Task<HistoryPage?> ReadOwnerRideHistoryAsync(CoopOwnerHistoryScope scope, string search, string reason,
            string? before, bool allRecords, CancellationToken ct) => Task.FromResult<HistoryPage?>(null);

        private Task<HttpResponseMessage> SendAsync(Profile profile, string action, Guid command, Guid lease, CancellationToken ct,
            Guid ride, LocalRole effectiveRole, RideOutcomeReport rideOutcome)
        {
            _fixture.Attempts.Add(new(ride, lease, command, rideOutcome.Outcome, rideOutcome.Reason));
            var reply = _fixture.Replies.Dequeue();
            if (reply == Reply.NoResponse) throw new HttpRequestException("inert first write without a receipt");
            if (reply == Reply.UnspecifiedConflict)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = JsonContent.Create(new PresenceError("outcome_already_recorded")) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RideOutcomeReceipt(true, ride, rideOutcome.Outcome,
                    reply == Reply.WrongReason ? "host-offline" : rideOutcome.Reason, rideOutcome.ResponsibleSeat))
            });
        }
    }
}
