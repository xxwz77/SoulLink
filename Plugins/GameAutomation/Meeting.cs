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
            // Allow the initial login plus one dispatch interval per member.
            return round.Task.WaitAsync(TimeSpan.FromSeconds(point == "ready" ? 225 + 30 * members.Count : 150), token);
        }
    }
}
