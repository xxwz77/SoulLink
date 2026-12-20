using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.CoopSeat;

// Local equivalent of AutoHoeing's explicit route-scoped wait points.
// The roster is immutable for a run. A lost member aborts the round, never reduces quorum.
internal sealed class Meeting(IEnumerable<string> roster)
{
    private readonly HashSet<string> members = roster.ToHashSet(StringComparer.Ordinal);
    private readonly HashSet<string> present = new(StringComparer.Ordinal);
    private readonly HashSet<string> passed = new(StringComparer.Ordinal);
    private string? waiting;
    private TaskCompletionSource gate = NewGate();
    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Both local and cross-device barriers must allow cold starts and map loading.
    internal static bool ValidProgress(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl);

    internal static TimeSpan Budget(string point)
    {
        // A teammate can still be retracing a long approach, especially the eastern route.
        // Preserve the existing lobby, loot and exit deadlines. Cancellation remains immediate.
        bool approach = point.Length > 3 && point[2] == '/' && point[..2] is "07" or "08" or "09" or "10"
            && point.AsSpan(3).StartsWith("fight_", StringComparison.Ordinal);
        return TimeSpan.FromSeconds(point == "ready" || approach ? 660 : 360);
    }

    internal Task Arrive(string id, string point, CancellationToken token)
    {
        lock (present)
        {
            token.ThrowIfCancellationRequested();
            if (!members.Contains(id) || string.IsNullOrWhiteSpace(point) || passed.Contains(point)
                || (waiting != null && waiting != point) || !present.Add(id))
                throw new InvalidDataException("队员名单、路线或集合点顺序不一致，已中止。");
            waiting = point;
            var round = gate;
            if (present.Count == members.Count)
            {
                passed.Add(point);
                present.Clear();
                waiting = null;
                gate = NewGate();
                round.TrySetResult();
            }
            return round.Task.WaitAsync(Budget(point), token);
        }
    }
}
