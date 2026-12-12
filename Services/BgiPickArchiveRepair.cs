using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal static class BgiPickArchiveRepair
{
    internal const int SchemaVersion = 3;
    private sealed record Correction(long Id, string Run, string? Route, string Item, string Kind);

    internal static void Upgrade(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(cmd.ExecuteScalar()) >= SchemaVersion) return;
        using var transaction = db.BeginTransaction();
        cmd.Transaction = transaction;
        if (Convert.ToInt32(cmd.ExecuteScalar()) >= SchemaVersion) return;

        var repairs = FindCorrections(cmd);
        foreach (var repair in repairs.Values)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", repair.Id);
            cmd.Parameters.AddWithValue("$kind", repair.Kind);
            cmd.CommandText = "UPDATE OR IGNORE pick_event SET kind=$kind WHERE pick_id=$id;";
            if (cmd.ExecuteNonQuery() != 0) continue;
            // A replay already projected this same line and kind. Keep its corrected detail.
            cmd.CommandText = "DELETE FROM pick_event WHERE pick_id=$id AND kind='picked';";
            cmd.ExecuteNonQuery();
        }

        foreach (var route in repairs.Values.Where(item => item.Route != null).GroupBy(item => item.Route!))
            CorrectRoute(cmd, route.Key, route);
        var runRemovals = repairs.Values.GroupBy(item => item.Run).ToDictionary(run => run.Key, run => (long)run.Count());
        CorrectSummaryOnlyRoutes(cmd, runRemovals);
        foreach (var (run, removed) in runRemovals)
            CorrectRun(cmd, run, removed);

        cmd.CommandText = $"PRAGMA user_version={SchemaVersion};";
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    private static Dictionary<long, Correction> FindCorrections(SqliteCommand cmd)
    {
        var repairs = new Dictionary<long, Correction>();
        cmd.CommandText = $"""
            SELECT p.pick_id,p.run_id,p.route_id,p.item,p.line_offset,p.chunk_offset,e.raw_id,e.raw_text
            FROM raw_event e CROSS JOIN pick_event p INDEXED BY ix_pick_ts JOIN run r ON r.run_id=p.run_id
            WHERE e.raw_truncated=0 AND instr(','||e.anchor||',',',picked,')>0
              AND instr(e.raw_text,'{BgiLogParser.NoInteraction}')>0
              AND p.ts_ms=e.ts_ms AND p.kind='picked' AND p.src_file=e.src_file AND e.account=r.account COLLATE NOCASE
              AND ((p.chunk_offset>=0 AND p.chunk_offset=e.chunk_offset AND p.line_no=e.line_no)
                   OR (p.chunk_offset<0 AND e.byte_length>0 AND p.line_no=e.byte_offset AND e.line_no=e.byte_offset));
            """;
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                long scope = reader.GetInt64(5);
                if (scope < 0 && !MatchesFileIdentity(reader.GetString(6), scope)) continue;
                foreach (var pick in BgiLogParser.ReadPickEvents(reader.GetString(7)))
                    if (!pick.IsPicked && pick.Position == reader.GetInt32(4) && pick.Item == reader.GetString(3))
                        AddCorrection(reader, pick.Kind);
            }

        cmd.CommandText = $"""
            SELECT pick_id,run_id,route_id,item FROM pick_event
            WHERE kind='picked' AND item IN ('{BgiLogParser.NoInteraction}','{BgiLogParser.NoPickTarget}');
            """;
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                AddCorrection(reader, reader.GetString(3) == BgiLogParser.NoInteraction ? "skipped" : "no_target");
        return repairs;

        void AddCorrection(SqliteDataReader reader, string kind)
        {
            long id = reader.GetInt64(0);
            repairs.TryAdd(id, new(id, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), kind));
        }
    }

    private static bool MatchesFileIdentity(string rawId, long pickScope)
    {
        var parts = rawId.Split('\u001f');
        Span<byte> prefix = stackalloc byte[8];
        return parts.Length == 5 && parts[2].Length == 32 &&
            Convert.FromHexString(parts[2].AsSpan(0, 16), prefix, out _, out _) == System.Buffers.OperationStatus.Done &&
            (BinaryPrimitives.ReadInt64LittleEndian(prefix) | long.MinValue) == pickScope;
    }

    private static void CorrectRoute(SqliteCommand cmd, string route, IEnumerable<Correction> repairs)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$route", route);
        cmd.CommandText = "SELECT pick_detail FROM route WHERE route_id=$route;";
        if (cmd.ExecuteScalar() is not string storedDetail) return;
        string detail = storedDetail;
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, int>>(storedDetail) is { } items)
            {
                foreach (var repair in repairs)
                    if (items.TryGetValue(repair.Item, out int count))
                    {
                        if (count <= 1) items.Remove(repair.Item);
                        else items[repair.Item] = count - 1;
                    }
                detail = JsonSerializer.Serialize(items);
            }
        }
        catch (JsonException) { }
        cmd.Parameters.AddWithValue("$removed", repairs.Count());
        cmd.Parameters.AddWithValue("$detail", detail);
        cmd.CommandText = """
            UPDATE route SET pick_count=MAX(0,pick_count-$removed),picked=MAX(0,picked-$removed),pick_detail=$detail,
                skipped=MAX(skipped,(SELECT COUNT(*) FROM pick_event WHERE route_id=$route AND kind='skipped')),
                no_target=MAX(no_target,(SELECT COUNT(*) FROM pick_event WHERE route_id=$route AND kind='no_target'))
            WHERE route_id=$route;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void CorrectSummaryOnlyRoutes(SqliteCommand cmd, Dictionary<string, long> runRemovals)
    {
        // Some older routes kept the item breakdown without individual pick rows.
        var rows = new List<(string Route, string Run, long Skipped, long NoTarget)>();
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$skippedItem", "$." + BgiLogParser.NoInteraction);
        cmd.Parameters.AddWithValue("$noTargetItem", "$." + BgiLogParser.NoPickTarget);
        cmd.CommandText = """
            SELECT route_id,run_id,
                CASE WHEN json_valid(pick_detail) THEN MAX(0,CAST(COALESCE(json_extract(pick_detail,$skippedItem),0) AS INTEGER)) ELSE 0 END,
                CASE WHEN json_valid(pick_detail) THEN MAX(0,CAST(COALESCE(json_extract(pick_detail,$noTargetItem),0) AS INTEGER)) ELSE 0 END
            FROM route WHERE CASE WHEN json_valid(pick_detail)
                THEN json_type(pick_detail,$skippedItem) IS NOT NULL OR json_type(pick_detail,$noTargetItem) IS NOT NULL ELSE 0 END;
            """;
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
        cmd.CommandText = """
            UPDATE route SET pick_count=MAX(0,pick_count-$skipped-$noTarget),picked=MAX(0,picked-$skipped-$noTarget),
              skipped=skipped+$skipped,no_target=no_target+$noTarget,pick_detail=json_remove(pick_detail,$skippedItem,$noTargetItem)
            WHERE route_id=$route AND json_valid(pick_detail);
            """;
        cmd.Parameters.AddWithValue("$route", "");
        cmd.Parameters.AddWithValue("$skipped", 0L);
        cmd.Parameters.AddWithValue("$noTarget", 0L);
        foreach (var row in rows)
        {
            long removed = row.Skipped + row.NoTarget;
            if (removed == 0) continue;
            cmd.Parameters["$route"].Value = row.Route;
            cmd.Parameters["$skipped"].Value = row.Skipped;
            cmd.Parameters["$noTarget"].Value = row.NoTarget;
            cmd.ExecuteNonQuery();
            runRemovals[row.Run] = runRemovals.GetValueOrDefault(row.Run) + removed;
        }
    }

    private static void CorrectRun(SqliteCommand cmd, string run, long removed)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$run", run);
        cmd.Parameters.AddWithValue("$removed", removed);
        cmd.CommandText = """
            UPDATE run SET picks=MAX(0,picks-$removed) WHERE run_id=$run;
            UPDATE bgi_ingest_progress SET open_state=json_set(open_state,'$.Run.Picks',r.picks,'$.Run.Picked',r.picks)
                FROM run r WHERE open_run_id=$run AND r.run_id=$run AND json_valid(open_state);
            UPDATE bgi_ingest_progress SET open_state=json_set(open_state,'$.Run.Route.PickCount',t.pick_count,
                '$.Run.Route.Picked',t.picked,'$.Run.Route.PickDetail',json(t.pick_detail),
                '$.Run.Route.Skipped',t.skipped,'$.Run.Route.NoTarget',t.no_target)
                FROM route t WHERE open_run_id=$run AND t.run_id=$run AND json_valid(open_state) AND json_valid(t.pick_detail)
                AND t.route_id=CASE WHEN json_valid(open_state) THEN json_extract(open_state,'$.Run.Route.RouteId') END;
            """;
        cmd.ExecuteNonQuery();
    }
}
