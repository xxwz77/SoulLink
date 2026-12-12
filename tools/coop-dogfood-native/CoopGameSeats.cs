using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SoulLink.CoopDogfood.Native;

internal enum CoopGameRosterPhase { Observed, KickRequested, KickConfirmed }
internal sealed record CoopGameRoster(Guid Ride, long Sequence, CoopGameRosterPhase Phase, int Target,
    ImmutableArray<string?> Uids, string RawId);
internal sealed record CoopGameMember(Guid Seat, string Uid, bool Host);
internal sealed record CoopGameRosterBinding(Guid AttemptId, Guid RideNonce, ImmutableArray<CoopGameMember> Members);

internal sealed record CoopGameAdmission(int Position, string Uid, Guid Seat, long Sequence);
internal sealed record CoopGameRelease(Guid AttemptId, Guid EventId, Guid GuestSeat, string GuestUid,
    int Position, long AdmissionSequence, string? SourceRawId = null, long? KickObservation = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Forced { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HostInterrupted { get; init; }
}
internal sealed record CoopHostSeatState(Guid AttemptId, Guid Ride, Guid Execution, long Sequence,
    ImmutableArray<CoopGameAdmission> Guests, CoopGameAdmission? PendingKick, ImmutableArray<CoopGameRelease> Unsent);
internal sealed record CoopGuestReleaseState(Guid AttemptId, Guid Binding, CoopGameRelease Release,
    DateTimeOffset DueAt, bool Closed = false);
internal sealed record CoopPresenceRide(Guid Ride, Guid Lease, Guid Execution, DateTimeOffset StartedAt,
    string LocalAccountId, string GroupName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OutcomeReported = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? DispatchedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? HostUid = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid CompletedOnlineCommand { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid OnlineCommand { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid OriginalOnlineCommand { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CoopGameMember> Members { get; init; }
}

internal sealed class CoopGameSeatLedger(INativeCoopJournal journal, TimeProvider clock)
{
    internal static readonly TimeSpan ReleaseDelay = TimeSpan.FromSeconds(10);
    private const int MaxPendingReleases = 12;
    internal const int MaxPendingOutcomeRides = 32;
    internal static readonly TimeSpan OutcomeEvidenceWindow = TimeSpan.FromHours(3);

    internal bool ObserveHost(CoopSelection selection, CoopGameRosterBinding attempt, Guid execution, CoopGameRoster evidence,
        Func<bool> isCurrent)
    {
        if (selection.Role != LocalRole.Main || attempt.AttemptId == Guid.Empty || attempt.Members.IsDefault ||
            attempt.Members.Length != 4 || attempt.Members.Any(member => member is null || member.Seat == Guid.Empty || !ValidUid(member.Uid)) ||
            attempt.Members.Select(member => member.Uid).Distinct(StringComparer.Ordinal).Count() != 4 ||
            attempt.Members.Select(member => member.Seat).Distinct().Count() != 4 || attempt.Members.Count(member => member.Host) != 1 ||
            execution == Guid.Empty || attempt.RideNonce == Guid.Empty || attempt.RideNonce != evidence.Ride ||
            evidence.Sequence is < 1 or > 10000 || evidence.Uids.IsDefaultOrEmpty || evidence.Uids.Length != 4 ||
            evidence.RawId is not { Length: > 0 and <= 256 } || !Enum.IsDefined(evidence.Phase) ||
            (evidence.Phase == CoopGameRosterPhase.Observed ? evidence.Target != 0 : evidence.Target is < 2 or > 4))
            return false;
        var host = attempt.Members.Single(member => member.Host);
        if (host.Seat != selection.Seat || host.Uid != evidence.Uids[0]) return false;

        return Update(selection, isCurrent, room =>
        {
            if (CurrentRide(room) != attempt.AttemptId || room.Canceled) return null;
            var previous = room.HostSeats;
            if (previous?.AttemptId != attempt.AttemptId)
            {
                if (previous is { Unsent.Length: > 0 } || evidence.Phase != CoopGameRosterPhase.Observed) return null;
                previous = new(attempt.AttemptId, attempt.RideNonce, execution, 0, [], null, []);
            }
            if (previous.Ride != evidence.Ride || previous.Execution != execution || evidence.Sequence <= previous.Sequence)
                return null;
            bool consecutive = evidence.Sequence == previous.Sequence + 1;
            var guests = ImmutableArray.CreateBuilder<CoopGameAdmission>(3);
            var seen = new HashSet<Guid>();
            for (int position = 2; position <= 4; position++)
            {
                if (evidence.Uids[position - 1] is not { } uid) continue;
                var member = attempt.Members.SingleOrDefault(candidate => candidate.Uid == uid);
                if (member is null || member.Host || !seen.Add(member.Seat)) return null;
                var prior = consecutive ? previous.Guests.FirstOrDefault(guest => guest.Uid == uid) : null;
                guests.Add(new(position, uid, member.Seat, prior?.Sequence ?? evidence.Sequence));
            }
            var current = guests.ToImmutable();
            var next = previous with { Sequence = evidence.Sequence, Guests = current, PendingKick = null };
            if (evidence.Phase == CoopGameRosterPhase.KickRequested && consecutive && current.SequenceEqual(previous.Guests))
            {
                next = next with { PendingKick = current.FirstOrDefault(guest => guest.Position == evidence.Target) };
            }
            else if (evidence.Phase == CoopGameRosterPhase.KickConfirmed && consecutive &&
                previous.PendingKick is { } kicked && kicked.Position == evidence.Target &&
                current.Select(guest => (guest.Seat, guest.Sequence)).ToHashSet().SetEquals(previous.Guests
                    .Where(guest => guest.Seat != kicked.Seat).Select(guest => (guest.Seat, guest.Sequence))) &&
                previous.Unsent.Length < MaxPendingReleases)
            {
                var release = new CoopGameRelease(attempt.AttemptId, EventId(attempt.RideNonce, kicked), kicked.Seat,
                    kicked.Uid, kicked.Position, kicked.Sequence, evidence.RawId, previous.Sequence);
                next = next with { Unsent = next.Unsent.Add(release) };
            }
            return room with { HostSeats = next };
        });
    }

    internal CoopHostSeatState? ReadHost(CoopSelection selection) => Find(journal.Read(selection.Account), selection)?.HostSeats;

    internal CoopPresenceRide? ReadPresenceRide(CoopSelection selection) =>
        Find(journal.Read(selection.Account), selection)?.PresenceRide;

    internal CoopPresenceRide? ReadSettledHostedRide(CoopSelection selection, Guid command) =>
        selection.Role == LocalRole.Main && command != Guid.Empty && Find(journal.Read(selection.Account), selection) is
        {
            Online: { Status: CoopWriteOutcome.Rejected, RecheckRequired: false, OperatorStopped: false, Revision: > 0 } online,
            PresenceRide: { } ride
        } room && (!room.Canceled || online.TerminalReason == "frozen") && online.CommandId == command &&
            ride.OnlineCommand == command ? ride : null;

    internal IEnumerable<CoopPresenceRide> ReadPresenceOutcomeRides(CoopSelection selection)
    {
        if (Find(journal.Read(selection.Account), selection) is not { } room) yield break;
        if (selection.Role == LocalRole.Main && room.PresenceRide is { OutcomeReported: false } ride) yield return ride;
        if (room.PendingOutcomeRides.IsDefaultOrEmpty) yield break;
        foreach (var previous in room.PendingOutcomeRides) yield return previous;
    }

    internal bool AcknowledgePresenceOutcome(CoopSelection selection, CoopPresenceRide ride, Func<bool> isCurrent) =>
        Update(selection, isCurrent, room =>
        {
            if (selection.Role == LocalRole.Main && room.PresenceRide == ride && !ride.OutcomeReported)
                return room with { PresenceRide = ride with { OutcomeReported = true } };
            if (!room.PendingOutcomeRides.IsDefaultOrEmpty && room.PendingOutcomeRides.Contains(ride))
                return room with { PendingOutcomeRides = room.PendingOutcomeRides.Remove(ride) };
            return null;
        });

    internal CoopPresenceRide? ReservePresenceRide(CoopSelection selection, Guid ride, Guid lease,
        string account, string group, Func<bool> isCurrent, string? hostUid = null, ImmutableArray<CoopGameMember> members = default)
    {
        if (ride == Guid.Empty || lease == Guid.Empty || string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(group))
            return null;
        var reservation = new CoopPresenceRide(ride, lease, Guid.NewGuid(), clock.GetUtcNow(), account, group, HostUid: hostUid)
            { Members = members };
        return UpdateAccount(selection, isCurrent, (state, room) =>
        {
            if (room.Canceled || room.Online is not { } online || online.Lease != lease || state.DispatchedAttempts.Count >= 4096 ||
                state.DispatchedAttempts.ContainsKey(ride) ||
                room.PresenceRide?.Lease == lease && room.HostSeats is { Unsent.Length: > 0 }) return null;
            reservation = reservation with { OnlineCommand = online.CommandId, OriginalOnlineCommand = online.OriginalOnlineCommand };
            return state with
            {
                Rooms = state.Rooms.SetItem(selection.Room, room with { PresenceRide = reservation, HostSeats = null,
                    PendingOutcomeRides = PreservePresenceOutcomes(room, reservation.StartedAt) }),
                DispatchedAttempts = state.DispatchedAttempts.Add(ride, LocalExecutionState.Pending)
            };
        }) ? reservation : null;
    }

    internal static ImmutableArray<CoopPresenceRide> PreservePresenceOutcomes(RoomState room, DateTimeOffset now)
    {
        var previous = room.PendingOutcomeRides.IsDefault ? [] : room.PendingOutcomeRides;
        if (room.Selection.Role == LocalRole.Main && room.PresenceRide is { OutcomeReported: false } pending)
            previous = previous.Add(pending);
        if (previous.IsEmpty) return default;
        return previous.Where(prior => prior.StartedAt >= now - OutcomeEvidenceWindow)
            .TakeLast(MaxPendingOutcomeRides).ToImmutableArray();
    }

    internal bool RecordPresenceLaunch(CoopSelection selection, CoopPresenceRide reservation, bool accepted, Func<bool> isCurrent) =>
        UpdateAccount(selection, isCurrent, (state, room) => room.PresenceRide?.Execution == reservation.Execution &&
            state.DispatchedAttempts.TryGetValue(reservation.Ride, out var prior) && prior == LocalExecutionState.Pending
            ? state with { DispatchedAttempts = state.DispatchedAttempts.SetItem(reservation.Ride,
                accepted ? LocalExecutionState.Running : LocalExecutionState.Unknown) } : null);

    internal bool MarkPresenceDispatch(CoopSelection selection, CoopPresenceRide reservation, Func<bool> isCurrent) =>
        Update(selection, isCurrent, room => room.PresenceRide is { DispatchedAt: null } active &&
            active.Execution == reservation.Execution
            ? room with { PresenceRide = active with { DispatchedAt = clock.GetUtcNow() } } : null);

    internal bool AcknowledgeHostRelease(CoopSelection selection, Guid attempt, Guid eventId, Func<bool> isCurrent) =>
        Update(selection, isCurrent, room => room.HostSeats is { } state && state.AttemptId == attempt &&
            state.Unsent.Any(release => release.EventId == eventId) ? room with
            { HostSeats = state with { Unsent = state.Unsent.RemoveAll(release => release.EventId == eventId) } } : null);

    // The caller verifies the receipt against the current alternate assignment.
    internal bool ReceiveGuestRelease(CoopSelection selection, Guid currentAttempt, string ownUid,
        CoopGameRelease receipt, Func<bool> isCurrent, DateTimeOffset? requeueAt = null)
    {
        if (selection.Role != LocalRole.Alternate || receipt.AttemptId != currentAttempt ||
            !ValidRelease(receipt) || receipt.GuestSeat != selection.Seat || receipt.GuestUid != ownUid) return false;
        var now = clock.GetUtcNow();
        if (requeueAt > now.AddMinutes(10)) return false;
        var readyAt = requeueAt.HasValue && requeueAt.Value >= now ? requeueAt.Value
            : requeueAt.HasValue ? now : now + ReleaseDelay;
        return Update(selection, isCurrent, room => room.Canceled || CurrentRide(room) != currentAttempt ||
            room.GuestRelease?.AttemptId == currentAttempt ? null : room with
            { GuestRelease = new(currentAttempt, selection.BindingGeneration, receipt with { SourceRawId = null, KickObservation = null }, readyAt) });
    }

    // An unsettled result keeps its idempotency key across restarts.
    internal CoopGameRelease? ReadDueGuestRelease(CoopSelection selection, Guid currentAttempt) =>
        Find(journal.Read(selection.Account), selection) is { Canceled: false, GuestRelease: { Closed: false } state } room &&
        state.AttemptId == currentAttempt && CurrentRide(room) == currentAttempt &&
        state.Binding == selection.BindingGeneration && state.DueAt <= clock.GetUtcNow() ? state.Release : null;

    // Reconciliation clears the lease ID when the server confirms it is gone.
    // The saved online command still identifies that ride until a new lease starts.
    internal static bool OwnsReleasedPresenceRide(RoomState? room, CoopPresenceRide ride) =>
        room is { HasPendingPresenceGuestRelease: true, Online: { } online, PresenceRide: { } current } &&
        current.Ride == ride.Ride && current.Lease == ride.Lease && current.Execution == ride.Execution &&
        current.OnlineCommand == ride.OnlineCommand &&
        (online.Lease == ride.Lease || online.Status == CoopWriteOutcome.Rejected &&
            ride.OnlineCommand != Guid.Empty && online.CommandId == ride.OnlineCommand);

    internal bool CloseGuestRelease(CoopSelection selection, Guid attempt, Guid eventId, Func<bool> isCurrent) =>
        Update(selection, isCurrent, room => room.GuestRelease is { Closed: false } state && state.AttemptId == attempt &&
            state.Binding == selection.BindingGeneration && state.Release.EventId == eventId && state.DueAt <= clock.GetUtcNow()
            ? room with { GuestRelease = state with { Closed = true } } : null);

    private bool Update(CoopSelection selection, Func<bool> isCurrent, Func<RoomState, RoomState?> update)
        => UpdateAccount(selection, isCurrent, (account, room) => update(room) is { } changed
            ? account with { Rooms = account.Rooms.SetItem(selection.Room, changed) } : null);

    private bool UpdateAccount(CoopSelection selection, Func<bool> isCurrent, Func<AccountState, RoomState, AccountState?> update)
    {
        for (int retry = 0; retry < 3 && isCurrent(); retry++)
        {
            var account = journal.Read(selection.Account);
            var room = Find(account, selection);
            if (room is null || update(account, room) is not { } changed || !isCurrent()) return false;
            var next = changed with { Revision = account.Revision + 1 };
            if (journal.TrySave(selection.Account, account.Revision, next)) return true;
        }
        return false;
    }

    private static Guid? CurrentRide(RoomState room) => room.PresenceRide?.Ride ?? room.Departure?.Command.AttemptId;

    private static RoomState? Find(AccountState value, CoopSelection selection) =>
        value.Revision >= 0 && value.Rooms.TryGetValue(selection.Room, out var room) &&
        room.Selection.Seat == selection.Seat && room.Selection.Account == selection.Account &&
        room.Selection.BindingGeneration == selection.BindingGeneration && room.Selection.Role == selection.Role ? room : null;

    private static Guid EventId(Guid ride, CoopGameAdmission guest)
    {
        var material = string.Create(CultureInfo.InvariantCulture, $"{ride:N}:{guest.Seat:N}:{guest.Sequence}");
        return new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(material)).AsSpan(0, 16));
    }

    internal static bool ValidRelease(CoopGameRelease release) => release.AttemptId != Guid.Empty &&
        release.EventId != Guid.Empty && release.GuestSeat != Guid.Empty && ValidUid(release.GuestUid) &&
        release.Position is >= 2 and <= 4 && release.AdmissionSequence is >= 1 and <= 10000;

    internal static bool ValidHostState(CoopHostSeatState state) => state.AttemptId != Guid.Empty &&
        state.Ride != Guid.Empty && state.Execution != Guid.Empty && state.Sequence is >= 1 and <= 10000 &&
        !state.Guests.IsDefault && state.Guests.Length <= 3 && state.Guests.All(guest => guest is not null &&
            guest.Position is >= 2 and <= 4 && guest.Seat != Guid.Empty && ValidUid(guest.Uid) &&
            guest.Sequence > 0 && guest.Sequence <= state.Sequence) &&
        state.Guests.Select(guest => guest.Position).Distinct().Count() == state.Guests.Length &&
        state.Guests.Select(guest => guest.Seat).Distinct().Count() == state.Guests.Length &&
        (state.PendingKick is null || state.Guests.Contains(state.PendingKick)) &&
        !state.Unsent.IsDefault && state.Unsent.Length <= MaxPendingReleases &&
        state.Unsent.All(release => release is not null && ValidRelease(release) && release.AttemptId == state.AttemptId &&
            release.SourceRawId is { Length: > 0 and <= 256 } && release.KickObservation.HasValue &&
            release.KickObservation >= release.AdmissionSequence && release.KickObservation < state.Sequence);

    private static bool ValidUid(string? uid) => uid is { Length: >= 8 and <= 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);
}
