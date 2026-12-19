namespace SoulLink.CoopDogfood.Native;

// Host-only orchestration, with no timers, UI defaults, auto online, auto depart,
// auto launch, or automatic retries. The caller supplies typed authorized slots.
internal sealed class NativeCoopHost(INativeCoopJournal journal, INativeCoopPorts ports, IModuleEntitlementSource entitlement, TimeProvider clock)
{
    internal CoopGameSeatLedger GameSeats { get; } = new(journal, clock);
    private const int MaxTrackedRooms = 24;
    private const int MaxRecordedNativeAttempts = 4096;
    private static readonly TimeSpan MaximumLease = TimeSpan.FromHours(1);
    private readonly Lock _sync = new();
    private readonly Dictionary<(Guid Account, Guid Room), OnlineRenewal> _onlineRenewals = new();
    private DateTimeOffset Now => clock.GetUtcNow();

    internal sealed class OnlineRenewal(CoopSelection selection, OnlineSlot pending)
    {
        internal CoopSelection Selection { get; } = selection;
        internal OnlineSlot Pending { get; } = pending;
        internal bool Reading { get; set; }
    }

    internal CoopStatus Read(CoopSelection selected)
    {
        if (SelectionRefusal(selected) is { } denied)
            return new(denied, null, null, null, null, null, null, null, false, denied);
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            if (state.Revision < 0) return new(CoopWriteOutcome.Unknown, null, null, null, null, null, null, null, false);
            var slot = Find(state, selected);
            bool online = HasLease(slot, Now);
            bool elsewhere = IsActive(state.Native) && !Same(state.Native!.Command.Selection, selected);
            LocalExecutionState? runner = state.Native is { } reservation && Same(reservation.Command.Selection, selected)
                ? reservation.State : null;
            var eligibility = online && slot?.Eligibility is { } e && e.ExpiresAt > Now ? e : null;
            return new(online ? CoopWriteOutcome.Confirmed :
                    slot?.Online is { Status: CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown } pending
                        ? pending.Status : slot?.Online is { Status: CoopWriteOutcome.Confirmed }
                            ? CoopWriteOutcome.Unknown : slot?.Online?.Status ?? CoopWriteOutcome.Rejected,
                online ? slot!.Selection.TrustedRoomName : null, online ? slot!.Online!.Until : null,
                eligibility?.Mode, eligibility?.Missing, eligibility?.MissingAlternates, slot?.Departure?.State,
                runner, elsewhere, AccessRefusal: slot?.Departure?.Refusal ?? (slot?.Online?.Status is CoopWriteOutcome.Denied or CoopWriteOutcome.RoleMismatch ? slot.Online.Status : null),
                Cohort: eligibility?.Cohort ?? CohortPhase.NotApplicable, ContextRoomName: eligibility?.AuthorizedContextRoomName,
                Association: eligibility?.Association ?? AssociationPolicy.Unknown);
        }
    }

    internal CoopWriteOutcome ReadOnline(CoopSelection selected, Guid commandId)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        lock (_sync)
        {
            var slot = Find(journal.Read(selected.Account), selected);
            if (slot?.Online is not { } online || online.CommandId != commandId) return CoopWriteOutcome.Unknown;
            if (HasLease(slot, Now)) return CoopWriteOutcome.Confirmed;
            if (slot.Canceled && online.Status is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown)
                return CoopWriteOutcome.Unknown;
            if (online.RecheckRequired || online.Status == CoopWriteOutcome.Confirmed) return CoopWriteOutcome.Unknown;
            return online.Status;
        }
    }

    internal OnlineReceipt? ReadVerifiedOnline(CoopSelection selected, Guid commandId)
    {
        if (SelectionRefusal(selected) != null || commandId == Guid.Empty) return null;
        lock (_sync)
        {
            var slot = Find(journal.Read(selected.Account), selected);
            if (!HasLease(slot, Now) || slot!.Online is not { } live || live.CommandId != commandId) return null;
            return new(selected.Room, selected.Seat, commandId, OnlineVerdict.LeaseConfirmed,
                live.Lease, live.Until, live.Revision, selected.RoomCategory, slot.Selection.TrustedRoomName);
        }
    }

    internal OnlineRenewal? BeginOnlineRenewal(CoopSelection selected, OnlineSlot expected)
    {
        if (SelectionRefusal(selected) != null) return null;
        lock (_sync)
        {
            var key = (selected.Account, selected.Room);
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (!HasLease(slot, Now) || slot!.Online != expected || expected.CommandId == Guid.Empty ||
                expected.Revision <= 0 || expected.OperatorStopped || expected.TerminalReason != null ||
                expected.ObservationEpoch == long.MaxValue || _onlineRenewals.ContainsKey(key)) return null;
            var pending = expected with { RecheckRequired = true, ObservationEpoch = expected.ObservationEpoch + 1 };
            if (!SaveRoom(state, slot with { Online = pending })) return null;
            var renewal = new OnlineRenewal(selected, pending);
            _onlineRenewals.Add(key, renewal);
            return renewal;
        }
    }

    internal void EndOnlineRenewal(OnlineRenewal renewal)
    {
        lock (_sync)
        {
            var key = (renewal.Selection.Account, renewal.Selection.Room);
            if (_onlineRenewals.TryGetValue(key, out var active) && ReferenceEquals(active, renewal))
                _onlineRenewals.Remove(key);
        }
    }

    internal bool MaySendOnlineRenewal(OnlineRenewal renewal)
    {
        if (SelectionRefusal(renewal.Selection) != null) return false;
        lock (_sync)
        {
            return !renewal.Reading && renewal.Pending.Until > Now &&
                MatchesOnlineRenewal(renewal, Find(journal.Read(renewal.Selection.Account), renewal.Selection));
        }
    }

    private bool MatchesOnlineRenewal(OnlineRenewal renewal, RoomState? slot) =>
        slot is { Canceled: false, Online: { } online } && online == renewal.Pending &&
        _onlineRenewals.TryGetValue((renewal.Selection.Account, renewal.Selection.Room), out var active) &&
        ReferenceEquals(active, renewal);

    internal async Task<CoopWriteOutcome> ReconcileOnlineRenewalAsync(OnlineRenewal renewal, Func<bool> authorize, CancellationToken ct)
    {
        var selected = renewal.Selection;
        if (!Allowed(selected, authorize, ct)) return CoopWriteOutcome.Unknown;
        lock (_sync)
        {
            if (renewal.Reading || !MatchesOnlineRenewal(renewal, Find(journal.Read(selected.Account), selected)))
                return CoopWriteOutcome.Unknown;
            renewal.Reading = true;
        }
        // The renewal write and its read-back own the same observation epoch.
        // An unrelated read-back or revocation invalidates that epoch immediately.
        var pending = renewal.Pending;
        OnlineReceipt? reply = null;
        try
        {
            reply = await ports.ReadOnlineAsync(selected, new(selected.Room, pending.CommandId),
                () => StillReadOnline(selected, pending.CommandId, pending.ObservationEpoch, authorize, ct), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUncertain(ex)) { }
        if (!Allowed(selected, authorize, ct)) return CoopWriteOutcome.Unknown;
        lock (_sync)
        {
            if (!MatchesOnlineRenewal(renewal, Find(journal.Read(selected.Account), selected))) return CoopWriteOutcome.Unknown;
            return ApplyOnline(selected, pending.CommandId, reply, true, pending.ObservationEpoch);
        }
    }

    internal bool MayContinuePresenceRide(CoopSelection selected, CoopPresenceRide reservation)
    {
        if (SelectionRefusal(selected) != null || reservation.OnlineCommand == Guid.Empty) return false;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot is not { Canceled: false, Online: { OperatorStopped: false, TerminalReason: null } online,
                    PresenceRide: { } active } || slot.HasPendingPresenceGuestRelease ||
                active.Ride != reservation.Ride || active.Execution != reservation.Execution ||
                active.LocalAccountId != reservation.LocalAccountId || active.GroupName != reservation.GroupName ||
                active.OnlineCommand != reservation.OnlineCommand || active.Lease != reservation.Lease ||
                online.CommandId != reservation.OnlineCommand || online.Lease != reservation.Lease ||
                online.OriginalOnlineCommand != reservation.OriginalOnlineCommand ||
                !state.DispatchedAttempts.TryGetValue(reservation.Ride, out var status) ||
                status is not (LocalExecutionState.Pending or LocalExecutionState.Running)) return false;
            var now = Now;
            if (HasLease(slot, now)) return true;
            return online.Until > now && _onlineRenewals.TryGetValue((selected.Account, selected.Room), out var renewal) &&
                Same(renewal.Selection, selected) && MatchesOnlineRenewal(renewal, slot);
        }
    }

    internal Task<CoopWriteOutcome> SetOnlineAsync(CoopSelection selected, Guid commandId,
        Func<bool> authorize, CancellationToken ct = default, Guid replaceSettledCommand = default) =>
        SetOnlineCoreAsync(selected, commandId, authorize, ct, replaceSettledCommand, resumeRoster: false);

    internal Task<CoopWriteOutcome> ResumeRosterAsync(CoopSelection selected, Guid commandId,
        Func<bool> authorize, CancellationToken ct, Guid original) =>
        selected.Role == LocalRole.Main && original != Guid.Empty
            ? SetOnlineCoreAsync(selected, commandId, authorize, ct, original, resumeRoster: true)
            : Task.FromResult(CoopWriteOutcome.Rejected);

    private async Task<CoopWriteOutcome> SetOnlineCoreAsync(CoopSelection selected, Guid commandId,
        Func<bool> authorize, CancellationToken ct, Guid replaceSettledCommand, bool resumeRoster)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        if (ct.IsCancellationRequested || !authorize() || commandId == Guid.Empty) return CoopWriteOutcome.Rejected;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            if (state.Revision < 0) return CoopWriteOutcome.Unknown;
            var slot = Find(state, selected);
            Guid originalCommand = Guid.Empty;
            if (replaceSettledCommand != Guid.Empty)
            {
                if (slot is not { Online: { Status: CoopWriteOutcome.Rejected,
                    RecheckRequired: false, OperatorStopped: false, Revision: > 0 } prior } ||
                    slot.Canceled != resumeRoster || resumeRoster && prior.TerminalReason != null ||
                    prior.CommandId != replaceSettledCommand || prior.TerminalReason is "admin-offline" or "frozen")
                    return CoopWriteOutcome.Rejected;
                originalCommand = prior.OriginalOnlineCommand == Guid.Empty ? prior.CommandId : prior.OriginalOnlineCommand;
                if (commandId == originalCommand) return CoopWriteOutcome.Rejected;
            }
            var displaced = slot == null ? state.Rooms.GetValueOrDefault(selected.Room) : null;
            if (displaced != null &&
                (HasLease(displaced, Now) || InFlight(displaced.Online) || IsDepartureUnsettled(displaced) ||
                 IsActive(state.Native) && state.Native!.Command.Selection.Room == selected.Room))
                return CoopWriteOutcome.Unknown;
            if (slot is { Canceled: true, Online: { } canceledOnline })
            {
                if (InFlight(canceledOnline)) return CoopWriteOutcome.Unknown;
                if (canceledOnline.CommandId == commandId) return CoopWriteOutcome.Rejected;
            }
            if (HasLease(slot, Now)) return CoopWriteOutcome.Confirmed;
            if (slot?.Online is { RecheckRequired: true }) return CoopWriteOutcome.Unknown;
            if (InFlight(slot?.Online)) return slot!.Online!.Status;
            if (slot?.Online?.CommandId == commandId) return CoopWriteOutcome.Rejected;
            if (slot == null && state.Rooms.Count >= MaxTrackedRooms && !state.Rooms.ContainsKey(selected.Room))
                return CoopWriteOutcome.Rejected;
            bool sameSeat = displaced is { } previousRoom && previousRoom.Selection.Account == selected.Account &&
                previousRoom.Selection.Seat == selected.Seat && previousRoom.Selection.BindingGeneration == selected.BindingGeneration;
            slot = (slot ?? new RoomState(selected, PendingOutcomeRides: sameSeat
                ? CoopGameSeatLedger.PreservePresenceOutcomes(displaced!, Now) : default)) with
            {
                Online = new(commandId, CoopWriteOutcome.Pending, Guid.Empty, default, 0) { OriginalOnlineCommand = originalCommand },
                Canceled = false, Eligibility = null,
                GuestRelease = slot is { Canceled: true, GuestRelease: { Closed: false } canceledRelease }
                    ? canceledRelease with { Closed = true } : slot?.GuestRelease,
            };
            if (!SaveRoom(state, slot)) return CoopWriteOutcome.Rejected; // cannot reserve; no write
        }

        if (!Allowed(selected, authorize, ct))
            return ApplyOnline(selected, commandId, new(selected.Room, selected.Seat, commandId, OnlineVerdict.Rejected, Guid.Empty, default, 0, selected.RoomCategory), false, observation: 0);
        OnlineReceipt? reply = null;
        try { reply = await ports.SetOnlineAsync(selected, new(selected.Room, commandId), () => StillOnlineCommand(selected, commandId, authorize, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { }
        // Once the port was called lack of attributable evidence remains unknown.
        if (!Allowed(selected, authorize, ct)) reply = null;
        return ApplyOnline(selected, commandId, reply, false, observation: 0);
    }

    internal Task<CoopWriteOutcome> ReconcileOnlineAsync(CoopSelection selected, Func<bool> authorize, CancellationToken ct = default) =>
        ReconcileExactOnlineAsync(selected, null, authorize, ct);

    internal Task<CoopWriteOutcome> ReconcileOnlineAsync(CoopSelection selected, Guid commandId, Func<bool> authorize, CancellationToken ct = default) =>
        commandId == Guid.Empty ? Task.FromResult(CoopWriteOutcome.Unknown) : ReconcileExactOnlineAsync(selected, commandId, authorize, ct);

    private async Task<CoopWriteOutcome> ReconcileExactOnlineAsync(CoopSelection selected, Guid? expectedCommand, Func<bool> authorize, CancellationToken ct)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        if (ct.IsCancellationRequested || !authorize()) return CoopWriteOutcome.Rejected;
        Guid commandId;
        long observation;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot is null && state.Rooms.TryGetValue(selected.Room, out var prior) && SameBinding(prior.Selection, selected))
            {
                // Only explicit read-only reconciliation may adopt a new relay
                // entitlement generation for the exact same account and seat.
                var departure = prior.Departure;
                if (departure?.ObservationEpoch == long.MaxValue) return CoopWriteOutcome.Unknown;
                if (departure != null) departure = departure with
                { State = DepartureState.Ambiguous, Acknowledged = false, ObservationEpoch = departure.ObservationEpoch + 1 };
                slot = prior with { Selection = selected, Departure = departure, Eligibility = null };
            }
            if (slot?.Online is not { } old || old.ObservationEpoch == long.MaxValue ||
                (expectedCommand is { } requested && old.CommandId != requested)) return CoopWriteOutcome.Unknown;
            commandId = old.CommandId;
            observation = old.ObservationEpoch + 1;
            if (!SaveRoom(state, slot with { Online = old with { ObservationEpoch = observation, RecheckRequired = true } }))
                return CoopWriteOutcome.Unknown;
        }
        OnlineReceipt? reply = null;
        try { reply = await ports.ReadOnlineAsync(selected, new(selected.Room, commandId), () => StillReadOnline(selected, commandId, observation, authorize, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { }
        if (!Allowed(selected, authorize, ct)) return CoopWriteOutcome.Unknown;
        return ApplyOnline(selected, commandId, reply, true, observation);
    }

    internal bool ObserveEligibility(CoopSelection selected, RoomEligibility snapshot, Func<bool> authorize)
    {
        if (!Allowed(selected, authorize, default)) return false;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (!HasLease(slot, Now) || snapshot.Room != selected.Room || snapshot.OwnSeat != selected.Seat ||
                snapshot.Lease != slot!.Online!.Lease || snapshot.ExpiresAt <= Now || snapshot.Revision < slot.Online.Revision ||
                snapshot.AuthoritySequence <= 0 || !Enum.IsDefined(snapshot.Mode) ||
                slot.LastEligibilityLease == snapshot.Lease && (snapshot.Revision < slot.LastRosterRevision ||
                    snapshot.AuthoritySequence <= slot.LastAuthoritySequence)) return false;
            if (!Enum.IsDefined(snapshot.Cohort) || !Enum.IsDefined(snapshot.Association) ||
                snapshot.MissingParticipants is < 0 or > 4 || snapshot.MissingExplicitAlternates is < 0 or > 3)
                return false;
            Guid ownLink = Guid.Empty;
            if (snapshot.AuthorityReady)
            {
                // Validate the already-selected quartet. Never select, rank, or
                // advance an alternate-room queue locally. The existing
                // server attests the scoped default association for each Alt.
                if (snapshot.Association == AssociationPolicy.BlockedByAltOwner) return false;
                var seats = snapshot.Assigned.ToArray();
                if (seats.Length != 4 || seats.Select(s => s.Participant).Distinct().Count() != 4 ||
                    seats.Select(s => (s.Room, s.Seat)).Distinct().Count() != 4 ||
                    seats.Any(s => s.Room == Guid.Empty || s.Seat == Guid.Empty || s.Participant == Guid.Empty ||
                        !Enum.IsDefined(s.Role))) return false;
                var own = seats.SingleOrDefault(s => s.Room == selected.Room && s.Seat == selected.Seat);
                if (own.Seat == Guid.Empty || own.Role != selected.Role) return false;

                if (snapshot.Mode == RoomMode.Exclusive)
                {
                    var main = seats.Where(s => s.Role == LocalRole.Main).ToArray();
                    if (main.Length != 1 || snapshot.Cohort != CohortPhase.Ready || snapshot.Association != AssociationPolicy.DefaultAllowed ||
                        seats.Any(s => s.Role == LocalRole.Alternate &&
                        (s.Association != AssociationPolicy.DefaultAllowed || !s.HelperOptedIn || s.AssignmentScope == Guid.Empty || s.AssignedMainRoom != main[0].Room ||
                            s.Room == main[0].Room))) return false;
                    ownLink = own.Role == LocalRole.Alternate ? own.AssignmentScope : Guid.Empty;
                }
            }
            string? related = ValidName(snapshot.AuthorizedContextRoomName) && snapshot.Cohort != CohortPhase.AssociationUnverified
                ? snapshot.AuthorizedContextRoomName : null;
            var expiry = snapshot.ExpiresAt < slot.Online.Until ? snapshot.ExpiresAt : slot.Online.Until;
            return SaveRoom(state, slot with
            {
                Eligibility = new(snapshot.Mode, snapshot.Revision, snapshot.AuthoritySequence, expiry, snapshot.Lease,
                    snapshot.MissingParticipants, snapshot.MissingExplicitAlternates, snapshot.Cohort, related,
                    snapshot.AuthorityReady, ownLink, snapshot.Association),
                LastEligibilityLease = snapshot.Lease,
                LastAuthoritySequence = snapshot.AuthoritySequence,
                LastRosterRevision = snapshot.Revision
            });
        }
    }

    // Only a separately authorized caller can request departure. SetOnline and
    // observation never call this method, nor do any of them create automation.
    internal async Task<CoopWriteOutcome> RequestDepartureAsync(CoopSelection selected, Guid attemptId,
        Func<bool> authorize, CancellationToken ct = default)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        if (ct.IsCancellationRequested || !authorize() || attemptId == Guid.Empty) return CoopWriteOutcome.Rejected;
        DepartureCommand command;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot?.Departure is { } previous)
            {
                if (previous.Command.AttemptId == attemptId) return previous.Refusal ?? Describe(previous.State);
                // A new attempt after an old one requires future server-side
                // verified previous-attempt policy. No client replay.
                return CoopWriteOutcome.Unknown;
            }
            if (IsActive(state.Native) || !HasLease(slot, Now) || slot!.Eligibility is not { OwnEligible: true } ready ||
                ready.ExpiresAt <= Now || ready.Lease != slot.Online!.Lease)
                return CoopWriteOutcome.Rejected;
            command = new(selected.Room, attemptId, ready.Revision, ready.AuthoritySequence);
            if (!SaveRoom(state, slot with { Departure = new(command, DepartureState.Accepted) }))
                return CoopWriteOutcome.Rejected;
        }
        if (!Allowed(selected, authorize, ct))
            return ApplyDeparture(selected, command, new(selected.Room, selected.Seat, attemptId,
                command.ExpectedRosterRevision, DepartureState.Canceled), observation: 0);
        DepartureReceipt? reply = null;
        try { reply = await ports.RequestDepartureAsync(selected, command, () => StillDeparture(selected, command, authorize, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { }
        return ApplyDeparture(selected, command, Allowed(selected, authorize, ct) ? reply : null, observation: 0);
    }

    internal async Task<CoopWriteOutcome> ReconcileDepartureAsync(CoopSelection selected, Func<bool> authorize, CancellationToken ct = default)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        if (ct.IsCancellationRequested || !authorize()) return CoopWriteOutcome.Rejected;
        DepartureCommand command;
        long observation;
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot?.Departure is not { } prior || prior.ObservationEpoch == long.MaxValue)
                return CoopWriteOutcome.Unknown;
            command = prior.Command;
            observation = prior.ObservationEpoch + 1;
            if (!SaveRoom(state, slot with { Departure = prior with { ObservationEpoch = observation } }))
                return CoopWriteOutcome.Unknown;
        }
        DepartureReceipt? reply = null;
        try { reply = await ports.ReadDepartureAsync(selected, command, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { }
        return Allowed(selected, authorize, ct) ? ApplyDeparture(selected, command, reply, observation) : CoopWriteOutcome.Unknown;
    }

    internal async Task<CoopWriteOutcome> StartNativeAsync(CoopSelection selected, Guid dispatchId, SeatGrant grant,
        Func<bool> authorize, CancellationToken ct = default)
    {
        if (SelectionRefusal(selected) is { } refusal) return refusal;
        if (ct.IsCancellationRequested || !authorize() || dispatchId == Guid.Empty || grant.ClaimId == Guid.Empty)
            return CoopWriteOutcome.Rejected;
        var command = new NativeCommand(selected, dispatchId, grant);
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            if (state.Revision < 0) return CoopWriteOutcome.Unknown;
            if (IsActive(state.Native))
            {
                if (state.Native!.State == LocalExecutionState.Unknown) return CoopWriteOutcome.Unknown;
                if (state.Native.Command != command) return CoopWriteOutcome.Rejected;
                return state.Native.State == LocalExecutionState.Running ? CoopWriteOutcome.Confirmed : CoopWriteOutcome.Pending;
            }
            if (state.DispatchedAttempts.ContainsKey(grant.AttemptId) || state.DispatchedAttempts.Count >= MaxRecordedNativeAttempts)
                return CoopWriteOutcome.Rejected;
            if (!MayStart(Find(state, selected), command)) return CoopWriteOutcome.Rejected;
            if (!Save(state, selected.Account, state with
                {
                    Native = new(command, LocalExecutionState.Pending, Guid.Empty, 0),
                    DispatchedAttempts = state.DispatchedAttempts.Add(grant.AttemptId, LocalExecutionState.Pending)
                })) return CoopWriteOutcome.Rejected;
        }

        RunnerReply reply = RunnerReply.Ambiguous;
        if (!StillNative(command, authorize, ct)) return ApplyLaunch(command, RunnerReply.RejectedNeverExecuted);
        try { reply = await ports.StartNativeAsync(command, () => StillNative(command, authorize, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { }
        if (!Allowed(selected, authorize, ct)) reply = RunnerReply.Ambiguous;
        return ApplyLaunch(command, reply);
    }

    // Read-only reconciliation. Even after reconstructing the coordinator from
    // a journal it never calls StartNativeAsync or sends an old attempt again.
    internal async Task<bool> ReconcileNativeAsync(CoopSelection selected, Func<bool> authorize, CancellationToken ct = default)
    {
        if (!Allowed(selected, authorize, ct)) return false;
        NativeCommand command;
        lock (_sync)
        {
            var execution = journal.Read(selected.Account).Native;
            if (!IsActive(execution) || !SameBinding(execution!.Command.Selection, selected)) return false;
            command = execution.Command;
        }
        NativeEvidence? evidence;
        try { evidence = await ports.ReadNativeAsync(command, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUncertain(ex)) { return false; }
        return evidence != null && Allowed(selected, authorize, ct) && ApplyEvidence(selected, evidence);
    }

    internal bool ApplyEvidence(CoopSelection selected, NativeEvidence evidence)
    {
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var old = state.Native;
            if (!IsActive(old) || !SameBinding(old!.Command.Selection, selected) || !Matches(old.Command, evidence) ||
                evidence.Sequence <= old.EvidenceSequence) return false;
            Guid instance = evidence.ExecutionInstance;
            switch (evidence.State)
            {
                case LocalExecutionState.Running:
                    if (instance == Guid.Empty || old.ExecutionInstance != Guid.Empty && old.ExecutionInstance != instance) return false;
                    break;
                case LocalExecutionState.Stopped:
                case LocalExecutionState.Completed:
                    // No completion inferred from acceptance, a server state,
                    // a prior run, or an unverified local process.
                    if (instance == Guid.Empty || old.ExecutionInstance != instance) return false;
                    break;
                case LocalExecutionState.NeverStarted:
                    if (old.ExecutionInstance != Guid.Empty || instance != Guid.Empty) return false;
                    break;
                default:
                    return false;
            }

            return SaveExecution(state, old with { State = evidence.State, ExecutionInstance = instance, EvidenceSequence = evidence.Sequence });
        }
    }

    internal bool MarkRoomDisconnected(CoopSelection selected) => InvalidateView(selected, cancel: false);
    internal bool CancelRoom(CoopSelection selected, bool operatorStopped = false) =>
        InvalidateView(selected, cancel: true, operatorStopped: operatorStopped);
    internal bool CancelIdleOnline(CoopSelection selected, Guid command)
        => command != Guid.Empty && InvalidateView(selected, cancel: true, idleCommand: command);

    internal bool RequireOnlineReadback(CoopSelection selected, Guid command)
    {
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            if (Find(state, selected) is not { Canceled: false, Online: { } current } slot ||
                current.CommandId != command || current.ObservationEpoch == long.MaxValue) return false;
            return SaveRoom(state, slot with { Online = current with
            { RecheckRequired = true, ObservationEpoch = current.ObservationEpoch + 1 } });
        }
    }

    private bool InvalidateView(CoopSelection selected, bool cancel, Guid idleCommand = default, bool operatorStopped = false)
    {
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            if (Find(state, selected) is not { } slot) return false;
            if (idleCommand != Guid.Empty && (slot.Online is not { } owned || owned.CommandId != idleCommand ||
                owned.Lease != Guid.Empty && slot.PresenceRide?.Lease == owned.Lease)) return false;
            if (slot.Online?.ObservationEpoch == long.MaxValue || slot.Departure?.ObservationEpoch == long.MaxValue) return false;
            var lost = slot.Online is { } online ? online with
            {
                OperatorStopped = online.OperatorStopped || operatorStopped,
                RecheckRequired = online.Status != CoopWriteOutcome.Rejected,
                ObservationEpoch = online.ObservationEpoch + 1,
                Status = online.Status == CoopWriteOutcome.Pending ? CoopWriteOutcome.Unknown : online.Status,
            } : null;
            var dep = slot.Departure;
            if (dep is not null)
                dep = dep with
                {
                    ObservationEpoch = dep.ObservationEpoch + 1,
                    State = dep.State is DepartureState.Accepted or DepartureState.AwaitingConfirmation ? DepartureState.Ambiguous : dep.State
                };
            var next = state with { Rooms = state.Rooms.SetItem(selected.Room, slot with
                {
                    Online = lost, Canceled = cancel || slot.Canceled, Eligibility = null, Departure = dep,
                    GuestRelease = cancel && slot.GuestRelease is { Closed: false } release
                        ? release with { Closed = true } : slot.GuestRelease,
                }) };
            if (IsActive(next.Native) && Same(next.Native!.Command.Selection, selected))
                next = next with
                {
                    Native = next.Native with { State = LocalExecutionState.Unknown },
                    DispatchedAttempts = next.DispatchedAttempts.SetItem(next.Native.Command.Grant.AttemptId, LocalExecutionState.Unknown)
                };
            // Local cancel/disconnect changes observation, not process lifetime.
            return Save(state, selected.Account, next);
        }
    }

    private CoopWriteOutcome ApplyOnline(CoopSelection selected, Guid id, OnlineReceipt? reply, bool reconcile, long observation)
    {
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot?.Online is not { } pending || pending.CommandId != id || pending.ObservationEpoch != observation ||
                (!reconcile && (slot.Canceled || pending.RecheckRequired))) return CoopWriteOutcome.Unknown;
            var next = pending with { Status = CoopWriteOutcome.Unknown };
            bool readRefused = false;
            if (reply is not null && reply.Room == selected.Room && reply.Seat == selected.Seat && reply.CommandId == id && reply.RoomCategory == selected.RoomCategory)
            {
                var now = Now;
                readRefused = reconcile && reply.Verdict == OnlineVerdict.Denied;
                next = reply.Verdict switch
                {
                    OnlineVerdict.Accepted => next with { Status = CoopWriteOutcome.Pending },
                    OnlineVerdict.Denied when reconcile => next with { RecheckRequired = true },
                    OnlineVerdict.Denied => new(id, CoopWriteOutcome.Denied, Guid.Empty, default, 0, ObservationEpoch: observation),
                    OnlineVerdict.RoleMismatch => new(id, CoopWriteOutcome.RoleMismatch, Guid.Empty, default, 0, ObservationEpoch: observation),
                    OnlineVerdict.Rejected => new(id, CoopWriteOutcome.Rejected, Guid.Empty, default, 0, ObservationEpoch: observation),
                    OnlineVerdict.LeaseNoLongerCurrent when reconcile && reply.LeaseId != Guid.Empty &&
                        (pending.Lease == Guid.Empty || pending.Lease == reply.LeaseId) && reply.RosterRevision > 0 &&
                        reply.RosterRevision >= pending.Revision => new(id, CoopWriteOutcome.Rejected, Guid.Empty, default, reply.RosterRevision, ObservationEpoch: observation),
                    OnlineVerdict.LeaseConfirmed when reply.LeaseId != Guid.Empty &&
                        (pending.Lease == Guid.Empty || pending.Lease == reply.LeaseId) && reply.RosterRevision > 0 &&
                        reply.RosterRevision >= pending.Revision && reply.LeaseExpiresAt > now &&
                        reply.LeaseExpiresAt <= now + MaximumLease => new(id, CoopWriteOutcome.Confirmed, reply.LeaseId, reply.LeaseExpiresAt, reply.RosterRevision, ObservationEpoch: observation),
                    _ => next,
                };
            }
            var keep = next.Status == CoopWriteOutcome.Confirmed && slot.Eligibility is { } e &&
                e.Lease == next.Lease && e.Revision >= next.Revision ? e : null;
            var display = slot.Selection;
            if (next.Status == CoopWriteOutcome.Confirmed)
            {
                if (ValidName(reply?.VerifiedRoomName)) display = display with { TrustedRoomName = reply!.VerifiedRoomName! };
                else if (!ValidName(display.TrustedRoomName)) display = selected;
            }
            var ride = slot.PresenceRide;
            // Fill the command for rides reserved by an older client while a signed status
            // can still prove the exact lease. An offline receipt without a lease cannot do so.
            if (!slot.Canceled && ride is { OnlineCommand: var command } && command == Guid.Empty &&
                reply is not null && reply.LeaseId == ride.Lease && next.Revision > 0 &&
                next.Status is CoopWriteOutcome.Confirmed or CoopWriteOutcome.Rejected)
                ride = ride with { OnlineCommand = id };
            if (selected.Role == LocalRole.Main && !slot.Canceled && next is { Status: CoopWriteOutcome.Rejected, Revision: > 0 } &&
                ride is { DispatchedAt: not null } && reply is { CompletedHostRide: { } completed } &&
                completed == ride.Ride && reply.LeaseId == ride.Lease)
                ride = ride with { CompletedOnlineCommand = id };
            bool moderated = false;
            next = next with { OriginalOnlineCommand = pending.OriginalOnlineCommand, OperatorStopped = pending.OperatorStopped };
            if (next.Status == CoopWriteOutcome.Rejected &&
                reply?.TerminalReason is "admin-offline" or "frozen" or "host-interrupted")
            {
                bool matchedFreeze = ride is { } hosted && reply.LeaseId == hosted.Lease && reply.FrozenByRideId == hosted.Ride;
                next = next with
                {
                    TerminalReason = reply.TerminalReason,
                    TerminalAt = pending.TerminalReason == reply.TerminalReason ? pending.TerminalAt ?? Now : Now,
                    FrozenByRideId = matchedFreeze ? reply.FrozenByRideId : null,
                    FrozenUntil = matchedFreeze ? reply.FrozenUntil : null,
                };
                moderated = reply.TerminalReason is "admin-offline" or "frozen";
            }
            if (!SaveRoom(state, slot with
                {
                    Online = next, Eligibility = keep, Selection = display, PresenceRide = ride,
                    Canceled = slot.Canceled || moderated,
                    GuestRelease = moderated && slot.GuestRelease is { Closed: false } release
                        ? release with { Closed = true } : slot.GuestRelease,
                }))
                return CoopWriteOutcome.Unknown;
            return readRefused ? CoopWriteOutcome.Denied : next.Status;
        }
    }

    private CoopWriteOutcome ApplyDeparture(CoopSelection selected, DepartureCommand command, DepartureReceipt? reply, long observation)
    {
        lock (_sync)
        {
            var state = journal.Read(selected.Account);
            var slot = Find(state, selected);
            if (slot?.Departure is not { } previous || previous.Command != command || previous.ObservationEpoch != observation || slot.Canceled)
                return CoopWriteOutcome.Unknown;
            bool matches = reply is not null && reply.Room == selected.Room && reply.OwnSeat == selected.Seat &&
                reply.AttemptId == command.AttemptId && reply.RosterRevision == command.ExpectedRosterRevision;
            var refusal = matches && reply!.DefinitiveAdmissionRefusal is CoopWriteOutcome.Denied or CoopWriteOutcome.RoleMismatch
                ? reply.DefinitiveAdmissionRefusal : null;
            var server = refusal.HasValue ? DepartureState.Failed :
                matches && Enum.IsDefined(reply!.State) ? reply.State : DepartureState.Ambiguous;
            if (previous.State is DepartureState.Completed or DepartureState.Canceled or DepartureState.Failed)
                return previous.Refusal ?? Describe(previous.State);
            // Ignore an old "queued" response after authoritative departure.
            if (previous.State == DepartureState.NormalDeparted && server is
                DepartureState.Accepted or DepartureState.AwaitingConfirmation or DepartureState.Ambiguous) return CoopWriteOutcome.Confirmed;
            if (previous.State == DepartureState.Ambiguous && server is DepartureState.Accepted or DepartureState.AwaitingConfirmation)
                return CoopWriteOutcome.Unknown;
            return SaveRoom(state, slot with { Departure = new(command, server, server != DepartureState.Ambiguous, observation, refusal) }) ? refusal ?? Describe(server) : CoopWriteOutcome.Unknown;
        }
    }

    private CoopWriteOutcome ApplyLaunch(NativeCommand command, RunnerReply reply)
    {
        lock (_sync)
        {
            var state = journal.Read(command.Selection.Account);
            if (state.Native is not { } old || old.Command != command || !IsActive(old))
                return CoopWriteOutcome.Unknown;
            if (old.ExecutionInstance != Guid.Empty) return CoopWriteOutcome.Confirmed;
            if (old.State == LocalExecutionState.Unknown) return CoopWriteOutcome.Unknown;
            var result = reply switch
            {
                RunnerReply.Accepted => LocalExecutionState.Accepted,
                RunnerReply.RejectedNeverExecuted or RunnerReply.DeniedNeverExecuted => LocalExecutionState.NeverStarted,
                _ => LocalExecutionState.Unknown,
            };
            if (!SaveExecution(state, old with { State = result })) return CoopWriteOutcome.Unknown;
            return result == LocalExecutionState.NeverStarted ?
                (reply == RunnerReply.DeniedNeverExecuted ? CoopWriteOutcome.Denied : CoopWriteOutcome.Rejected) :
                   result == LocalExecutionState.Accepted ? CoopWriteOutcome.Pending : CoopWriteOutcome.Unknown;
        }
    }

    private bool StillReadOnline(CoopSelection selected, Guid commandId, long observation, Func<bool> authorize, CancellationToken ct)
    {
        if (!Allowed(selected, authorize, ct)) return false;
        lock (_sync)
            return Find(journal.Read(selected.Account), selected)?.Online is { } current &&
                current.CommandId == commandId && current.ObservationEpoch == observation;
    }
    private bool StillOnlineCommand(CoopSelection selected, Guid id, Func<bool> authorize, CancellationToken ct)
    {
        if (!Allowed(selected, authorize, ct)) return false;
        lock (_sync)
            return Find(journal.Read(selected.Account), selected) is { Canceled: false, Online: { } slot } &&
                slot.CommandId == id && slot.ObservationEpoch == 0 && !slot.RecheckRequired;
    }

    private bool StillDeparture(CoopSelection selected, DepartureCommand command, Func<bool> authorize, CancellationToken ct)
    {
        if (!Allowed(selected, authorize, ct)) return false;
        lock (_sync)
        {
            var slot = Find(journal.Read(selected.Account), selected);
            return HasLease(slot, Now) && slot!.Eligibility is { OwnEligible: true } e && e.ExpiresAt > Now &&
                e.Revision == command.ExpectedRosterRevision && e.AuthoritySequence == command.ExpectedAuthoritySequence &&
                slot.Departure?.Command == command &&
                slot.Departure.State == DepartureState.Accepted && slot.Departure.ObservationEpoch == 0;
        }
    }

    private bool StillNative(NativeCommand command, Func<bool> authorize, CancellationToken ct)
    {
        if (!Allowed(command.Selection, authorize, ct)) return false;
        lock (_sync)
        {
            var state = journal.Read(command.Selection.Account);
            return state.Native is { State: LocalExecutionState.Pending } local && local.Command == command &&
                MayStart(Find(state, command.Selection), command);
        }
    }

    private bool MayStart(RoomState? slot, NativeCommand command) =>
        HasLease(slot, Now) && slot!.Eligibility is { OwnEligible: true } eligible && eligible.ExpiresAt > Now &&
        slot.Departure is { Acknowledged: true, State: DepartureState.Accepted or DepartureState.AwaitingConfirmation or DepartureState.NormalDeparted } departed &&
        departed.Command.AttemptId == command.Grant.AttemptId && departed.Command.ExpectedRosterRevision == command.Grant.RosterRevision &&
        eligible.Revision == command.Grant.RosterRevision && command.Grant.LeaseId == slot.Online!.Lease &&
        eligible.AuthoritySequence == command.Grant.AuthoritySequence &&
        command.Grant.AssignmentScope == eligible.AssignmentScope && command.Grant.ExpiresAt > Now &&
        command.Grant.Room == command.Selection.Room && command.Grant.Seat == command.Selection.Seat &&
        command.Grant.Role == command.Selection.Role;

    private bool SaveRoom(AccountState prior, RoomState slot) =>
        Save(prior, slot.Selection.Account, prior with { Rooms = prior.Rooms.SetItem(slot.Selection.Room, slot) });

    private bool SaveExecution(AccountState prior, NativeReservation reservation) => Save(prior, reservation.Command.Selection.Account,
        prior with { Native = reservation, DispatchedAttempts = prior.DispatchedAttempts.SetItem(reservation.Command.Grant.AttemptId, reservation.State) });

    private bool Save(AccountState prior, Guid account, AccountState next)
    {
        if (prior.Revision is < 0 or long.MaxValue) return false;
        try { return journal.TrySave(account, prior.Revision, next with { Revision = prior.Revision + 1 }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static RoomState? Find(AccountState state, CoopSelection selected) =>
        state.Rooms.TryGetValue(selected.Room, out var room) && Same(room.Selection, selected) ? room : null;

    private static bool Same(CoopSelection a, CoopSelection b) =>
        SameBinding(a, b) && a.EntitlementGeneration == b.EntitlementGeneration;

    private static bool SameBinding(CoopSelection a, CoopSelection b) =>
        a.Account == b.Account && a.BindingGeneration == b.BindingGeneration && a.Room == b.Room &&
        a.Seat == b.Seat && a.Role == b.Role && a.AlternateEnabled == b.AlternateEnabled && a.RoomCategory == b.RoomCategory;

    private static bool ValidName(string? title) => title is { Length: > 0 and <= 80 } && !title.Any(char.IsControl);

    private CoopWriteOutcome? SelectionRefusal(CoopSelection selected)
    {
        if (selected.Account == Guid.Empty || selected.BindingGeneration == Guid.Empty ||
            selected.Room == Guid.Empty || selected.Seat == Guid.Empty ||
            !Enum.IsDefined(selected.Role) || !Enum.IsDefined(selected.RoomCategory) || !ValidName(selected.TrustedRoomName))
            return CoopWriteOutcome.Rejected;
        if ((selected.Role == LocalRole.Main) != (selected.RoomCategory == LobbyRoomCategory.Main))
            return CoopWriteOutcome.RoleMismatch;
        if (selected.Role == LocalRole.Alternate && !selected.AlternateEnabled) return CoopWriteOutcome.Rejected;
        ModuleEntitlement granted;
        try { granted = entitlement.Read(selected.Account); }
        catch (Exception ex) when (IsUncertain(ex)) { return CoopWriteOutcome.Unknown; }
        if (granted.Status == EntitlementStatus.Denied) return CoopWriteOutcome.Denied;
        if (granted.Status != EntitlementStatus.Granted || granted.Generation == Guid.Empty ||
            granted.Generation != selected.EntitlementGeneration || granted.ExpiresAt <= Now) return CoopWriteOutcome.Unknown;
        return null;
    }

    private bool Allowed(CoopSelection selected, Func<bool> authorize, CancellationToken ct) =>
        !ct.IsCancellationRequested && SelectionRefusal(selected) == null && authorize();

    private static bool HasLease(RoomState? slot, DateTimeOffset now) =>
        slot is { Canceled: false, Online: { Status: CoopWriteOutcome.Confirmed, RecheckRequired: false } online } &&
        online.Until > now && online.Lease != Guid.Empty;

    private static bool InFlight(OnlineSlot? slot) => slot is { Status: CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown };
    private static bool IsDepartureUnsettled(RoomState slot) => slot.Departure is
        { State: DepartureState.Accepted or DepartureState.AwaitingConfirmation or DepartureState.Ambiguous or DepartureState.NormalDeparted };
    private static bool IsActive(NativeReservation? item) => item is
        { State: LocalExecutionState.Pending or LocalExecutionState.Accepted or LocalExecutionState.Unknown or LocalExecutionState.Running };
    private static bool IsUncertain(Exception error) => error is IOException or System.Net.Http.HttpRequestException or OperationCanceledException or TimeoutException;

    private static CoopWriteOutcome Describe(DepartureState state) => state switch
    {
        DepartureState.NormalDeparted or DepartureState.Completed => CoopWriteOutcome.Confirmed,
        DepartureState.Accepted or DepartureState.AwaitingConfirmation => CoopWriteOutcome.Pending,
        DepartureState.Failed or DepartureState.Canceled => CoopWriteOutcome.Rejected,
        _ => CoopWriteOutcome.Unknown,
    };

    private static bool Matches(NativeCommand command, NativeEvidence evidence) =>
        evidence.Account == command.Selection.Account && evidence.BindingGeneration == command.Selection.BindingGeneration &&
        evidence.Room == command.Selection.Room && evidence.Seat == command.Selection.Seat &&
        evidence.AttemptId == command.Grant.AttemptId && evidence.ClaimId == command.Grant.ClaimId &&
        evidence.DispatchId == command.DispatchId;
}
