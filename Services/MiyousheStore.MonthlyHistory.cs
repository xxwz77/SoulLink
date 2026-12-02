using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal sealed record MiyousheMonthlyIncome(string Month, long? Primogems, long? Mora);

internal sealed partial class MiyousheStore
{
    internal const int LedgerAvailableMonths = 3;

    private sealed record MonthlySnapshot(DateTime Month, long? Primogems, long? Mora, long? LastPrimogems,
        long? LastMora, string RawJson, long FetchedAtMs);

    internal Task<IReadOnlyList<MiyousheMonthlyIncome>?> QueryMonthlyHistoryAsync(string account, string uid,
        CancellationToken ct = default)
        => RunAsync<IReadOnlyList<MiyousheMonthlyIncome>?>(db =>
        {
            var snapshots = ReadMonthlySnapshots(db, account, uid);
            var months = new SortedSet<DateTime>(snapshots.Keys);
            foreach (var snapshot in snapshots.Values)
            {
                if (snapshot.LastPrimogems != null || snapshot.LastMora != null)
                    months.Add(snapshot.Month.AddMonths(-1));
            }
            return months.Select(month => ResolveMonthlyIncome(month, snapshots))
                .Where(income => income.Primogems.HasValue || income.Mora.HasValue).ToArray();
        }, null, ct);

    internal Task<IReadOnlySet<DateTime>?> QuerySettledMonthsAsync(string account, string uid, DateTime month,
        CancellationToken ct)
        => RunAsync<IReadOnlySet<DateTime>?>(db =>
        {
            var settled = new HashSet<DateTime>();
            var snapshots = ReadMonthlySnapshots(db, account, uid, month.AddMonths(1 - LedgerAvailableMonths), month);
            for (int offset = 1; offset < LedgerAvailableMonths; offset++)
            {
                var previous = month.AddMonths(-offset);
                var comparison = snapshots.GetValueOrDefault(previous.AddMonths(1));
                var direct = snapshots.GetValueOrDefault(previous);
                if (comparison is { LastPrimogems: not null, LastMora: not null } ||
                    (direct != null && HasSettledTotals(direct, comparison)))
                    settled.Add(previous);
            }
            return settled;
        }, null, ct);

    private static Dictionary<DateTime, MonthlySnapshot> ReadMonthlySnapshots(SqliteConnection db, string account,
        string uid, DateTime? first = null, DateTime? last = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT year_month,current_primogems,current_mora,last_primogems,last_mora,raw_json,fetched_at_ms
            FROM my_ledger_month
            WHERE account=$account COLLATE NOCASE AND game_uid=$uid AND source='ys_ledger/monthInfo'
              AND year_month BETWEEN $first AND $last
            ORDER BY fetched_at_ms DESC;
            """;
        Add(cmd, "$account", account);
        Add(cmd, "$uid", uid);
        Add(cmd, "$first", first.HasValue ? MonthKey(first.Value) : "0001-02");
        Add(cmd, "$last", last.HasValue ? MonthKey(last.Value) : "9999-11");
        var snapshots = new Dictionary<DateTime, MonthlySnapshot>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!DateTime.TryParseExact(reader.GetString(0), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var month)) continue;
            snapshots.TryAdd(month, new(month, OptLong(reader, 1), OptLong(reader, 2), OptLong(reader, 3),
                OptLong(reader, 4), reader.GetString(5), reader.GetInt64(6)));
        }
        return snapshots;
    }

    private static MiyousheMonthlyIncome ResolveMonthlyIncome(DateTime month,
        Dictionary<DateTime, MonthlySnapshot> snapshots)
    {
        var direct = snapshots.GetValueOrDefault(month);
        var comparison = snapshots.GetValueOrDefault(month.AddMonths(1));
        // The comparison is already a closed-month total. The direct snapshot may precede the end of that month.
        return new(MonthKey(month), comparison?.LastPrimogems ?? direct?.Primogems, comparison?.LastMora ?? direct?.Mora);
    }

    private static bool HasSettledTotals(MonthlySnapshot snapshot, MonthlySnapshot? comparison)
    {
        long closedAtMs = new DateTimeOffset(snapshot.Month.AddMonths(1), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        if (snapshot.FetchedAtMs < closedAtMs) return false;
        try
        {
            // The structured columns retain earlier amounts when a response omits a field. Check the
            // last response itself before treating those retained, in-month amounts as finalized.
            using var raw = JsonDocument.Parse(snapshot.RawJson);
            return raw.RootElement.ValueKind == JsonValueKind.Object &&
                (comparison?.LastPrimogems != null || MiyousheClient.Long(raw.RootElement, "current_primogems") != null) &&
                (comparison?.LastMora != null || MiyousheClient.Long(raw.RootElement, "current_mora") != null);
        }
        catch (JsonException) { return false; }
    }

    private static string MonthKey(DateTime month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
