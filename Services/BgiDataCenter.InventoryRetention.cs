using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    internal const string DefaultInventoryRetention = "1y";
    private static readonly string[] InventoryRetentionOptions = ["7d", "30d", "6mo", "1y", "forever"];
    private const string ProtectedInventoryCategory = "抽卡资源&摩拉";
    private const string ProtectedInventoryNames = "'摩拉','原石','无主的星尘','无主的星辉','相遇之缘','纠缠之缘'";

    private readonly record struct InventoryRetentionState(string Period, long PrunedBefore, bool HasChangeLedger)
    {
        internal long NormalCutoff(DateTime now) => Math.Max(PrunedBefore, InventoryRetentionCutoff(Period, now));
    }

    private const string InventoryRetentionSchema = """
        CREATE TABLE IF NOT EXISTS inventory_retention (
            account TEXT COLLATE NOCASE NOT NULL,
            binding TEXT NOT NULL,
            profile TEXT COLLATE NOCASE NOT NULL,
            period TEXT NOT NULL,
            pruned_before INTEGER NOT NULL,
            ledger_ready INTEGER NOT NULL,
            PRIMARY KEY (account, binding, profile)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS inventory_protected_counts (
            account TEXT COLLATE NOCASE NOT NULL,
            binding TEXT NOT NULL,
            profile TEXT COLLATE NOCASE NOT NULL,
            item INTEGER NOT NULL REFERENCES inventory_items(id),
            scanned_at INTEGER NOT NULL,
            quantity INTEGER NOT NULL,
            PRIMARY KEY (account, binding, profile, item, scanned_at)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS inventory_changes (
            account TEXT COLLATE NOCASE NOT NULL,
            binding TEXT NOT NULL,
            profile TEXT COLLATE NOCASE NOT NULL,
            scanned_at INTEGER NOT NULL,
            item INTEGER NOT NULL REFERENCES inventory_items(id),
            quantity_change INTEGER NOT NULL,
            PRIMARY KEY (account, binding, profile, scanned_at, item)
        ) WITHOUT ROWID;
        """;

    private static long InventoryRetentionCutoff(string period, DateTime now) => period switch
    {
        "7d" => now.AddDays(-7).Ticks,
        "30d" => now.AddDays(-30).Ticks,
        "6mo" => now.AddMonths(-6).Ticks,
        "forever" => 0,
        _ => now.AddYears(-1).Ticks
    };

    private static InventoryRetentionState ReadInventoryRetention(SqliteConnection db, SqliteTransaction? tx,
        string account, string binding, string profile)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT period,pruned_before,ledger_ready FROM inventory_retention
            WHERE account=$account AND binding=$binding AND profile=$profile;
            """;
        SetInventoryScope(cmd, account, binding, profile);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetInt64(1), reader.GetBoolean(2))
            : new(DefaultInventoryRetention, 0, false);
    }

    private static InventoryRetentionState ReadInventoryRetention(string account, string root, string profile)
    {
        lock (InventoryHistoryGate)
        {
            if (!File.Exists(InventoryHistoryPath)) return new(DefaultInventoryRetention, 0, false);
            using var db = OpenInventoryHistory();
            return ReadInventoryRetention(db, null, account, InventoryBinding(root), profile);
        }
    }

    private static long LatestInventoryScanAt(SqliteConnection db, SqliteTransaction tx, string account,
        string binding, string profile)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        SetInventoryScope(cmd, account, binding, profile);
        cmd.CommandText = """
            SELECT MAX(scanned_at) FROM inventory_scans
            WHERE account=$account AND binding=$binding AND profile=$profile;
            """;
        return cmd.ExecuteScalar() is long latest ? latest : 0;
    }

    internal static async Task<string> SetInventoryRetentionAsync(string user, string profile, string period, bool confirmed)
    {
        int rank = Array.IndexOf(InventoryRetentionOptions, period);
        if (rank < 0 || !ValidInventoryToken(profile, 255))
            throw new InventoryFault(400, "背包保留期限或扫描档案无效");
        var (account, root) = FindInventoryRoot(user);
        var folders = await ReadInventorySnapshotAsync(account, root).ConfigureAwait(false);
        RequireCurrentInventoryRoot(account, root);
        if (folders.FirstOrDefault(folder => string.Equals(folder.Profile.Id, profile, StringComparison.OrdinalIgnoreCase)) is not { } selected)
            throw new InventoryFault(404, "未找到此扫描目录");

        lock (InventoryHistoryGate)
        {
            RequireCurrentInventoryRoot(account, root);
            using var db = OpenInventoryHistory();
            using var tx = db.BeginTransaction();
            string binding = InventoryBinding(root);
            var state = ReadInventoryRetention(db, tx, account, binding, selected.Profile.Id);
            if (!confirmed && rank < Array.IndexOf(InventoryRetentionOptions, state.Period))
                throw new InventoryFault(409, "缩短历史保留期限前须确认清理");
            UpdateInventoryChangeLedger(db, tx, account, binding, selected.Profile.Id, state, []);
            ApplyInventoryRetention(db, tx, account, binding, selected.Profile.Id, state with { Period = period }, DateTime.Now);
            tx.Commit();
        }
        return period;
    }

    private static void UpdateInventoryChangeLedger(SqliteConnection db, SqliteTransaction tx, string account,
        string binding, string profile, InventoryRetentionState state, IReadOnlyCollection<long> changed)
    {
        if (state.HasChangeLedger && changed.Count == 0) return;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        SetInventoryScope(cmd, account, binding, profile);
        var from = cmd.Parameters.Add("$from", SqliteType.Integer);
        var through = cmd.Parameters.Add("$through", SqliteType.Integer);
        cmd.CommandText = """
            DELETE FROM inventory_changes
            WHERE account=$account AND binding=$binding AND profile=$profile
                AND scanned_at BETWEEN $from AND COALESCE((
                    SELECT MIN(scanned_at) FROM inventory_scans
                    WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at > $through
                ),$through)
                AND scanned_at > (
                    SELECT MIN(scanned_at) FROM inventory_scans
                    WHERE account=$account AND binding=$binding AND profile=$profile
                );
            WITH scans AS (
                SELECT id,scanned_at,LAG(id) OVER (ORDER BY scanned_at) AS previous
                FROM inventory_scans WHERE account=$account AND binding=$binding AND profile=$profile
            )
            INSERT INTO inventory_changes(account,binding,profile,scanned_at,item,quantity_change)
            SELECT $account,$binding,$profile,s.scanned_at,c.item,c.quantity-p.quantity
            FROM scans s JOIN inventory_counts c ON c.scan=s.id
            JOIN inventory_counts p ON p.scan=s.previous AND p.item=c.item
            WHERE c.quantity != p.quantity AND s.scanned_at BETWEEN $from AND COALESCE((
                SELECT MIN(scanned_at) FROM inventory_scans
                WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at > $through
            ),$through);
            """;
        from.Value = state.HasChangeLedger ? changed.Min() : 0;
        through.Value = state.HasChangeLedger ? changed.Max() : long.MaxValue;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyInventoryRetention(SqliteConnection db, SqliteTransaction tx, string account,
        string binding, string profile, InventoryRetentionState state, DateTime now)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        SetInventoryScope(cmd, account, binding, profile);
        cmd.Parameters.AddWithValue("$period", state.Period);
        cmd.Parameters.AddWithValue("$cutoff", state.NormalCutoff(now));
        cmd.CommandText = $$"""
            DELETE FROM inventory_protected_counts
            WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at < $cutoff
                AND EXISTS (SELECT 1 FROM inventory_scans s
                            WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile
                                AND s.scanned_at=inventory_protected_counts.scanned_at
                                AND NOT EXISTS (SELECT 1 FROM inventory_counts c WHERE c.scan=s.id
                                    AND c.item=inventory_protected_counts.item));

            INSERT INTO inventory_protected_counts(account,binding,profile,item,scanned_at,quantity)
            SELECT s.account,s.binding,s.profile,c.item,s.scanned_at,c.quantity
            FROM inventory_scans s JOIN inventory_counts c ON c.scan=s.id JOIN inventory_items i ON i.id=c.item
            WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile AND s.scanned_at < $cutoff
                AND (i.category='{{ProtectedInventoryCategory}}' OR i.name IN ({{ProtectedInventoryNames}}))
            ON CONFLICT(account,binding,profile,item,scanned_at) DO UPDATE SET quantity=excluded.quantity
                WHERE quantity != excluded.quantity;

            DELETE FROM inventory_scans
            WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at < $cutoff
              AND scanned_at < (SELECT MAX(scanned_at) FROM inventory_scans
                               WHERE account=$account AND binding=$binding AND profile=$profile);

            INSERT INTO inventory_retention(account,binding,profile,period,pruned_before,ledger_ready)
            VALUES($account,$binding,$profile,$period,$cutoff,1)
            ON CONFLICT(account,binding,profile) DO UPDATE SET period=excluded.period,
                pruned_before=excluded.pruned_before, ledger_ready=1;
            """;
        cmd.ExecuteNonQuery();
    }
}
