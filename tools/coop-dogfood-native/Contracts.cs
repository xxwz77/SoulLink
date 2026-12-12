using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace SoulLink.CoopDogfood.Native;

internal enum CoopWriteOutcome { Pending, Confirmed, Rejected, Unknown, Denied, RoleMismatch }
internal enum LocalRole { Main, Alternate }
internal enum LobbyRoomCategory { Main, Alternate }
internal enum EntitlementStatus { Granted, Denied, Unknown }
internal enum AssociationPolicy { Unknown, DefaultAllowed, BlockedByAltOwner }
internal enum CohortPhase { NotApplicable, AssociationUnverified, AwaitingOwnOptIn, AwaitingHost, AwaitingAlternates, Ready }
internal enum RoomMode { Four, Exclusive }
internal enum OnlineVerdict { Accepted, LeaseConfirmed, Rejected, Ambiguous, Denied, RoleMismatch, LeaseNoLongerCurrent }
internal enum DepartureState { Accepted, AwaitingConfirmation, NormalDeparted, Ambiguous, Canceled, Failed, Completed }
internal enum RunnerReply { Accepted, RejectedNeverExecuted, Ambiguous, DeniedNeverExecuted }
internal enum LocalExecutionState { Pending, Accepted, Unknown, Running, NeverStarted, Stopped, Completed }

// All of this selection is host-only, never raw display-name selection or a
// request for server identity. Authorization is resolved by the trusted host.
internal readonly record struct CoopSelection(
    Guid Account, Guid BindingGeneration, Guid Room, Guid Seat,
    LocalRole Role, bool AlternateEnabled, string TrustedRoomName,
    LobbyRoomCategory RoomCategory, Guid EntitlementGeneration);

internal readonly record struct OnlineCommand(Guid Room, Guid CommandId);
internal sealed record OnlineReceipt(Guid Room, Guid Seat, Guid CommandId, OnlineVerdict Verdict,
    Guid LeaseId, DateTimeOffset LeaseExpiresAt, long RosterRevision, LobbyRoomCategory RoomCategory, string? VerifiedRoomName = null)
{
    public Guid? CompletedHostRide { get; init; }
    public string? TerminalReason { get; init; }
    public Guid? FrozenByRideId { get; init; }
    public DateTimeOffset? FrozenUntil { get; init; }
}

// Authority sends an already-selected assignment for an eligible departure,
// not an invitation for this client to choose among its linked rooms.
internal readonly record struct AssignedSeat(Guid Room, Guid Seat, Guid Participant, LocalRole Role,
    Guid AssignedMainRoom = default, Guid AssignmentScope = default, AssociationPolicy Association = AssociationPolicy.Unknown, bool HelperOptedIn = false);
internal sealed record RoomEligibility(Guid Room, Guid OwnSeat, Guid Lease, long Revision, long AuthoritySequence, RoomMode Mode,
    DateTimeOffset ExpiresAt, bool AuthorityReady, IReadOnlyList<AssignedSeat> Assigned,
    int? MissingParticipants = null, int? MissingExplicitAlternates = null,
    CohortPhase Cohort = CohortPhase.NotApplicable, string? AuthorizedContextRoomName = null,
    AssociationPolicy Association = AssociationPolicy.Unknown);

internal readonly record struct DepartureCommand(Guid Room, Guid AttemptId, long ExpectedRosterRevision, long ExpectedAuthoritySequence);
internal sealed record DepartureReceipt(Guid Room, Guid OwnSeat, Guid AttemptId, long RosterRevision, DepartureState State,
    CoopWriteOutcome? DefinitiveAdmissionRefusal = null);
internal sealed record SeatGrant(Guid Room, Guid Seat, Guid AttemptId, long RosterRevision,
    Guid ClaimId, Guid LeaseId, LocalRole Role, DateTimeOffset ExpiresAt, long AuthoritySequence, Guid AssignmentScope = default);

// Command stays inside the trusted host and is dispatched to that exact account
// and its user-configured native action. It contains no BGI path or script metadata.
internal sealed record NativeCommand(CoopSelection Selection, Guid DispatchId, SeatGrant Grant);
internal sealed record NativeEvidence(Guid Room, Guid Seat, Guid AttemptId, Guid DispatchId, Guid ClaimId, Guid Account,
    Guid BindingGeneration, Guid ExecutionInstance, long Sequence, LocalExecutionState State);

internal readonly record struct CoopStatus(CoopWriteOutcome Online, string? ConfirmedRoomName,
    DateTimeOffset? FreshUntil, RoomMode? Mode, int? MissingParticipants, int? MissingExplicitAlternates,
    DepartureState? Departure, LocalExecutionState? Execution, bool WaitingForAccountExecution,
    CoopWriteOutcome? AccessRefusal = null, CohortPhase Cohort = CohortPhase.NotApplicable, string? ContextRoomName = null,
    AssociationPolicy Association = AssociationPolicy.Unknown);

// The first three commands are not HTTP DTOs. The authorized existing server
// supplies echo evidence; no account, username, UID, or token should be sent as
// a declared actor. Mutation adapters MUST recheck authorize before dispatch.
internal interface INativeCoopPorts
{
    Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct);
    Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct);
    Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection target, DepartureCommand command, Func<bool> authorize, CancellationToken ct);
    Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection target, DepartureCommand command, CancellationToken ct);
    Task<RunnerReply> StartNativeAsync(NativeCommand command, Func<bool> authorize, CancellationToken ct);
    Task<NativeEvidence?> ReadNativeAsync(NativeCommand command, CancellationToken ct);
}

internal sealed record OnlineSlot(Guid CommandId, CoopWriteOutcome Status, Guid Lease, DateTimeOffset Until, long Revision,
    bool RecheckRequired = false, long ObservationEpoch = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid OriginalOnlineCommand { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OperatorStopped { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TerminalReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TerminalAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FrozenByRideId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FrozenUntil { get; init; }
}
internal sealed record EligibilityState(RoomMode Mode, long Revision, long AuthoritySequence, DateTimeOffset ExpiresAt, Guid Lease, int? Missing,
    int? MissingAlternates, CohortPhase Cohort, string? AuthorizedContextRoomName, bool OwnEligible, Guid AssignmentScope, AssociationPolicy Association);
internal sealed record DepartureSlot(DepartureCommand Command, DepartureState State, bool Acknowledged = false, long ObservationEpoch = 0, CoopWriteOutcome? Refusal = null);
internal sealed record RoomState(CoopSelection Selection, OnlineSlot? Online = null,
    EligibilityState? Eligibility = null, DepartureSlot? Departure = null, bool Canceled = false,
    Guid LastEligibilityLease = default, long LastAuthoritySequence = 0, long LastRosterRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoopHostSeatState? HostSeats = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoopGuestReleaseState? GuestRelease = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoopPresenceRide? PresenceRide = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<CoopPresenceRide> PendingOutcomeRides = default)
{
    internal bool HasPendingPresenceGuestRelease => !Canceled && Selection.Role == LocalRole.Alternate &&
        GuestRelease is { Closed: false } release && release.Binding == Selection.BindingGeneration &&
        release.AttemptId == PresenceRide?.Ride;
}
internal sealed record NativeReservation(NativeCommand Command, LocalExecutionState State, Guid ExecutionInstance, long EvidenceSequence);
internal sealed record AccountState(long Revision, ImmutableDictionary<Guid, RoomState> Rooms, NativeReservation? Native,
    ImmutableDictionary<Guid, LocalExecutionState> DispatchedAttempts)
{
    internal static readonly AccountState Empty = new(0, ImmutableDictionary<Guid, RoomState>.Empty, null,
        ImmutableDictionary<Guid, LocalExecutionState>.Empty);
    internal static readonly AccountState Unavailable = Empty with { Revision = -1 };
}

// Contract: true only after durable compare-and-swap of the entire account row.
// A host that cannot wire genuine durable storage must leave dispatch disabled.
// Read returns Unavailable, never Empty, when continuity/storage is not known.
internal interface INativeCoopJournal
{
    AccountState Read(Guid canonicalAccount);
    bool TrySave(Guid canonicalAccount, long expectedRevision, AccountState replacement);
}

// Trusted relay entitlement cache; the lobby server independently verifies authorization.
// No client assumption, installed-module flag, or particular UI widget is sufficient.
internal readonly record struct ModuleEntitlement(EntitlementStatus Status, Guid Generation, DateTimeOffset ExpiresAt);
internal interface IModuleEntitlementSource { ModuleEntitlement Read(Guid canonicalAccount); }
