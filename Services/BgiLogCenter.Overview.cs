using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services;

public static partial class BgiLogCenter
{
    internal sealed record CurrentGroupLog(string Name, DateTime StartedAt, string? RunId)
    {
        internal bool IsRecord(RunRecord run) => RunId != null ? run.RunId == RunId :
            StartedAt != DateTime.MinValue && string.Equals(Name, run.GroupName, StringComparison.OrdinalIgnoreCase) &&
            new DateTimeOffset(StartedAt).ToUnixTimeSeconds() == run.StartAtMs / 1000;
    }

    internal sealed record GroupLogTail(BgiLogSnapshot Snapshot, IReadOnlyList<BgiLogLine> Lines);

    internal static CurrentGroupLog? OverviewGroupLog(AccountState? account)
    {
        if (CurrentGroupForDisplay(account) is not { } group) return null;
        return new CurrentGroupLog(group.Name, group.StartedAt, CurrentRunForDisplay(account)?.RunId);
    }

    internal static GroupLogTail? ReadOverviewGroupTail(AccountState? account, CurrentGroupLog group)
    {
        if (account == null || group.StartedAt == DateTime.MinValue ||
            Snapshot(account.AccountId) is not { } snapshot) return null;
        return new GroupLogTail(snapshot, snapshot.Tail.Where(line =>
            line.At >= group.StartedAt && line.HasLogTime).TakeLast(90).ToArray());
    }
}
