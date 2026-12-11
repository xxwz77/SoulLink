using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.CoopDogfood.Native;

internal enum DesktopDepartureOperation { Request, Status, Claim, Cancel }
internal enum DesktopDepartureTransportState { Observed, RefusedBeforeSend, Denied, Conflict, Unknown }

internal readonly record struct DesktopDepartureTransportResult<T>(DesktopDepartureTransportState State, T? Receipt)
    where T : class;
internal sealed record DesktopPoolView(Guid OwnRoom, Guid OwnSeat, string Revision, int ReadyDistinctAlternates);
internal sealed record DesktopDepartureIntent(Guid AttemptId, long ExpectedRosterRevision, string? PoolRevision = null,
    Guid? PreviousAttemptId = null);
internal enum DesktopDepartureMemberState { Pending, Claimed, Accepted, Started, FailedNoExecution, StoppedAfterStart, Completed, Abandoned }
internal sealed record DesktopDepartureView(Guid OwnRoom, Guid OwnSeat, Guid AttemptId, Guid? PreviousAttemptId,
    long RosterRevision, DepartureState State, int RosterSize, DesktopDepartureMemberState? YourState, bool MayRetry);
internal sealed record DesktopCurrentDeparture(DesktopDepartureView? Assignment);
// This is only the scoped server claim receipt. It is NOT a SeatGrant, a native
// launch request, or confirmation that a game or a process started.
internal sealed record DesktopDepartureClaim(Guid OwnRoom, Guid OwnSeat, Guid AttemptId, Guid LeaseId,
    Guid ClaimId, bool ExecutePermission);

internal interface ICoopDepartureTicketAuthority : ICoopOnlineAuthority
{
    // Endpoints have different Relay scopes. Read operations may share only the
    // documented departure.status scope, never a request/claim/cancel ticket.
    Task<ScopedCoopTicket> IssueDepartureTicketAsync(CoopSelection target, DesktopDepartureOperation operation,
        CancellationToken ct);
}

internal interface IDesktopDepartureWireFence
{
    // One shot for an operation and exact attempt before sending anything to
    // the lobby. A claim cannot be replayed by supplying a new claim ID.
    // False (including storage unavailable) must never enable another POST.
    bool TryBegin(CoopSelection target, Guid attempt, DesktopDepartureOperation operation);
}

internal sealed partial class LobbyOnlineBridge
{
    private readonly IDesktopDepartureWireFence? _departureWrites;

    internal Task<DesktopDepartureTransportResult<DesktopPoolView>> ReadDesktopPoolAsync(
        CoopSelection target, Func<bool> authorize, CancellationToken ct = default)
    {
        if (target.Role != LocalRole.Main) return Refusal<DesktopPoolView>();
        return SendDeparture<DesktopPoolView>(target, DesktopDepartureOperation.Status, "/pool", Guid.Empty, null,
            authorize, ct, json => {
                if (!Field(json, "revision", out var opaque) || opaque.ValueKind != JsonValueKind.String ||
                    opaque.GetString() is not { } revision || !ValidPoolId(revision) ||
                    !NumericField(json, "readyDistinctAlternates", out long ready) || ready is < 0 or > int.MaxValue)
                    return null;
                return new(target.Room, target.Seat, revision, (int)ready);
            });
    }

    internal Task<DesktopDepartureTransportResult<DesktopCurrentDeparture>> ReadDesktopCurrentDepartureAsync(
        CoopSelection target, Func<bool> authorize, CancellationToken ct = default) =>
        SendDeparture<DesktopCurrentDeparture>(target, DesktopDepartureOperation.Status, "/current", Guid.Empty, null,
            authorize, ct, json => {
                if (!Field(json, "attempt", out var assignment)) return null;
                if (assignment.ValueKind == JsonValueKind.Null) return new(null);
                var snapshot = DecodeView(assignment, target, Guid.Empty);
                return snapshot == null ? null : new(snapshot);
            });

    internal Task<DesktopDepartureTransportResult<DesktopDepartureView>> RequestDesktopDepartureAsync(
        CoopSelection target, DesktopDepartureIntent request, Func<bool> authorize, CancellationToken ct = default)
    {
        if (target.Role != LocalRole.Main || request.AttemptId == Guid.Empty ||
            request.ExpectedRosterRevision < 0 ||
            (request.PoolRevision == null ? request.ExpectedRosterRevision == 0 : !ValidPoolId(request.PoolRevision)) ||
            request.PreviousAttemptId == Guid.Empty || request.PreviousAttemptId == request.AttemptId)
            return Refusal<DesktopDepartureView>();
        return SendDeparture<DesktopDepartureView>(target, DesktopDepartureOperation.Request, "/departures", request.AttemptId,
            new { attemptId = request.AttemptId, rosterRevision = request.ExpectedRosterRevision,
                poolRevision = request.PoolRevision, previousAttemptId = request.PreviousAttemptId }, authorize, ct,
            json => DecodeView(json, target, request.AttemptId) is { } snapshot &&
                snapshot.PreviousAttemptId == request.PreviousAttemptId &&
                (request.ExpectedRosterRevision == 0 || snapshot.RosterRevision == request.ExpectedRosterRevision)
                ? snapshot : null);
    }

    internal Task<DesktopDepartureTransportResult<DesktopDepartureView>> ReadDesktopDepartureAsync(
        CoopSelection target, Guid attempt, Func<bool> authorize, CancellationToken ct = default) =>
        attempt == Guid.Empty ? Refusal<DesktopDepartureView>() :
            SendDeparture<DesktopDepartureView>(target, DesktopDepartureOperation.Status, $"/departures/{attempt:D}", attempt, null,
                authorize, ct, json => DecodeView(json, target, attempt));

    internal Task<DesktopDepartureTransportResult<DesktopDepartureClaim>> ClaimDesktopDepartureAsync(
        CoopSelection target, Guid attempt, Guid lease, Guid claim, Func<bool> authorize, CancellationToken ct = default)
    {
        if (attempt == Guid.Empty || lease == Guid.Empty || claim == Guid.Empty)
            return Refusal<DesktopDepartureClaim>();
        return SendDeparture<DesktopDepartureClaim>(target, DesktopDepartureOperation.Claim, $"/departures/{attempt:D}/claim",
            attempt, new { leaseId = lease, claimId = claim }, authorize, ct, json => {
                if (!GuidField(json, "claimId", "D", out var echoed) || echoed != claim ||
                    !BoolField(json, "execute", out var execute)) return null;
                return new(target.Room, target.Seat, attempt, lease, echoed, execute);
            });
    }

    internal Task<DesktopDepartureTransportResult<DesktopDepartureView>> CancelDesktopDepartureAsync(
        CoopSelection target, Guid attempt, Func<bool> authorize, CancellationToken ct = default) =>
        attempt == Guid.Empty || target.Role != LocalRole.Main ? Refusal<DesktopDepartureView>() :
            SendDeparture<DesktopDepartureView>(target, DesktopDepartureOperation.Cancel, $"/departures/{attempt:D}/cancel",
                attempt, null, authorize, ct, json => DecodeView(json, target, attempt));

    // Legacy host interface remains scoped to its already-confirmed numeric
    // roster revision. Pooled intents use the separate opaque revision API;
    // we never substitute a fresh pool revision for one the user approved.
    public async Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection target, DepartureCommand command,
        Func<bool> authorize, CancellationToken ct)
    {
        if (command.Room != target.Room || command.ExpectedAuthoritySequence <= 0) return null;
        var result = await RequestDesktopDepartureAsync(target,
            new(command.AttemptId, command.ExpectedRosterRevision), authorize, ct).ConfigureAwait(false);
        return Receipt(result, target, command);
    }

    public async Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection target, DepartureCommand command, CancellationToken ct)
    {
        if (command.Room != target.Room || command.ExpectedAuthoritySequence <= 0) return null;
        return Receipt(await ReadDesktopDepartureAsync(target, command.AttemptId, () => true, ct).ConfigureAwait(false),
            target, command);
    }

    private static DepartureReceipt? Receipt(DesktopDepartureTransportResult<DesktopDepartureView> result,
        CoopSelection target, DepartureCommand command)
        => result is { State: DesktopDepartureTransportState.Observed, Receipt: { } view } &&
            view.RosterRevision == command.ExpectedRosterRevision
            ? new(target.Room, target.Seat, command.AttemptId, view.RosterRevision, view.State) : null;

    private async Task<DesktopDepartureTransportResult<T>> SendDeparture<T>(
        CoopSelection target, DesktopDepartureOperation operation, string suffix, Guid attempt, object? body,
        Func<bool> authorize, CancellationToken ct, Func<JsonElement, T?> decode) where T : class
    {
        bool write = operation != DesktopDepartureOperation.Status;
        if (_authority is not ICoopDepartureTicketAuthority authority ||
            (write && (_departureWrites == null || attempt == Guid.Empty))) return await Refusal<T>().ConfigureAwait(false);
        bool Allowed(CancellationToken token) => !token.IsCancellationRequested && authorize() && HasOnlineBinding(target);
        try
        {
            if (!Allowed(ct)) return new(DesktopDepartureTransportState.RefusedBeforeSend, null);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(RequestBudget);
            var ticket = await authority.IssueDepartureTicketAsync(target, operation, budget.Token)
                .WaitAsync(budget.Token).ConfigureAwait(false);
            if (!Allowed(budget.Token)) return new(DesktopDepartureTransportState.RefusedBeforeSend, null);
            if (ticket.Status == ScopedCoopTicketStatus.Denied) return new(DesktopDepartureTransportState.Denied, null);
            if (ticket.Status != ScopedCoopTicketStatus.Issued || ticket.EntitlementRevision <= 0 ||
                ticket.ExpiresAt <= _clock.GetUtcNow() || ticket.Value is not { Length: 64 } value || !value.All(Uri.IsHexDigit))
                return new(DesktopDepartureTransportState.Unknown, null);

            using var request = new HttpRequestMessage(write ? HttpMethod.Post : HttpMethod.Get,
                new Uri(_origin, $"/api/coop/v1/rooms/{target.Room:N}{suffix}"));
            if (body != null) request.Content = JsonContent.Create(body);
            if (!request.Headers.TryAddWithoutValidation(TicketHeader, value)) return new(DesktopDepartureTransportState.RefusedBeforeSend, null);
            if (write && !_departureWrites!.TryBegin(target, attempt, operation)) return new(DesktopDepartureTransportState.Unknown, null);
            if (!Allowed(budget.Token)) return new(DesktopDepartureTransportState.RefusedBeforeSend, null);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
            if (!Allowed(budget.Token)) return new(DesktopDepartureTransportState.Unknown, null);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(DesktopDepartureTransportState.Denied, null);
            if (response.StatusCode == HttpStatusCode.Conflict) return new(DesktopDepartureTransportState.Conflict, null);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxReceiptBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return new(DesktopDepartureTransportState.Unknown, null);
            using var bytes = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var buffer = new byte[2048];
            for (;;)
            {
                var count = await stream.ReadAsync(buffer, budget.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (bytes.Length + count > MaxReceiptBytes) return new(DesktopDepartureTransportState.Unknown, null);
                bytes.Write(buffer, 0, count);
            }
            if (!Allowed(budget.Token)) return new(DesktopDepartureTransportState.Unknown, null);
            using var json = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 6 });
            var result = json.RootElement.ValueKind == JsonValueKind.Object ? decode(json.RootElement) : null;
            return result != null && Allowed(budget.Token)
                ? new(DesktopDepartureTransportState.Observed, result) : new(DesktopDepartureTransportState.Unknown, null);
        }
        catch (Exception ex) when (Uncertain(ex) || ex is JsonException or UnauthorizedAccessException)
        {
            // A timeout, corrupt receipt or cancellation after dispatch is
            // unresolved, never a fresh permission to replay the operation.
            return new(DesktopDepartureTransportState.Unknown, null);
        }
    }

    private static DesktopDepartureView? DecodeView(JsonElement json, CoopSelection target, Guid expected)
    {
        if (json.ValueKind != JsonValueKind.Object || !GuidField(json, "attemptId", "D", out var attempt) ||
            attempt == Guid.Empty || (expected != Guid.Empty && attempt != expected) ||
            !Field(json, "previousAttemptId", out var preceding) ||
            !NumericField(json, "rosterRevision", out var revision) || revision <= 0 ||
            !NumericField(json, "rosterSize", out var size) || size != 4 ||
            !NumericField(json, "state", out var state) || state < 0 || state > (int)DepartureState.Completed ||
            !Field(json, "yourState", out var mine) || !BoolField(json, "mayRetry", out var retry)) return null;
        Guid? previous = null;
        if (preceding.ValueKind != JsonValueKind.Null)
        {
            if (!GuidField(json, "previousAttemptId", "D", out var id) || id == Guid.Empty || id == attempt) return null;
            previous = id;
        }
        DesktopDepartureMemberState? member = null;
        if (mine.ValueKind != JsonValueKind.Null)
        {
            if (mine.ValueKind != JsonValueKind.Number || !mine.TryGetInt32(out var value) ||
                value < 0 || value > (int)DesktopDepartureMemberState.Abandoned) return null;
            member = (DesktopDepartureMemberState)value;
        }
        if (target.Role == LocalRole.Alternate && member == null) return null;
        if (retry && (DepartureState)state != DepartureState.Failed) return null;
        return new(target.Room, target.Seat, attempt, previous, revision, (DepartureState)state, (int)size, member, retry);
    }

    private static bool BoolField(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!Field(root, name, out var field) || field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = field.GetBoolean();
        return true;
    }

    private static bool ValidPoolId(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static Task<DesktopDepartureTransportResult<T>> Refusal<T>() where T : class
        => Task.FromResult(new DesktopDepartureTransportResult<T>(DesktopDepartureTransportState.RefusedBeforeSend, null));
}
