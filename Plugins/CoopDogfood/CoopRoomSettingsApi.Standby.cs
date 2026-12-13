using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    internal sealed record StandbyOrder(string State, int Retry, Guid Seat, Guid Lease, Guid Command);

    internal async Task<StandbyOrder> StandbyAsync(object owner, Guid seat, int minutes, Guid? lease, CancellationToken ct)
    {
        RequireCurrentSession(owner);
        using var request = Request(owner, RoomPath + "/standby", HttpMethod.Post);
        string id = seat.ToString("N");
        request.Content = lease.HasValue
            ? JsonContent.Create(new { seat = id, minutes, lease = lease.Value.ToString("N") })
            : JsonContent.Create(new { seat = id, minutes });
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<StandbyOrder>(ct).ConfigureAwait(false);
        RequireCurrentSession(owner);
        if (reply is { State: "skip" or "wait" }) return reply;
        if (reply == null || reply.State != (lease.HasValue ? "close" : "due") ||
            reply.Seat != seat || reply.Command == Guid.Empty || reply.Lease == Guid.Empty ||
            lease.HasValue && lease.Value != reply.Lease) throw new InvalidDataException("待机回执无效。");
        return reply;
    }
}
