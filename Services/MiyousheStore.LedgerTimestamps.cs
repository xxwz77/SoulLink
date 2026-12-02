using System;
using System.Collections.Generic;
using System.Globalization;

namespace SoulLink.Services;

internal sealed partial class MiyousheStore
{
    private static string LedgerDate(DateTimeOffset time)
        => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void MigrateLedgerReceiptTimes()
    {
        const int receiptTimeVersion = 6;
        var db = _db!;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) >= receiptTimeVersion) return;

        bool hasClass = HasTable("my_mora_class");
        bool hasSummary = HasTable("my_mora_summary");
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT id,year_month,time_text,ts_ms,fetched_date
            FROM my_ledger_entry WHERE source='ys_ledger/monthDetail' AND time_text<>'';";
        var fixes = new List<(long Id, long Time, string Date, bool TimeChanged)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                int? year = DateTime.TryParseExact(reader.GetString(1), "yyyy-MM", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var month) ? month.Year : null;
                if (MiyousheClient.ParseLedgerTime(reader.GetString(2), year) is not DateTimeOffset time)
                    continue;
                long corrected = time.ToUnixTimeMilliseconds();
                string date = LedgerDate(time);
                bool timeChanged = reader.IsDBNull(3) || reader.GetInt64(3) != corrected;
                if (timeChanged || reader.GetString(4) != date)
                    fixes.Add((reader.GetInt64(0), corrected, date, timeChanged));
            }
        }

        if (fixes.Count > 0)
        {
            cmd.CommandText = @"CREATE TEMP TABLE my_ledger_time_fix(
                id INTEGER PRIMARY KEY,ts_ms INTEGER NOT NULL,diary_date TEXT NOT NULL,time_changed INTEGER NOT NULL);";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO my_ledger_time_fix VALUES($id,$ts,$date,$changed);";
            var id = cmd.Parameters.AddWithValue("$id", 0L);
            var ts = cmd.Parameters.AddWithValue("$ts", 0L);
            var date = cmd.Parameters.AddWithValue("$date", "");
            var changed = cmd.Parameters.AddWithValue("$changed", false);
            foreach (var fix in fixes)
            {
                id.Value = fix.Id;
                ts.Value = fix.Time;
                date.Value = fix.Date;
                changed.Value = fix.TimeChanged;
                cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();

            // Keep raw JSON, timestamps as received, row IDs, and official snapshots.
            cmd.CommandText = @"DELETE FROM my_mora_route_income WHERE entry_rowid IN
                    (SELECT id FROM my_ledger_time_fix WHERE time_changed);
                DELETE FROM my_ledger_day AS daily WHERE daily.source='ys_ledger/monthDetail' AND EXISTS(
                    SELECT 1 FROM my_ledger_time_fix AS fix JOIN my_ledger_entry AS entry ON entry.id=fix.id
                    WHERE entry.account=daily.account AND entry.game_uid=daily.game_uid
                      AND daily.day IN (entry.fetched_date,fix.diary_date,date(entry.ts_ms/1000,'unixepoch','+8 hours')));
                UPDATE my_ledger_entry AS entry SET ts_ms=fix.ts_ms,fetched_date=fix.diary_date
                    FROM my_ledger_time_fix AS fix WHERE entry.id=fix.id;
                CREATE TEMP VIEW my_ledger_invalid_cursors AS
                    SELECT cursor.rowid AS cursor_id,cursor.generation FROM my_ledger_cursor AS cursor WHERE EXISTS(
                        SELECT 1 FROM my_ledger_time_fix AS fix JOIN my_ledger_entry AS entry ON entry.id=fix.id
                        WHERE fix.time_changed AND entry.account=cursor.account AND entry.game_uid=cursor.game_uid
                          AND entry.region=cursor.region AND entry.year_month=cursor.year_month AND entry.kind=cursor.kind);
                DELETE FROM my_ledger_stage WHERE generation IN (SELECT generation FROM my_ledger_invalid_cursors WHERE generation<>'');
                DELETE FROM my_ledger_cursor WHERE rowid IN (SELECT cursor_id FROM my_ledger_invalid_cursors);
                DROP VIEW my_ledger_invalid_cursors;";
            if (hasClass)
                cmd.CommandText += "DELETE FROM my_mora_class WHERE entry_rowid IN (SELECT id FROM my_ledger_time_fix WHERE time_changed);";
            if (hasSummary)
                cmd.CommandText += @"DELETE FROM my_mora_summary AS summary WHERE EXISTS(
                    SELECT 1 FROM my_ledger_time_fix AS fix JOIN my_ledger_entry AS entry ON entry.id=fix.id
                    WHERE fix.time_changed AND entry.kind=2 AND entry.account=summary.account AND entry.game_uid=summary.game_uid);";
            cmd.CommandText += "DROP TABLE my_ledger_time_fix;";
            cmd.ExecuteNonQuery();
        }

        cmd.CommandText = $"PRAGMA user_version={receiptTimeVersion};";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
}
