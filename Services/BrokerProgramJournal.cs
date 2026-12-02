using System;
using System.Collections.Generic;
using Wire = SoulLink.Services.BrokerProgramProtocol;

namespace SoulLink.Services;

/// <summary>Service-local journal. A missing entry never proves that a previous operation did not run.</summary>
internal sealed class BrokerProgramJournal
{
    private readonly record struct Key(int Pid, long Started, Guid RequestId);
    private sealed record Entry(int Session, string Sid, string Path, string Arguments, Wire.Reply Result);
    private readonly Dictionary<Key, Entry> _recent = new();
    private readonly Queue<Key> _order = new();

    internal Wire.Reply Dispatch(int pid, long started, Wire.Request request, Func<Wire.Reply> launch)
    {
        var key = new Key(pid, started, request.Id);
        var unknown = new Wire.Reply(request.Id, Wire.Unknown, Wire.UnconfirmedMessage);
        if (_recent.TryGetValue(key, out var old))
        {
            if (old.Session != request.SessionId || old.Sid != request.OwnerSid || request.Operation == Wire.StartCommand
                && (old.Path != request.ExePath || old.Arguments != request.Arguments))
                return new Wire.Reply(request.Id, Wire.Denied, "启动请求与原请求不一致。");
            return old.Result;
        }
        if (request.Operation != Wire.StartCommand) return unknown;

        var entry = new Entry(request.SessionId, request.OwnerSid, request.ExePath, request.Arguments, unknown);
        _recent.Add(key, entry);
        _order.Enqueue(key);
        if (_order.Count > 128) _recent.Remove(_order.Dequeue());
        try
        {
            var result = launch() with { Recorded = true };
            _recent[key] = entry with { Result = result };
            return result;
        }
        catch { return unknown; }
    }
}
