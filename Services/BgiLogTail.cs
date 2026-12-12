using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

public readonly struct BgiLogLine
{
    public readonly DateTime At;
    public readonly string Level;
    // Automation uses Level verbatim. Display-only continuation lines inherit their header.
    internal string DisplayLevel { get; init; }
    public readonly string Text;
    /// <summary>同一账号日志流中单调递增的行序号。</summary>
    public readonly long Seq;
    internal string? Original { get; }
    internal bool HasLogTime { get; }
    internal int RetainedChars => Text.Length + (ReferenceEquals(Original, Text) ? 0 : Original?.Length ?? 0) + 32;

    public BgiLogLine(DateTime at, string level, string text, long seq)
        : this(at, level, text, seq, text, hasLogTime: true) { }

    internal BgiLogLine(DateTime at, string level, string text, long seq, string? original, bool hasLogTime)
    { At = at; Level = level ?? ""; DisplayLevel = Level; Text = text ?? ""; Seq = seq; Original = original; HasLogTime = hasLogTime; }
}

internal sealed record BgiLogTail(IReadOnlyList<BgiLogLine> Lines, long LastSeq, string AccountId = "", object? Source = null)
{
    internal IReadOnlyList<string> LinesForCause(string targetAccount, int targetSession, FlowTriggerCause cause)
    {
        if (!string.Equals(AccountId, targetAccount, StringComparison.OrdinalIgnoreCase) || Source == null) return [];
        if (!cause.HasLogTrigger) return AtTriggerSeconds(targetSession, cause.TriggerTimes);
        return cause.Logs.Where(log => log.Original != null && log.Source is { } origin && origin.SessionId == targetSession &&
                ReferenceEquals(origin.Identity, Source) && string.Equals(origin.AccountId, AccountId, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(log => log.Seq).OrderBy(log => log.Seq).Select(log => log.Original!).ToArray();
    }

    internal FlowTimedLogSnapshot Capture(DateTime at, int session)
    {
        var origin = new FlowLogSource(AccountId, session, Source);
        var matching = AtSecond(at).Select(line => new LogLatchEvent
        {
            At = line.At, Seq = line.Seq, Original = line.Original, Source = origin,
        }).ToArray();
        return new(origin, matching);
    }

    private string[] AtTriggerSeconds(int session, IReadOnlyList<FlowTriggerTime> times)
    {
        var result = new SortedDictionary<long, string>();
        foreach (var moment in times)
        {
            if (moment.Snapshots != null)
            {
                var matching = moment.Snapshots.Where(snapshot => snapshot.Source.SessionId == session &&
                    string.Equals(snapshot.Source.AccountId, AccountId, StringComparison.OrdinalIgnoreCase) &&
                    (snapshot.Source.Identity == null || ReferenceEquals(snapshot.Source.Identity, Source))).ToArray();
                if (matching.Length == 0) continue;
                foreach (var snapshot in matching)
                    foreach (var log in snapshot.Lines)
                        if (log.Original != null) result[log.Seq] = log.Original;
            }
            foreach (var line in AtSecond(moment.At)) result[line.Seq] = line.Original!;
        }
        return result.Values.ToArray();
    }

    private IEnumerable<BgiLogLine> AtSecond(DateTime time)
    {
        long second = time.Ticks / TimeSpan.TicksPerSecond;
        return Lines.Where(line => line.HasLogTime && line.Original != null && line.At.Ticks / TimeSpan.TicksPerSecond == second);
    }
}
