using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services;

public static partial class BgiLogCenter
{
    internal sealed record CurrentGroupLog(string Name, DateTime StartedAt, string? RunId)
    {
        internal string State { get; init; } = "Running";
        internal bool RuntimeConfirmed { get; init; }

        // A saved interruption may be superseded by live evidence for this run only.
        // An unknown start and a matching name alone cannot identify an earlier run.
        internal bool MatchesActiveRecord(RunRecord run) => IsRecord(run) &&
            (run.State == "Running" || (run.State == "Interrupted" && !run.DaySplit && RuntimeConfirmed &&
                (RunId != null || new DateTimeOffset(StartedAt).ToUnixTimeMilliseconds() == run.StartAtMs)));

        internal RunRecord ForDisplay(RunRecord run) => run.State == "Interrupted" && MatchesActiveRecord(run)
            ? run with { State = "Running", EndAtMs = null, DurMs = 0, Detail = "" }
            : run;

        internal bool IsRecord(RunRecord run) => RunId != null ? run.RunId == RunId :
            StartedAt != DateTime.MinValue && string.Equals(Name, run.GroupName, StringComparison.OrdinalIgnoreCase) &&
            new DateTimeOffset(StartedAt).ToUnixTimeSeconds() == run.StartAtMs / 1000;
    }

    internal sealed record GroupLogTail(BgiLogSnapshot Snapshot, IReadOnlyList<BgiLogLine> Lines);

    // Route position is a display hint, never a completion or execution signal.
    // Only read snapshots already published for the visible account. No log scan or IPC here.
    internal static (int Current, int Total, string Detail)? OverviewProgressFor(
        AccountState? state, BgiRuntimeStatus.Snapshot? runtime, string group)
    {
        if (state is not { Bound: true, BgiRunning: true, BgiPid: > 0 } ||
            runtime is { Running: false } or { ExecutionStopRequested: true }) return null;

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var target = state.RuntimeTarget;
        if (runtime != null && (runtime.ProcessId != state.BgiPid || runtime.SessionId != state.SessionId ||
            target == null || target.ProcessStartTicksUtc != runtime.ProcessStartTicksUtc ||
            target.ProcessId != runtime.ProcessId || target.SessionId != runtime.SessionId ||
            !string.Equals(target.ExePath, state.BgiPath, comparison) ||
            (runtime.CurrentGroup is { } liveGroup && !string.Equals(liveGroup, group, comparison))))
            return null;

        // The live endpoint can advance before a file chunk arrives, or be the only source.
        if (runtime != null)
        {
            var live = BgiStatus.ReadRuntimeRoute(runtime.AutoHoeingProgress);
            if (live.Route.Length == 0) live = BgiStatus.ReadRuntimeRoute(runtime.CurrentRouteDisplay);
            if (live.Route.Length != 0)
                return ReadPosition(live.Progress, live.Route);
        }

        BgiSessionProgress? snapshot = null;
        if (!string.IsNullOrWhiteSpace(group) && !string.IsNullOrWhiteSpace(state.AccountId))
        {
            lock (Sync)
            {
                if (Entries.TryGetValue(state.AccountId, out var entry) &&
                    entry.LanSource == state.LanLogSource && entry.BgiPid == state.BgiPid &&
                    string.Equals(entry.UserName, state.UserName, comparison) &&
                    string.Equals(entry.BgiExe, state.BgiPath, comparison) &&
                    string.Equals(entry.CurrentGroup, group, comparison) &&
                    (target == null || entry.BgiProcessStart == DateTime.MinValue ||
                        entry.BgiProcessStart.ToUniversalTime().Ticks == target.ProcessStartTicksUtc))
                    snapshot = System.Threading.Volatile.Read(ref entry.SessionProgress);
            }
        }
        if (snapshot != null && snapshot.ProcessId == state.BgiPid &&
            string.Equals(snapshot.Group, group, comparison) && snapshot.MatchesTask(runtime?.TaskName) &&
            (string.IsNullOrWhiteSpace(runtime?.CurrentScriptRouteName) ||
                BgiStatus.TaskNamesMatch(runtime.CurrentScriptRouteName, snapshot.Route)) &&
            ReadPosition(snapshot.RouteProgress, snapshot.Route.Length == 0 ? snapshot.Task : snapshot.Route) is { } position)
            return position;

        // Do not mine counters inside arbitrary task text (times, rounds or file names).
        if (runtime == null) return null;
        var detail = runtime.TaskName ?? group;
        return ReadPosition(runtime.ScriptTaskProgress, detail)
            ?? ReadPosition(runtime.FriendshipProgress, detail)
            ?? ReadPosition(runtime.AutoHoeingProgress, detail);
    }

    private static (int Current, int Total, string Detail)? ReadPosition(string? value, string detail)
    {
        if (value == null || value.Length > 40) return null;
        ReadOnlySpan<char> text = value.AsSpan();
        int split = text.IndexOf('/');
        if (split < 1 || !int.TryParse(text[..split].Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int current) ||
            !int.TryParse(text[(split + 1)..].Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int total) ||
            total <= 0 || current > total) return null;
        return (current, total, detail);
    }

    internal static CurrentGroupLog? OverviewGroupLog(AccountState? account)
    {
        if (CurrentGroupForDisplay(account) is not { } group) return null;
        var runtime = BgiRuntimeStatus.ForDisplay(account);
        return new CurrentGroupLog(group.Name, group.StartedAt, CurrentRunForDisplay(account)?.RunId)
        {
            RuntimeConfirmed = string.Equals(runtime?.CurrentGroup, group.Name, StringComparison.OrdinalIgnoreCase),
            State = runtime switch
            {
                { ExecutionStopRequested: true } => "Stopping",
                { TaskPaused: true } => "Paused",
                _ => "Running"
            }
        };
    }

    internal static GroupLogTail? ReadOverviewGroupTail(AccountState? account, CurrentGroupLog group)
    {
        if (account == null || group.StartedAt == DateTime.MinValue ||
            Snapshot(account.AccountId) is not { } snapshot) return null;
        return new GroupLogTail(snapshot, snapshot.Tail.Where(line =>
            line.At >= group.StartedAt && line.HasLogTime).TakeLast(90).ToArray());
    }
}
