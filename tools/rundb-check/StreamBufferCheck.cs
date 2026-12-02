#nullable enable
using System.Diagnostics;
using SoulLink.Relay;

internal static class StreamBufferCheck
{
    internal static int Run()
    {
        const int bytes = 1920 * 1080 * 4;
        var first = new byte[bytes];
        var second = new byte[bytes];
        byte[]? previous = null;
        if (CloudSessionVideo.IsRepeatedFrame(first, ref previous, null)
            || !CloudSessionVideo.IsRepeatedFrame(second, ref previous, null)
            || !ReferenceEquals(previous, second))
            throw new InvalidOperationException("First frame, equal replacement or texture ownership");

        first[^1] = 1;
        if (CloudSessionVideo.IsRepeatedFrame(first, ref previous, null)
            || !CloudSessionVideo.IsRepeatedFrame(first, ref previous, null)
            || CloudSessionVideo.IsRepeatedFrame(new byte[bytes / 2], ref previous, null))
            throw new InvalidOperationException("Pixel change, stable capture or resize");

        using (var gdi = new BitBltCapture(reuseBgraBuffer: true))
        {
            previous = null;
            byte[] a = gdi.GetWriteBuffer(16);
            CloudSessionVideo.IsRepeatedFrame(a, ref previous, gdi);
            byte[] b = gdi.GetWriteBuffer(16);
            if (ReferenceEquals(a, b) || !CloudSessionVideo.IsRepeatedFrame(b, ref previous, gdi)
                || !ReferenceEquals(gdi.GetWriteBuffer(16), a))
                throw new InvalidOperationException("BitBlt must retain the previous image while capturing");
            a[^1] = 42;
            if (CloudSessionVideo.IsRepeatedFrame(a, ref previous, gdi) || !ReferenceEquals(gdi.GetWriteBuffer(16), b)
                || gdi.GetWriteBuffer(8).Length != 8)
                throw new InvalidOperationException("BitBlt changes and display resize");
        }

        var before = new byte[bytes];
        foreach (bool stable in new[] { true, false })
        {
            const int count = 150;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                byte[] image = stable || i % 2 == 0 ? first : second;
                if (!image.AsSpan().SequenceEqual(before)) image.CopyTo(before, 0);
            }
            double oldMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            previous = null;
            start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                byte[] image = stable || i % 2 == 0 ? first : second;
                CloudSessionVideo.IsRepeatedFrame(image, ref previous, null);
            }
            double reuseMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Console.WriteLine($"1080p, stable={stable}, {count} comparisons: snapshot copy {oldMs:F3} ms, buffer reuse {reuseMs:F3} ms");
        }
        return 0;
    }
}
