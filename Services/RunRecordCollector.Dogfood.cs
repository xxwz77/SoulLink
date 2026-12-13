using System;
using System.Collections.Generic;

namespace SoulLink.Services;

public static partial class RunRecordCollector
{
    /// <summary>Reconstructs settled amounts from a single source without replaying other run projections.</summary>
    internal sealed class DogfoodReplay(string account, string source, TimeSpan? sourceUtcOffset)
    {
        private readonly DayClock _clock = TryFileDay(source, out long fileDay, sourceUtcOffset)
            ? new() { FileDayMs = fileDay } : new();
        private readonly BgiLogParser.Stream _stream = new();
        private readonly List<DogfoodRunSettlement> _settlements = [];
        private string? _group;
        private long _start;
        private long? _exp;
        private long? _mora;

        internal IReadOnlyList<DogfoodRunSettlement> Settlements => _settlements;

        internal void Feed(string text)
        {
            if (_clock.FileDayMs <= 0 || text.Length == 0) return;
            var batch = new BgiLogBatch(text, source, stream: _stream, sourceUtcOffset: sourceUtcOffset);
            var lines = batch.Lines;
            for (int i = 0; i < lines.Length - 1; i++)
            {
                ref var line = ref lines[i];
                var stamp = line.Timestamp;
                if (stamp.Success)
                {
                    if (sourceUtcOffset.HasValue) TryResolveLanTimestamp(batch, stamp, _clock, out _);
                    else ResolveTs(_clock, stamp.Groups["time"].ValueSpan, out _);
                }
                var boundary = line.GroupEvent;
                foreach (var gain in BgiLogParser.ReadDogfoodGains(line.Text))
                {
                    if (boundary is { } at && at.Position <= line.Start + gain.Position)
                    {
                        ApplyBoundary(at);
                        boundary = null;
                    }
                    if (_group == null || _clock.LastMs < _start || !gain.Settled) continue;
                    _exp = gain.Exp ?? _exp;
                    _mora = gain.Mora ?? _mora;
                }
                if (boundary is { } remaining) ApplyBoundary(remaining);
            }
        }

        private void ApplyBoundary(BgiGroupEvent boundary)
        {
            long time = _clock.LastMs;
            if (time <= 0 || !ValidGroup(boundary.Name)) return;
            bool sameGroup = string.Equals(_group, boundary.Name, StringComparison.OrdinalIgnoreCase);
            if (boundary.Kind == BgiGroupEventKind.Start)
            {
                if (time < _start || sameGroup && time == _start) return;
                _group = boundary.Name;
                _start = time;
                _exp = _mora = null;
            }
            else if (sameGroup && time >= _start)
            {
                if (boundary.Kind == BgiGroupEventKind.Finish && time > _start)
                    _settlements.Add(new(RunRecordStore.MakeRunId(account, _group!, _start), time, _exp, _mora));
                _group = null;
                _start = 0;
            }
        }
    }
}
