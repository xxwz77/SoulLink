using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed record CoopAccountScore(string Account, long Score);
internal sealed record CoopGainScore(string Account, long SoloExp, long SoloMora, long CoopExp, long CoopMora)
{
    public long TotalExp => SoloExp + CoopExp;
    public long TotalMora => SoloMora + CoopMora;
}
internal sealed record CoopScoreTables(CoopAccountScore[] Bomb, CoopAccountScore[] Mama, CoopGainScore[] Gain);
internal enum CoopLeaderboardPeriod { Daily, Monthly, Total }

internal sealed partial class CoopPresenceAccess
{
    internal Task<CoopAccountScore[]> ReadScoresAsync(string board, CancellationToken ct)
        => ReadScoresAsync(board, CoopLeaderboardPeriod.Total, ct);

    internal async Task<CoopAccountScore[]> ReadScoresAsync(string board, CoopLeaderboardPeriod period, CancellationToken ct)
    {
        var rows = await ReadScoreTablesAsync(period, ct).ConfigureAwait(false);
        return board switch { "bomb" => rows.Bomb, "mama" => rows.Mama, _ => throw new System.ArgumentOutOfRangeException(nameof(board)) };
    }

    internal async Task<CoopGainScore[]> ReadGainScoresAsync(CoopLeaderboardPeriod period, CancellationToken ct)
        => (await ReadScoreTablesAsync(period, ct).ConfigureAwait(false)).Gain;

    internal async Task<CoopScoreTables> ReadScoreTablesAsync(CoopLeaderboardPeriod period, CancellationToken ct)
    {
        string origin = Origin;
        var session = RequireCoopSession();
        string query = period switch
        {
            CoopLeaderboardPeriod.Daily => "day",
            CoopLeaderboardPeriod.Monthly => "month",
            CoopLeaderboardPeriod.Total => "total",
            _ => throw new System.ArgumentOutOfRangeException(nameof(period)),
        };
        using var request = RemoteLink.CreateCoopRoomRequest(RoomId, "/leaderboards?period=" + query, HttpMethod.Get, session);
        using var reply = await _http.SendAsync(request, ct).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        var tables = await reply.Content.ReadFromJsonAsync<CoopScoreTables>(ct).ConfigureAwait(false);
        if (Origin != origin || !ReferenceEquals(RemoteLink.CoopOwnerSession, session) ||
            tables?.Bomb == null || tables.Mama == null || tables.Gain == null ||
            !tables.Bomb.All(ValidScore) || !tables.Mama.All(ValidScore) || !tables.Gain.All(ValidGain))
            throw new InvalidDataException("联机榜单返回的数据无效。");
        return tables;
    }

    private static bool ValidScore(CoopAccountScore row) => row != null && ValidAccount(row.Account) && row.Score > 0;
    private static bool ValidGain(CoopGainScore row) => row != null && ValidAccount(row.Account) &&
        row.SoloExp >= 0 && row.SoloMora >= 0 && row.CoopExp >= 0 && row.CoopMora >= 0 &&
        row.SoloExp <= long.MaxValue - row.CoopExp && row.SoloMora <= long.MaxValue - row.CoopMora &&
        (row.TotalExp > 0 || row.TotalMora > 0);
    private static bool ValidAccount(string account) => account is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(account) && !account.Any(char.IsControl);
}
