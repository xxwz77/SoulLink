using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace SoulLink.Plugins.TimeCalibration;

internal readonly record struct TimeSyncClockReading(DateTimeOffset Utc, long Timestamp)
{
    internal static TimeSyncClockReading Now() => new(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());

    internal bool AgreesWith(TimeSyncClockReading earlier, TimeSpan tolerance)
        => (Utc - earlier.Utc - Stopwatch.GetElapsedTime(earlier.Timestamp, Timestamp)).Duration() <= tolerance;
}

internal readonly record struct TimeSyncSample(TimeSpan Offset, TimeSpan Uncertainty);

internal static class TimeSyncNtp
{
    internal const int PacketSize = 48;
    internal const int MaximumPacketSize = 512;
    private static readonly DateTimeOffset Epoch = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaxNetworkDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DelayRoundingTolerance = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan MaxUncertainty = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan MaxReferenceAge = TimeSpan.FromDays(1);
    private const ulong FractionScale = 1UL << 32;

    internal static ulong WriteRequest(Span<byte> packet)
    {
        packet.Clear();
        packet[0] = 0x23; // NTP v4, client mode.
        packet[3] = 0x20; // The request carries no local-clock precision information.
        Span<byte> transmit = packet[40..48];
        ulong origin;
        do
        {
            // The server echoes this cookie. t1 is measured locally and never comes from the packet.
            RandomNumberGenerator.Fill(transmit);
            origin = BinaryPrimitives.ReadUInt64BigEndian(transmit);
        } while (origin == 0);
        return origin;
    }

    internal static bool TryReadSample(ReadOnlySpan<byte> packet, ulong origin, DateTimeOffset sentUtc,
        TimeSpan elapsed, out TimeSyncSample sample, out bool stopQuerying)
    {
        sample = default;
        stopQuerying = false;
        if (packet.Length is < PacketSize or > MaximumPacketSize || packet.Length % 4 != 0 ||
            ((packet[0] >> 3) & 7) is not (3 or 4) || (packet[0] & 7) != 4 ||
            BinaryPrimitives.ReadUInt64BigEndian(packet[24..]) != origin)
            return false;

        if (packet[1] == 0)
        {
            // A matching Kiss-o'-Death may carry RATE, DENY or RSTR.
            stopQuerying = true;
            return false;
        }

        if ((packet[0] >> 6) == 3 || packet[1] > 15 || packet[12..16].SequenceEqual("LOCL"u8))
            return false;

        ulong reference = BinaryPrimitives.ReadUInt64BigEndian(packet[16..]);
        ulong receive = BinaryPrimitives.ReadUInt64BigEndian(packet[32..]);
        ulong transmit = BinaryPrimitives.ReadUInt64BigEndian(packet[40..]);
        if (reference == 0 || receive == 0 || transmit == 0) return false;

        TimeSpan serverElapsed = Difference(transmit, receive);
        TimeSpan referenceAge = Difference(transmit, reference);
        TimeSpan roundTrip = elapsed - serverElapsed;
        if (serverElapsed < TimeSpan.Zero || referenceAge < TimeSpan.Zero || referenceAge > MaxReferenceAge ||
            roundTrip < -DelayRoundingTolerance || roundTrip > MaxNetworkDelay)
            return false;

        double rootDelay = BinaryPrimitives.ReadInt32BigEndian(packet[4..]) / 65536d;
        double rootDispersion = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]) / 65536d;
        TimeSpan uncertainty = TimeSpan.FromSeconds((Math.Max(0, roundTrip.TotalSeconds) + Math.Abs(rootDelay)) / 2
            + rootDispersion);
        if (uncertainty > MaxUncertainty) return false;

        ulong local = EncodeTimestamp(sentUtc);
        TimeSpan t2MinusT1 = Difference(receive, local);
        TimeSpan t3MinusT4 = Difference(transmit, local) - elapsed;
        sample = new TimeSyncSample((t2MinusT1 + t3MinusT4) / 2, uncertainty);
        return true;
    }

    internal static ulong EncodeTimestamp(DateTimeOffset utc)
    {
        long ticks = (utc - Epoch).Ticks;
        long seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long fractionTicks);
        if (fractionTicks < 0)
        {
            seconds--;
            fractionTicks += TimeSpan.TicksPerSecond;
        }

        ulong fraction = (ulong)fractionTicks * FractionScale / (ulong)TimeSpan.TicksPerSecond;
        return (unchecked((ulong)seconds) << 32) | fraction;
    }

    // NTP stamps wrap in 2036. Subtraction in the fixed-point representation keeps adjacent eras comparable.
    private static TimeSpan Difference(ulong newer, ulong older)
        => TimeSpan.FromTicks((long)Math.Round(unchecked((long)(newer - older)) *
            (TimeSpan.TicksPerSecond / (double)FractionScale)));
}
