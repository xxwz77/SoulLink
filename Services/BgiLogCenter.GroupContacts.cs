using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class BgiLogCenter
{
    private sealed record CalendarRuns(DateTime Day, long RefreshAt, Task<IReadOnlyList<RunRecord>?> Rows);
    private static readonly Dictionary<string, CalendarRuns> ContactRuns = new(StringComparer.OrdinalIgnoreCase);

    internal static Task<IReadOnlyList<RunRecord>?> ReadCalendarRunsAsync(string recordAccount, DateTime day)
    {
        lock (ContactRuns)
        {
            long now = Environment.TickCount64;
            if (ContactRuns.TryGetValue(recordAccount, out var cached) && cached.Day == day.Date &&
                (!cached.Rows.IsCompleted || now < cached.RefreshAt))
                return cached.Rows;
            var rows = RunRecordStore.QueryCalendarRunsAsync(recordAccount, day);
            if (ContactRuns.Count >= 128) ContactRuns.Clear();
            ContactRuns[recordAccount] = new(day.Date, now + 5_000, rows);
            return rows;
        }
    }

    internal static async Task<ScriptGroupRun?> ReadContactGroupAsync(AccountState state, string name, DateTime now)
    {
        string accountId = state.AccountId, user = state.UserName, recordAccount = state.RunRecordAccount;
        var rows = await ReadCalendarRunsAsync(recordAccount, now.Date).ConfigureAwait(false);
        if (!state.Bound || accountId != state.AccountId || user != state.UserName || recordAccount != state.RunRecordAccount)
            return null;
        var snapshot = Snapshot(accountId);
        if (snapshot != null && (snapshot.LanSource != state.LanLogSource ||
            !string.Equals(snapshot.UserName, user, StringComparison.OrdinalIgnoreCase)))
            return null;
        bool sourceCaughtUp = snapshot is { Bound: true, Error.Length: 0, LogFile.Length: > 0 } &&
            snapshot.Cursor >= snapshot.FileLength && snapshot.LastWrite.Date == now.Date;
        string currentGroup = state.BgiRunning ? snapshot?.CurrentGroup ?? state.CurrentGroup : "";
        return ResolveContactGroup(name, now, snapshot?.Groups ?? state.Groups, rows, currentGroup, sourceCaughtUp);
    }

    internal static ScriptGroupRun? ResolveContactGroup(string name, DateTime now,
        IReadOnlyList<ScriptGroupRun> liveGroups, IReadOnlyList<RunRecord>? recorded, string currentGroup, bool sourceCaughtUp)
    {
        bool SameGroup(string value) => string.Equals(value, name, StringComparison.OrdinalIgnoreCase);
        var live = liveGroups.FirstOrDefault(group => SameGroup(group.Name) &&
            (group.StartedAt.Date == now.Date || group.EndedAt.Date == now.Date ||
             group.State == ScriptGroupState.Running && SameGroup(currentGroup)));
        var row = recorded?.FirstOrDefault(run => SameGroup(run.GroupName));
        var saved = row == null ? null : ToTrackedGroup(row);
        var latest = saved ?? live;
        if (live != null && saved != null)
        {
            // The tracker and SQLite can timestamp the same log line a few milliseconds apart.
            long liveStart = live.StartedAt.Ticks / TimeSpan.TicksPerSecond;
            long savedStart = saved.StartedAt.Ticks / TimeSpan.TicksPerSecond;
            if (live.StartedAt == DateTime.MinValue ? live.EndedAt >= saved.StartedAt
                : liveStart > savedStart || liveStart == savedStart && saved.State == ScriptGroupState.Running)
                latest = live;
        }
        if (SameGroup(currentGroup) && live == null && latest?.State != ScriptGroupState.Running)
            return null;
        if (latest?.State == ScriptGroupState.Running && !SameGroup(currentGroup))
            return null;
        return latest ?? (recorded != null && sourceCaughtUp ? new ScriptGroupRun { Name = name } : null);
    }
}
