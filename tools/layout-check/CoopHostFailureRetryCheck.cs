using System.Net;
using System.Net.Http.Json;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

using var guestFixture = new RetryFixture(LocalRole.Alternate);
var guest = guestFixture.Open();
var prohibited = await guest.StartRide();
Check(!guest.Capture(prohibited, "script-failed") && !guest.CaptureProhibition(prohibited with { Execution = Guid.NewGuid() }, 19),
    "an alternate cannot use the host queue or submit evidence for a different execution");
Check(guest.CaptureProhibition(prohibited, 19) && guest.CaptureProhibition(prohibited, 33),
    "a valid alternate stores one prohibition, retaining its original evidence sequence");
guestFixture.Replies.Enqueue(Reply.NoResponse);
await guest.Scan();
var guestAttempt = guestFixture.Attempts.Single();
Check(guestFixture.Pending(prohibition: true).Single().Sequence == 19 && guestFixture.Pending().Length == 0 &&
    guestAttempt is { Reason: "coop-prohibited", Sequence: 19, Role: LocalRole.Alternate } &&
    guestAttempt.Responsible == guestFixture.Selection.Seat && guestAttempt.Lease == prohibited.Lease,
    "the original alternate signs from its own seat and lease with the original sequence");
await guest.Settle(prohibited);
var guestRestart = guestFixture.Open();
var guestNewer = await guestRestart.StartRide();
guestFixture.Replies.Enqueue(Reply.WrongSeat);
await guestRestart.Scan();
Check(guestFixture.Pending(prohibition: true).Single().Matches(prohibited), "mismatched responsibility cannot acknowledge a retry");
guestFixture.Replies.Enqueue(Reply.Accepted);
await guestRestart.Scan();
Check(guestFixture.Attempts.Count == 3 && guestFixture.Attempts.All(attempt => attempt == guestAttempt) &&
    guestFixture.Pending(prohibition: true).Length == 0 && guestRestart.VerifiedCurrentRide == null,
    "a late acknowledgment clears the original retry without settling the next alternate's ride");
Check(guestRestart.CaptureProhibition(guestNewer, 21), "the next ride independently accepts new evidence");
guestFixture.Replies.Enqueue(Reply.Accepted);
await guestRestart.Scan();
Check(guestRestart.VerifiedCurrentRide == guestNewer.Ride, "a verified acknowledgment for the current ride drives local settlement");

using var pushFixture = new RetryFixture();
var push = pushFixture.Open();
Guid actor = Guid.NewGuid();
var pushed = await push.StartRide(actor);
pushFixture.ExpiredLease = pushed.Lease;
await push.PublishFailure(pushed, actor, oldFrame: true);
Check(push.AssignmentStreamReady, "a verified legacy frame without rideFailures remains usable");
try { await push.PublishFailure(pushed, actor, tampered: true); throw new InvalidOperationException("tampered push accepted"); }
catch (InvalidDataException) { }
await push.PublishFailure(pushed, Guid.NewGuid());
Check(push.StoppedRides.Count == 0, "the responsible seat must belong to the locally verified roster");
await push.PublishFailure(pushed, actor);
await push.PublishFailure(pushed, actor);
Check(push.StoppedRides.SequenceEqual([pushed.Ride]) && push.HostedFailure(pushed) == true,
    "a teammate's prohibition ends the host's exact ride once and remains a recoverable failure");
var next = await push.StartRide(actor);
await push.PublishFailure(pushed, actor);
Check(push.VerifiedCurrentRide == null && push.StoppedRides.Count == 1, "a reconnect replay cannot stop the next lease");

var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var allowStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
push.BeforeStop = () => { stopEntered.TrySetResult(); return allowStop.Task; };
var pendingPush = push.PublishFailure(next, actor);
await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
await push.Cancel(next);
var afterManual = await push.StartRide(actor);
allowStop.SetResult();
await pendingPush;
Check(push.StoppedRides.Count == 1 && push.VerifiedCurrentRide == null && afterManual.Ride != next.Ride,
    "a manual stop and newer lease win while the previous ride's stop is waiting");
Console.WriteLine("PASS: host and alternate retries, exact signed acknowledgments, replay, cancellation race and normal outcomes.");

static void Check(bool condition, string explanation)
{
    if (!condition) throw new InvalidOperationException(explanation);
}

internal enum Reply { NoResponse, UnspecifiedConflict, WrongReason, WrongSeat, Accepted }
internal sealed record Attempt(Guid Ride, Guid Lease, Guid Command, string Outcome, string Reason, long Sequence, Guid? Responsible, LocalRole Role);

internal sealed class RetryFixture : IDisposable, INativeCoopPorts, IModuleEntitlementSource, INativeCoopJournal
{
    internal readonly string Root = Directory.CreateTempSubdirectory("SoulLink-CoopHostFailureRetry-").FullName;
    internal readonly FixtureClock Clock = new();
    internal readonly Queue<Reply> Replies = [];
    internal readonly List<Attempt> Attempts = [];
    internal readonly CoopSelection Selection;
    internal static readonly Guid Room = Guid.NewGuid();
    internal const string HostUid = "123456789";
    internal const string LocalAccount = "ordinary-fixture";
    internal Guid ExpiredLease;
    private AccountState _state = AccountState.Empty;

    internal RetryFixture(LocalRole role = LocalRole.Main) => Selection = new(Guid.NewGuid(), Guid.NewGuid(), Room, Guid.NewGuid(),
        role, role == LocalRole.Alternate, "fixture", role == LocalRole.Main ? LobbyRoomCategory.Main : LobbyRoomCategory.Alternate, Guid.NewGuid());

    internal CoopPresenceAccess Open() => new(this);
    internal CoopHostFailureQueue.Evidence[] Pending(bool prohibition = false)
    {
        CoopMainOnlineKey.TryFrom(Selection, out var key);
        return new CoopHostFailureQueue(Root, Clock).Pending(key, LocalAccount, HostUid, prohibition);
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
    internal enum CoopHostedRideFailure { None, Failed, Frozen }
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
    internal static class RemoteLink
    {
        internal static readonly object CoopOwnerSession = new();
    }
    internal static class CoopModuleActivity
    {
        internal static void Write(string account, Guid seat, string action, string result, string reason) { }
    }
    internal static class DogfoodRecordReader
    {
        internal static DateOnly CurrentBusinessDay(DateTime time) => DateOnly.FromDateTime(time);
    }
}

namespace SoulLink.Views
{
    internal sealed record CoopOwnerHistoryScope(string Origin, object Session);
    internal sealed record HistoryMember(bool IsMine, int Position, Guid Seat, string Uid);
    internal sealed record HistoryEntry(Guid RideId, HistoryMember[] Members, string Outcome, string OutcomeReason, DateTimeOffset DepartedAt,
        Guid? ResponsibleSeat = null);
    internal sealed record HistoryPage(HistoryEntry[] Rides, string? NextBefore);

    internal sealed partial class CoopPresenceAccess
    {
        private sealed record Profile(string Uid, string LocalAccountId, bool Main);
        private sealed record Assignment(Guid RideId, Guid LeaseId);
        private sealed record Window
        {
            internal DateOnly Cycle(DateTime time) => DateOnly.FromDateTime(time);
        }
        private sealed record Settings(bool Enabled)
        {
            internal DateOnly? ScheduledDay(DateTime time) => DateOnly.FromDateTime(time);
        }
        private sealed record SeatRow(CoopSelection Selection);
        private sealed record PresenceError(string Error);
        private readonly RetryFixture _fixture;
        private readonly TimeProvider _clock;
        private readonly Profile _profile;
        private readonly NativeCoopHost Host;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _heartbeatLife = new();
        private readonly bool _heartbeatStopped = false, _rideRulesSuspended = false;
        private sealed record RideRules(bool PreserveHostGroupOnFailure);
        private readonly RideRules? _rideRules = new(false);
        private static readonly Guid RoomId = RetryFixture.Room;
        private const string Origin = "test";
        private const bool ClientAccessAllowed = true;
        private byte[] _responseKey = [];
        private readonly SemaphoreSlim _testWriteGate = new(1, 1);
        internal readonly List<Guid> StoppedRides = [];
        internal Func<Task>? BeforeStop;
        internal bool AssignmentStreamReady => _assignmentStreamReady;
        internal Guid? VerifiedCurrentRide => Host.GameSeats.ReadPresenceRide(_fixture.Selection) is { } ride &&
            ReadVerifiedRideFailure(_fixture.Selection, ride) != null ? ride.Ride : null;

        internal CoopPresenceAccess(RetryFixture fixture)
        {
            _fixture = fixture;
            _clock = fixture.Clock;
            _profile = new(RetryFixture.HostUid, RetryFixture.LocalAccount, fixture.Selection.Role == LocalRole.Main);
            _hostFailureQueue = new(fixture.Root, fixture.Clock);
            Host = new(fixture, fixture, fixture, fixture.Clock);
        }

        internal async Task<CoopPresenceRide> StartRide(Guid actor = default)
        {
            var selection = _fixture.Selection;
            Guid command = Guid.NewGuid();
            if (await Host.SetOnlineAsync(selection, command, () => true) != CoopWriteOutcome.Confirmed)
                throw new InvalidOperationException("Could not seed a lease");
            var lease = Host.ReadVerifiedOnline(selection, command)!.LeaseId;
            var ride = Host.GameSeats.ReservePresenceRide(selection, Guid.NewGuid(), lease, _profile.LocalAccountId,
                "fixture group", () => true, _profile.Uid, actor == Guid.Empty ? [] :
                    [new(selection.Seat, _profile.Uid, true), new(actor, "123456780", false)])!;
            Host.GameSeats.MarkPresenceDispatch(selection, ride, () => true);
            return Host.GameSeats.ReadPresenceRide(selection)!;
        }

        internal bool Capture(CoopPresenceRide ride, string reason) =>
            QueueHostFailure(_fixture.Selection, _profile, ride, reason, () => true);

        internal bool CaptureProhibition(CoopPresenceRide ride, long sequence) =>
            QueueRoleProhibition(_fixture.Selection, _profile, ride, sequence, () => true);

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
            Host.CancelRoom(_fixture.Selection, operatorStopped: true);
            return Settle(ride);
        }

        private Profile? Find(CoopSelection selection) => selection == _fixture.Selection ? _profile : null;
        private SeatRow Seat(Profile profile) => new(_fixture.Selection);
        private bool IsAuthorized(CoopSelection selection) => Find(selection) != null;
        private bool HasUniqueSessionBinding(CoopSelection selection) => IsAuthorized(selection);
        private static CoopSelection CurrentLeaseRole(CoopSelection selection) => selection;
        private SeatRow[] AuthorizedSeats() => [Seat(_profile)];
        private SemaphoreSlim WriteGate(CoopSelection selection) => _testWriteGate;
        private static Window? RoleWindow(Profile profile) => null;
        private static Settings AlternateSettings(CoopSelection selection, Profile profile) => new(false);
        private static ImmutableArray<CoopGameMember> ReadRideMembers(CoopSelection selection, CoopPresenceRide ride) => ride.Members;
        private static bool ValidHistoryText(string? value, int max) => value is { Length: > 0 } && value.Length <= max;
        private static void ForgetHostRuntime(CoopSelection selection, CoopPresenceRide ride) { }

        internal async Task PublishFailure(CoopPresenceRide ride, Guid actor, bool oldFrame = false, bool tampered = false)
        {
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _responseKey = signer.ExportSubjectPublicKeyInfo();
            byte[] body = oldFrame ? JsonSerializer.SerializeToUtf8Bytes(new { room = RoomId, assignments = Array.Empty<object>() }) :
                JsonSerializer.SerializeToUtf8Bytes(new AssignmentSnapshot(RoomId, [], [], [new(ride.Ride, actor, "coop-prohibited")]),
                    JsonSerializerOptions.Web);
            byte[] challenge = RandomNumberGenerator.GetBytes(64);
            string material = string.Join('\n', "SoulLink-Coop-Response/1", RoomId.ToString("N"), "owner-seats", "200",
                Convert.ToHexStringLower(SHA256.HashData(challenge)), Convert.ToHexStringLower(SHA256.HashData(body)));
            byte[] signature = signer.SignData(Encoding.ASCII.GetBytes(material), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            if (tampered) body[^1] ^= 1;
            string packet = JsonSerializer.Serialize(new SignedAssignmentSnapshot(body, Convert.ToBase64String(signature)), JsonSerializerOptions.Web);
            using var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"data: {packet}\n") };
            await ReceiveAssignmentsAsync(reply, challenge, Origin, RemoteLink.CoopOwnerSession, default);
            Task[] work;
            lock (_gate) work = _pushWork.Values.ToArray();
            await Task.WhenAll(work);
        }

        private async Task MaintainAssignmentAsync(CoopSelection selection, CancellationToken ct, bool pushed)
        {
            if (Host.GameSeats.ReadPresenceRide(selection) is { } ride)
                await MaintainVerifiedRideFailureAsync(selection, _profile, ride, ct);
        }

        private async Task<bool> StopRideApplicationAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
            Func<bool> current, CancellationToken ct, bool prohibition)
        {
            if (BeforeStop != null) await BeforeStop();
            if (!current()) return false;
            StoppedRides.Add(ride.Ride);
            return true;
        }
        private RoomState? ReadSlot(CoopSelection selection) =>
            ((INativeCoopJournal)_fixture).Read(selection.Account).Rooms.GetValueOrDefault(selection.Room);
        private static CoopOwnerHistoryScope CurrentOwnerHistoryScope() => new(Origin, RemoteLink.CoopOwnerSession);
        private static Task<HistoryPage?> ReadOwnerRideHistoryAsync(CoopOwnerHistoryScope scope, string search, string reason,
            string? before, bool allRecords, CancellationToken ct) => Task.FromResult<HistoryPage?>(null);

        private static Task<HttpResponseMessage> SendOwnerAsync(string origin, string action, object? member, CancellationToken ct,
            Func<HttpResponseMessage, byte[], object, CancellationToken, Task> readStream) => throw new NotSupportedException();

        private Task<HttpResponseMessage> SendAsync(Profile profile, string action, Guid command, Guid lease, CancellationToken ct,
            Guid ride, LocalRole effectiveRole, RideOutcomeReport rideOutcome)
        {
            _fixture.Attempts.Add(new(ride, lease, command, rideOutcome.Outcome, rideOutcome.Reason, rideOutcome.Sequence,
                rideOutcome.ResponsibleSeat, effectiveRole));
            var reply = _fixture.Replies.Dequeue();
            if (reply == Reply.NoResponse) throw new HttpRequestException("inert first write without a receipt");
            if (reply == Reply.UnspecifiedConflict)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = JsonContent.Create(new PresenceError("outcome_already_recorded")) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RideOutcomeReceipt(true, ride, rideOutcome.Outcome,
                    reply == Reply.WrongReason ? "host-offline" : rideOutcome.Reason,
                    reply == Reply.WrongSeat ? Guid.NewGuid() : rideOutcome.ResponsibleSeat))
            });
        }
    }
}
