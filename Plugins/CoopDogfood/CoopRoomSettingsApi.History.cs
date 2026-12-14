using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    internal sealed record Ride(string? Team, long StartedAt, long EndedAt, string? State, string? Reason,
        int FailedRound, int FailedSeat, RideWorld[]? Worlds, RideIncident[]? Incidents);

    internal sealed record RideWorld(int Round, string? Host, RideItem[]? Items);
    internal sealed record RideItem(string? Name, int Count);
    internal sealed record RideIncident(int Round, int Seat, string? Reason);

    internal async Task<Ride[]> ReadPotHistoryAsync(object session, string uid, CancellationToken ct)
    {
        if (uid.Length is not (9 or 10) || uid[0] == '0' || !uid.All(char.IsAsciiDigit))
            throw new ArgumentException("游戏 UID 无效。", nameof(uid));
        var result = await SendPotAsync(session, new { version = 2, op = "history", uid }, ct).ConfigureAwait(false);
        return result is { State: "history", Rides: { } rides }
            ? rides : throw new InvalidDataException("未收到联机盗罐发车记录。");
    }
}
