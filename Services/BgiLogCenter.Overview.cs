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
