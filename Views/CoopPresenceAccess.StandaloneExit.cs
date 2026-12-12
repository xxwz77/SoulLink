using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    // This ledger follows the standalone process across module reloads. A lease read from
    // disk, another Windows session, or the account's online list doesn't give us ownership.
    private static readonly Lock StandaloneExitGate = new();
    private static readonly Dictionary<(object AccountSession, string Origin, Guid Seat), StandaloneJoin>
        StandaloneJoins = new();
    private static bool _standaloneExiting;

    private sealed record StandaloneJoin(CoopPresenceAccess Access, Profile Profile, CoopSelection Selection,
        Guid Command, object Session)
    {
        internal readonly TaskCompletionSource<OnlineReceipt?> Receipt =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static bool StandaloneExiting => App.IsCoopClient && Volatile.Read(ref _standaloneExiting);

    internal static void BeginStandaloneExit()
    {
        if (App.IsCoopClient)
            lock (StandaloneExitGate) Volatile.Write(ref _standaloneExiting, true);
    }

    private bool AdmitStandaloneJoin(StandaloneJoin join, object session)
    {
        lock (StandaloneExitGate)
        {
            if (_standaloneExiting || !ReferenceEquals(join.Session, session) ||
                !ReferenceEquals(session, RemoteLink.CoopOwnerSession) || join.Profile.Origin != Origin ||
                !StandaloneAccountMatches(join.Profile.LocalAccountId))
                return false;
            foreach (var key in StandaloneJoins.Keys.Where(key => !ReferenceEquals(key.AccountSession, session)).ToArray())
                StandaloneJoins.Remove(key);
            StandaloneJoins[(session, join.Profile.Origin, join.Selection.Seat)] = join;
            return true;
        }
    }

    private static bool StandaloneAccountMatches(string accountId) =>
        App.Config.Accounts.SingleOrDefault() is { } account && account.Id == accountId &&
        AccountScope.UsesLocalDelivery(account) &&
        string.Equals(SessionService.BareName(account.UserName), SessionService.BareName(SessionService.CurrentUser),
            StringComparison.OrdinalIgnoreCase);

    internal static async Task<(int Settled, int Unconfirmed)> ReleaseStandaloneSeatsAsync(CancellationToken ct)
    {
        if (!StandaloneExiting || RemoteLink.CoopOwnerSession is not { } session) return default;
        StandaloneJoin[] joins;
        lock (StandaloneExitGate)
            joins = StandaloneJoins.Values.Where(join => ReferenceEquals(join.Session, session) &&
                join.Profile.Origin == Origin && StandaloneAccountMatches(join.Profile.LocalAccountId)).ToArray();
        if (joins.Length == 0) return default;

        // Hot updates can close the transport that made a request. The signed claim is
        // bound to the original account session and seat rather than that transport.
        using var transport = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(6),
            MaxResponseContentBufferSize = 600 * 1024,
        };
        var results = await Task.WhenAll(joins.Select(join => join.Access.ReleaseStandaloneSeatAsync(join, transport, ct)))
            .ConfigureAwait(false);
        return (results.Count(result => result), results.Count(result => !result));
    }

    private async Task<bool> ReleaseStandaloneSeatAsync(StandaloneJoin join, HttpClient transport, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(join.Session, RemoteLink.CoopOwnerSession) &&
            join.Profile.Origin == Origin && StandaloneAccountMatches(join.Profile.LocalAccountId);

        try
        {
            // New dispatches are already blocked. Wait briefly for a request that entered
            // the transport before the fence, then reconcile its exact command if needed.
            OnlineReceipt? confirmed = null;
            try { confirmed = await join.Receipt.Task.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
            if (!Current()) return false;
            if (confirmed?.Verdict is OnlineVerdict.Denied or OnlineVerdict.Rejected or OnlineVerdict.RoleMismatch)
                return true;

            Guid lease = confirmed is { Verdict: OnlineVerdict.LeaseConfirmed } ? confirmed.LeaseId : Guid.Empty;
            if (lease == Guid.Empty)
            {
                // A canceled or lost response is not evidence that the server rejected the write.
                for (int retry = 0; retry < 2 && Current(); retry++)
                {
                    using var status = await SendAsync(join.Profile, "status", join.Command, null, ct,
                        effectiveRole: join.Selection.Role, accountSession: join.Session, transport: transport)
                        .ConfigureAwait(false);
                    if (!Current()) return false;
                    if (status.StatusCode == HttpStatusCode.NotFound &&
                        (await status.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error == "receipt_not_found")
                    {
                        if (retry == 1) return false; // A delayed online write may still arrive.
                        await Task.Delay(TimeSpan.FromMilliseconds(350), ct).ConfigureAwait(false);
                        continue;
                    }
                    if (!status.IsSuccessStatusCode && status.StatusCode != HttpStatusCode.Gone) return false;
                    var receipt = await status.Content.ReadFromJsonAsync<Receipt>(ct).ConfigureAwait(false);
                    if (receipt == null || receipt.Room != RoomId || receipt.Seat != join.Selection.Seat ||
                        receipt.CommandId != join.Command || receipt.LeaseId == Guid.Empty || receipt.Revision <= 0)
                        return false;
                    if (status.StatusCode == HttpStatusCode.Gone) return true;
                    lease = receipt.LeaseId;
                    break;
                }
            }
            if (lease == Guid.Empty || !Current()) return false;

            var target = new CoopOnlineMember(join.Selection.Seat, "SoulLink", "alternate", IsMine: true, LeaseId: lease);
            using var reply = await SendOwnerAsync(join.Profile.Origin, "owner-offline", target, ct,
                accountSession: join.Session, transport: transport).ConfigureAwait(false);
            if (!Current()) return false;
            if (reply.IsSuccessStatusCode)
                return await reply.Content.ReadFromJsonAsync<OwnerOfflineReply>(ct).ConfigureAwait(false) ==
                    new OwnerOfflineReply(true, RoomId, join.Selection.Seat, lease);
            if (reply.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                return (await reply.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error is
                    "owned_seat_not_found" or "lease_mismatch";
            return false;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.IO.IOException or
            System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_client phase=exit_offline error={error.GetType().Name}");
            return false;
        }
    }
}
