using System;
using System.Buffers.Text;
using System.Text.Json;

namespace SoulLink.Services;

// Each login owns its clock. Access is serialized by RemoteLink.Sync.
internal sealed class CoopSessionTime(TimeProvider time)
{
    private long? _lastRequest;
    private DateTimeOffset _sample;
    private long _received;

    internal bool HasSample => _lastRequest.HasValue;
    internal DateTimeOffset UtcNow => HasSample
        ? _sample + time.GetElapsedTime(_received) : time.GetUtcNow();

    // A proxy may omit Date. The current HTTPS ticket response also carries
    // the issue and expiry times. These are timing hints only, never proof of identity.
    internal static DateTimeOffset? IssueTime(string ticket, DateTimeOffset? expires)
    {
        int dot = ticket.IndexOf('.');
        if (dot is <= 0 or > 1400 || expires is not { } until) return null;
        try
        {
            using var json = JsonDocument.Parse(Base64Url.DecodeFromChars(ticket.AsSpan(0, dot)));
            var fields = json.RootElement;
            if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() != 11 ||
                fields[0].GetString() != "SoulLink-Coop-Owner-Ticket/1" ||
                !fields[9].TryGetInt64(out var issued) || !fields[10].TryGetInt64(out var end) ||
                end != until.ToUnixTimeSeconds() || issued >= end || issued < end - 90) return null;
            return DateTimeOffset.FromUnixTimeSeconds(issued);
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    internal bool Observe(long sent, DateTimeOffset? date, DateTimeOffset? expires)
    {
        if (date is not { } server || expires is not { } until ||
            until <= server || until - server > TimeSpan.FromMinutes(2)) return false;
        return ObserveServer(sent, server);
    }

    internal bool ObserveServer(long sent, DateTimeOffset server)
    {
        long received = time.GetTimestamp();
        if (_lastRequest is { } last && sent <= last || sent > received ||
            time.GetElapsedTime(sent, received) > TimeSpan.FromSeconds(12)) return false;
        _lastRequest = sent;
        _sample = server;
        _received = received;
        return true;
    }
}
