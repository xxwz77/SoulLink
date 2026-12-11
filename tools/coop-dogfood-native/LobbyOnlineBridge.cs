using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.CoopDogfood.Native;

internal enum ScopedCoopTicketStatus { Unavailable, Denied, Issued }
internal readonly record struct ScopedCoopTicket(ScopedCoopTicketStatus Status, string? Value = null,
    DateTimeOffset ExpiresAt = default, long EntitlementRevision = 0);

// Implement only with a trusted, revocable, local-game-account -> relay/lobby seat
// resolution. A local config ID, nickname, UID, X-Device-Code or mere entitlement
// is not such a binding. No client-supplied actor goes in the lobby request.
internal interface ICoopOnlineAuthority
{
    bool HasExactBinding(CoopSelection target);
    bool RequiresSeatPrecondition => false;
    Task<ScopedCoopTicket> IssueEnterTicketAsync(CoopSelection target, CancellationToken ct);
    Task<ScopedCoopTicket> IssueStatusTicketAsync(CoopSelection target, CancellationToken ct) =>
        Task.FromResult(new ScopedCoopTicket(ScopedCoopTicketStatus.Unavailable));
}

// Online by default. Departure transport additionally requires scoped authority
// and an explicitly provisioned wire fence. Neither surface can launch tasks
// or fall back to a legacy lobby write or a shared service bearer.
internal sealed partial class LobbyOnlineBridge : INativeCoopPorts, IDisposable
{
    private const string TicketHeader = "X-SoulLink-Coop-Ticket";
    private const int MaxReceiptBytes = 8192;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(5);
    private readonly ICoopOnlineAuthority? _authority;
    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly TimeProvider _clock;

    private LobbyOnlineBridge(Uri origin, HttpMessageHandler handler, ICoopOnlineAuthority? authority, TimeProvider clock, IDesktopDepartureWireFence? departureWrites = null)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.AbsolutePath != "/")
            throw new ArgumentException("Use a trusted HTTPS origin with no credentials or path.", nameof(origin));
        _origin = origin;
        _authority = authority;
        _departureWrites = departureWrites;
        _clock = clock;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // Retain the original signatures for already-built callers. They still
    // default to online/read-only. Native execution never changes here.
    internal static LobbyOnlineBridge ForIsolatedFixture(Uri origin, HttpMessageHandler handler,
        ICoopOnlineAuthority? authority, TimeProvider clock) =>
        ForIsolatedFixture(origin, handler, authority, clock, null);

    internal static LobbyOnlineBridge ForIsolatedFixture(Uri origin, HttpMessageHandler handler,
        ICoopOnlineAuthority? authority, TimeProvider clock, IDesktopDepartureWireFence? departureWrites)
        => new(origin, handler, authority, clock, departureWrites);

    internal static LobbyOnlineBridge ForTrustedOrigin(Uri origin, ICoopOnlineAuthority? authority, TimeProvider clock)
        => ForTrustedOrigin(origin, authority, clock, null);

    // Not a deployment switch. The host has to supply its exact bound authority
    // and dedicated reliable write fence; these are never silently provisioned.
    internal static LobbyOnlineBridge ForTrustedOrigin(Uri origin, ICoopOnlineAuthority? authority, TimeProvider clock,
        IDesktopDepartureWireFence? departureWrites) =>
        new(origin, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = RequestBudget,
            MaxResponseHeadersLength = 16
        }, authority, clock, departureWrites);

    internal bool HasOnlineBinding(CoopSelection target) =>
        _authority is not null && target.Account != Guid.Empty && target.BindingGeneration != Guid.Empty &&
        target.EntitlementGeneration != Guid.Empty && target.Room != Guid.Empty && target.Seat != Guid.Empty &&
        (target.Role, target.RoomCategory) is (LocalRole.Main, LobbyRoomCategory.Main) or
            (LocalRole.Alternate, LobbyRoomCategory.Alternate) &&
        (target.Role != LocalRole.Alternate || target.AlternateEnabled) &&
        _authority.HasExactBinding(target);

    public Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand command,
        Func<bool> authorize, CancellationToken ct) => SendOnlineAsync(target, command, authorize, readOnly: false, ct);

    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand command,
        Func<bool> authorize, CancellationToken ct) => SendOnlineAsync(target, command, authorize, readOnly: true, ct);

    private async Task<OnlineReceipt?> SendOnlineAsync(CoopSelection target, OnlineCommand command,
        Func<bool> authorize, bool readOnly, CancellationToken ct)
    {
        if (command.Room != target.Room || command.CommandId == Guid.Empty || ct.IsCancellationRequested ||
            !authorize()) return null;
        if (!HasOnlineBinding(target)) return readOnly ? null : Refused(target, command, OnlineVerdict.Rejected);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(RequestBudget);
        ScopedCoopTicket ticket;
        try
        {
            var issue = readOnly ? _authority!.IssueStatusTicketAsync(target, budget.Token) :
                _authority!.IssueEnterTicketAsync(target, budget.Token);
            ticket = await issue.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Uncertain(ex)) { return null; }
        // Obtaining a scoped relay ticket is not authorization to send after a
        // local selection/entitlement/revocation race.
        if (budget.IsCancellationRequested || !authorize() || !HasOnlineBinding(target)) return null;
        if (ticket.Status == ScopedCoopTicketStatus.Denied)
            return Refused(target, command, OnlineVerdict.Denied);
        if (ticket.Status != ScopedCoopTicketStatus.Issued || ticket.ExpiresAt <= _clock.GetUtcNow() ||
            ticket.Value is not { Length: 64 } value || !value.All(Uri.IsHexDigit) || (readOnly && ticket.EntitlementRevision <= 0))
            return null;

        var path = $"/api/coop/v1/rooms/{command.Room:N}/online" + (readOnly ? $"/{command.CommandId:D}" : "");
        using var request = new HttpRequestMessage(readOnly ? HttpMethod.Get : HttpMethod.Post, new Uri(_origin, path));
        if (!readOnly)
        {
            request.Content = _authority!.RequiresSeatPrecondition
                ? JsonContent.Create(new { commandId = command.CommandId, expectedSeat = target.Seat,
                    expectedBindingGeneration = target.BindingGeneration })
                : JsonContent.Create(new { commandId = command.CommandId });
        }
        if (!request.Headers.TryAddWithoutValidation(TicketHeader, value)) return null;
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                budget.Token).ConfigureAwait(false);
            if (budget.IsCancellationRequested || !authorize() || !HasOnlineBinding(target)) return null;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Refused(target, command, OnlineVerdict.Denied);
            bool exactLeaseEnded = readOnly && response.StatusCode == HttpStatusCode.Gone;
            if (response.StatusCode != HttpStatusCode.OK && !exactLeaseEnded || response.Content.Headers.ContentLength > MaxReceiptBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return null;
            using var bytes = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var buffer = new byte[2048];
            for (;;)
            {
                int count = await stream.ReadAsync(buffer, budget.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (bytes.Length + count > MaxReceiptBytes) return null;
                bytes.Write(buffer, 0, count);
            }
            if (budget.IsCancellationRequested || !authorize() || !HasOnlineBinding(target)) return null;
            using var json = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 6 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !GuidField(root, "commandId", "D", out Guid commandId) || commandId != command.CommandId ||
                !GuidField(root, "roomHandle", "N", out Guid room) || room != target.Room ||
                !GuidField(root, "seatHandle", "N", out Guid seat) || seat != target.Seat ||
                !GuidField(root, "leaseId", "D", out Guid lease) || lease == Guid.Empty ||
                !NumericField(root, "rosterRevision", out long revision) || revision <= 0 ||
                ((readOnly || _authority!.RequiresSeatPrecondition) &&
                    (!NumericField(root, "entitlementRevision", out long currentEntitlementRevision) ||
                    currentEntitlementRevision != ticket.EntitlementRevision))) return null;
            DateTimeOffset until = default;
            if (!exactLeaseEnded && (!Field(root, "leaseExpiresAt", out var untilValue) ||
                untilValue.ValueKind != JsonValueKind.String || !untilValue.TryGetDateTimeOffset(out until) || until <= _clock.GetUtcNow()))
                return null;
            // Category comes from the exact current trusted binding, not the
            // requested role or an unchecked string from the response.
            string? confirmedName = null;
            if (!exactLeaseEnded && Field(root, "roomName", out var name) &&
                name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 and <= 80 } display &&
                !display.Any(char.IsControl)) confirmedName = display;
            return new(room, seat, commandId, exactLeaseEnded ? OnlineVerdict.LeaseNoLongerCurrent : OnlineVerdict.LeaseConfirmed,
                lease, until, revision, target.RoomCategory, confirmedName);
        }
        catch (Exception ex) when (Uncertain(ex) || ex is JsonException) { return null; }
    }

    private static OnlineReceipt Refused(CoopSelection target, OnlineCommand command, OnlineVerdict verdict) =>
        new(target.Room, target.Seat, command.CommandId, verdict, Guid.Empty, default, 0, target.RoomCategory);

    private static bool Field(JsonElement root, string name, out JsonElement result)
    {
        result = default;
        bool found = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (found) return false;
            found = true;
            result = property.Value;
        }
        return found;
    }

    private static bool GuidField(JsonElement root, string name, string format, out Guid id)
    {
        id = Guid.Empty;
        return Field(root, name, out var value) && value.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(value.GetString(), format, out id) && id.ToString(format) == value.GetString();
    }

    private static bool NumericField(JsonElement root, string name, out long value)
    {
        value = 0;
        return Field(root, name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out value);
    }

    private static bool Uncertain(Exception ex) => ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException;


    public Task<RunnerReply> StartNativeAsync(NativeCommand command, Func<bool> authorize, CancellationToken ct) =>
        Task.FromResult(RunnerReply.DeniedNeverExecuted);
    public Task<NativeEvidence?> ReadNativeAsync(NativeCommand command, CancellationToken ct) =>
        Task.FromResult<NativeEvidence?>(null);
    public void Dispose() => _http.Dispose();
}
