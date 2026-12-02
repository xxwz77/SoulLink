using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

// Rebuild only named tracking executions whose start and finish survived in the same archived run.
internal static class BgiRouteArchiveRepair
{
    private sealed record Run(string Id, string Account, string File, string Day, long Start, long End);
    private sealed record Execution(string Name, long Start, long Tracking, long End);

    internal static void Upgrade(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(cmd.ExecuteScalar()) >= 2) return;
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        if (Convert.ToInt32(cmd.ExecuteScalar()) >= 2) return;
        cmd.CommandText = @"SELECT run_id,account,src_file_start,start_day,start_at_ms,end_at_ms FROM run
            WHERE end_at_ms > start_at_ms AND src_file_start<>'' AND start_day<>''
              AND (src_file_end='' OR src_file_end=src_file_start)";
        var runs = new List<Run>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) runs.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5)));

        foreach (var run in runs)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$run", run.Id);
            cmd.Parameters.AddWithValue("$account", run.Account);
            cmd.Parameters.AddWithValue("$file", run.File);
            cmd.Parameters.AddWithValue("$day", run.Day);
            cmd.Parameters.AddWithValue("$lo", run.Start);
            cmd.Parameters.AddWithValue("$hi", run.End);
            foreach (var execution in ReadClosedExecutions(cmd)) Restore(cmd, run, execution);
        }
        cmd.CommandText = "PRAGMA user_version=2";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static List<Execution> ReadClosedExecutions(SqliteCommand cmd)
    {
        cmd.CommandText = @"SELECT ts_ms,raw_text,anchor FROM raw_event WHERE account=$account AND src_file=$file
            AND source_day=$day AND ts_ms BETWEEN $lo AND $hi AND raw_truncated=0
            AND (anchor IN ('route_start','map_tracking','script_end','route_index','route_abandoned','script_start',
                     'run_fail','run_cancel','run_finish','run_interrupt_request') OR anchor LIKE '%,%')
            ORDER BY ts_ms,chunk_offset,line_offset,raw_id";
        var result = new List<Execution>();
        string? name = null;
        long start = 0;
        long? tracking = null;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string body = BgiLogParser.Body(reader.GetString(1));
            long at = reader.GetInt64(0);
            var loop = BgiLogParser.RouteLoopEnter.Match(body);
            var map = BgiLogParser.MapTrackingStart.Match(body);
            if (loop.Success || map.Success)
            {
                string next = (loop.Success ? loop : map).Groups["name"].Value.Trim();
                if (loop.Success || !string.Equals(name, next, StringComparison.OrdinalIgnoreCase) ||
                    (tracking.HasValue && tracking.Value != at))
                {
                    name = next.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? next : null;
                    start = at;
                    tracking = null;
                }
                if (map.Success) tracking = at;
                continue;
            }
            if (name == null) continue;
            string anchor = reader.GetString(2);
            if (anchor.StartsWith("run_", StringComparison.Ordinal) || anchor == "script_start" || BgiLogParser.RouteAbandoned.IsMatch(body))
            {
                name = null;
                continue;
            }
            var end = BgiLogParser.ScriptEndPlain.Match(body);
            if (!end.Success) end = BgiLogParser.RouteIndexDone.Match(body);
            if (!end.Success) continue;
            if (tracking.HasValue && at > tracking && BgiLogParser.IsNamedOutcome(end, name))
                result.Add(new(name, start, tracking.Value, at));
            name = null;
        }
        return result;
    }

    private static void Restore(SqliteCommand cmd, Run run, Execution execution)
    {
        cmd.Parameters["$lo"].Value = execution.Start;
        cmd.Parameters["$hi"].Value = execution.End;
        cmd.Parameters.AddWithValue("$tracking", execution.Tracking);
        cmd.Parameters.AddWithValue("$name", execution.Name);
        cmd.CommandText = @"SELECT route_id,end_at_ms FROM route WHERE run_id=$run AND kind='route'
            AND name=$name COLLATE NOCASE AND start_at_ms IN ($lo,$tracking)";
        string? existing = null;
        bool handled = false;
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                handled |= existing != null || !r.IsDBNull(1);
                existing = r.GetString(0);
            }
        if (!handled)
        {
            cmd.Parameters.AddWithValue("$id", existing ?? RunRecordStore.MakeRouteId(run.Id, "route", execution.Name, execution.Start));
            // Preserve existing pick counters and IDs. Conflicting executions cannot be reconstructed uniquely.
            const string unique = @"NOT EXISTS(SELECT 1 FROM route t WHERE t.run_id=$run AND t.kind='route' AND t.route_id<>$id
                AND t.start_at_ms<$hi AND (t.end_at_ms>$lo OR (t.end_at_ms IS NULL AND t.start_at_ms>=$lo)))
                AND NOT EXISTS(SELECT 1 FROM run r WHERE r.account=$account AND r.run_id<>$run AND r.src_file_start=$file
                AND r.start_at_ms<$hi AND (r.end_at_ms>$lo OR r.end_at_ms IS NULL))";
            cmd.CommandText = existing != null
                ? @"UPDATE route SET end_at_ms=$hi,dur_ms=$hi-start_at_ms,state='Finished'
                    WHERE route_id=$id AND state='Running' AND end_at_ms IS NULL AND " + unique
                : @"INSERT OR IGNORE INTO route(route_id,run_id,kind,name,start_at_ms,end_at_ms,dur_ms,state,src_file,parent_route_id)
                    SELECT $id,$run,'route',$name,$lo,$hi,$hi-$lo,'Finished',$file,
                    (SELECT CASE WHEN COUNT(*)=1 THEN MIN(route_id) END FROM route WHERE run_id=$run AND kind='script'
                       AND start_at_ms<=$lo AND end_at_ms>=$hi) WHERE " + unique;
            cmd.ExecuteNonQuery();
            cmd.Parameters.RemoveAt("$id");
        }
        cmd.Parameters.RemoveAt("$name");
        cmd.Parameters.RemoveAt("$tracking");
    }
}
