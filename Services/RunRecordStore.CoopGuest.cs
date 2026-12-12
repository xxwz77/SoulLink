using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class RunRecordStore
{
    internal const string PositionedGuestDetail = "占位成功，按狗粮排程关闭 BetterGI，正常结束";
    internal const string InferredLogGap = "跨天时间断档，未正常结束";

    internal static async Task<int> RecoverPositionedGuestsAsync(IReadOnlyDictionary<string, string> accounts,
        string logRoot, CancellationToken ct = default)
    {
        if (accounts.Count == 0) return 0;
        var candidates = await Core.Value.EnqueueQuery(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = RunColumns + """
                 WHERE start_at_ms >= $from AND state IN ('Running','Interrupted')
                   AND EXISTS (SELECT 1 FROM route t WHERE t.run_id=run.run_id AND t.kind='script'
                       AND t.name='AAA狗粮联机团购');
                """;
            Add(cmd, "$from", new DateTimeOffset(DateTime.Today.AddDays(-6)).ToUnixTimeMilliseconds());
            return ReadRunList(cmd);
        }, new List<RunRecord>(), ct).ConfigureAwait(false);
        var ids = accounts.Where(pair => candidates.Any(row => row.Account == pair.Value))
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return 0;
        int repaired = 0;
        foreach (var receipt in CoopModuleActivity.ReadGuestStops(logRoot, ids, ct))
        {
            ct.ThrowIfCancellationRequested();
            long start = receipt.Dispatch.ToUnixTimeMilliseconds(), end = receipt.ClosedAt.ToUnixTimeMilliseconds();
            var matches = candidates.Where(r => r.Account == accounts[receipt.AccountId] &&
                r.StartAtMs >= start && r.StartAtMs <= Math.Min(end, start + 120_000)).Take(2).ToArray();
            if (matches.Length != 1) continue;
            var row = matches[0];
            // Prior versions did not log when the stop hotkey was sent. Restrict any correction
            // of an explicit hotkey interruption to the guard's short shutdown interval.
            var requested = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(row.StartAtMs, end - 15_000));
            if (await CompletePositionedGuestAsync(row.Account, row.GroupName, row.StartAtMs, requested,
                receipt.ClosedAt, receipt.Dispatch).ConfigureAwait(false)) repaired++;
        }
        return repaired;
    }

    // The live caller has a matching guest seat receipt and confirmed exit of the verified
    // process. On recovery require both the archived dispatch/exit pair and native BGI evidence.
    internal static Task<bool> CompletePositionedGuestAsync(string account, string group, long started,
        DateTimeOffset requestedAt, DateTimeOffset closedAt, DateTimeOffset? archivedDispatch = null)
    {
        long end = closedAt.ToUnixTimeMilliseconds();
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(group) || started <= 0 ||
            started > requestedAt.ToUnixTimeMilliseconds() || requestedAt > closedAt) return Task.FromResult(false);
        string id = MakeRunId(account, group, started);
        return Core.Value.EnqueueQuery(db =>
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.CommandText = RunItemColumns + """
                 WHERE run_id=$id AND account=$account AND group_name=$group AND start_at_ms=$start
                   AND NOT EXISTS (SELECT 1 FROM run other WHERE other.account=$account AND other.run_id<>$id
                        AND other.start_at_ms BETWEEN $start AND $end);
                """;
            Add(cmd, "$id", id);
            Add(cmd, "$account", account);
            Add(cmd, "$group", group);
            Add(cmd, "$start", started);
            Add(cmd, "$end", end);
            RunRecord row;
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) return false;
                row = ReadRun(reader);
            }
            bool interruptedByPolicy = row.State == "Interrupted" &&
                row.Detail.StartsWith(BgiLogParser.HotkeyInterruption, StringComparison.Ordinal) &&
                row.EndAtMs >= requestedAt.ToUnixTimeMilliseconds() - 1000 && row.EndAtMs <= end + 1000;
            bool inferredBoundary = archivedDispatch.HasValue && row.State == "Interrupted" &&
                (row.Detail == InferredLogGap && row.EndAtMs >= started && row.EndAtMs <= end ||
                 row.Detail.StartsWith("同组重跑未收尾", StringComparison.Ordinal) ||
                 row.Detail.StartsWith("日志无结束锚点（推断边界", StringComparison.Ordinal) ||
                 row.Detail.StartsWith("进程重启时该组所属日志已轮转", StringComparison.Ordinal));
            if (!(row.State == "Running" && row.EndAtMs == null) && !interruptedByPolicy && !inferredBoundary)
                return false;
            if (archivedDispatch is { } dispatch && !BgiLogParser.WasPositionedGuest(
                ReadSeatEvents(db, account, dispatch, closedAt), dispatch.ToUnixTimeMilliseconds(), group, started))
                return false;

            cmd.CommandText = "SELECT open_state FROM bgi_ingest_progress WHERE open_run_id=$id LIMIT 1;";
            string checkpoint = cmd.ExecuteScalar() as string ?? "";
            var batch = row.EndAtMs == null ? RunRecordCollector.CaptureGuestCompletion(row, end,
                PositionedGuestDetail, checkpoint, archivedDispatch.HasValue) : null;
            var notifications = new List<Action>();
            _ingestAfterCommit = notifications;
            try
            {
                if (batch != null)
                {
                    foreach (var write in batch.Writes) write(db);
                }
                else
                {
                    // Legacy rows have no durable window. Keep every recorded total and route outcome.
                    cmd.CommandText = """
                        UPDATE run SET state='Finished',detail=$detail,end_at_ms=$end,dur_ms=$end-start_at_ms,
                            end_day=$day,src_file_end=src_file_start,is_cross_day=(start_day<>$day)
                        WHERE run_id=$id;
                        """;
                    Add(cmd, "$detail", PositionedGuestDetail);
                    Add(cmd, "$day", DayOf(end));
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText = """
                    UPDATE route SET state='Interrupted',end_at_ms=$end,dur_ms=$end-start_at_ms,
                        outcome_detail='配置组已结束，路线缺少结束日志'
                    WHERE run_id=$id AND state='Running' AND end_at_ms IS NULL AND start_at_ms<=$end;
                    UPDATE bgi_ingest_progress SET open_run_id='',open_state='' WHERE open_run_id=$id;
                    """;
                cmd.ExecuteNonQuery();
                tx.Commit();
            }
            finally { _ingestAfterCommit = null; }
            RunRecordCollector.ForgetGuestCompletion(account, id);
            foreach (var notify in notifications)
                try { notify(); } catch { }
            return true;
        }, false, default);
    }
}
