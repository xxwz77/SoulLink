#nullable enable
using System.Diagnostics;
using System.Runtime.InteropServices;
using SoulLink.Relay;

internal static class StreamBufferCheck
{
    internal static void CheckDesktopCopy()
    {
        // Simulate a driver and two sentinel DCs. Never acquire the interactive desktop.
        foreach (int error in new[] { 0, 50, 87, 5, 6 })
        {
            int calls = 0;
            bool Blit(IntPtr destination, IntPtr source, int width, int height, uint operation)
            {
                if (destination != 1 || source != 2 || width != 16 || height != 8 ||
                    operation != (++calls == 1 ? 0x40CC0020u : 0x00CC0020u))
                    throw new InvalidOperationException("Desktop copy must request layered windows first");
                Marshal.SetLastPInvokeError(error);
                return error == 0 || calls == 2;
            }

            bool copied = BitBltCapture.CopyDesktop(1, 2, 16, 8, Blit);
            bool unsupported = error is 50 or 87;
            if (copied != (error == 0 || unsupported) || calls != (unsupported ? 2 : 1))
                throw new InvalidOperationException($"Unexpected desktop copy fallback for Win32 error {error}");
        }
    }

    private static void CheckCaptureProbes()
    {
        const long later = long.MaxValue, due = 0;
        if (!SessionRecorder.NeedsCaptureProbe(0, false, false, false, later) ||
            !SessionRecorder.NeedsCaptureProbe(0, false, true, false, later) ||
            !SessionRecorder.NeedsCaptureProbe(0, true, true, true, later) ||
            !SessionRecorder.NeedsCaptureProbe(0, true, true, false, due) ||
            SessionRecorder.NeedsCaptureProbe(0, true, true, false, later) ||
            SessionRecorder.NeedsCaptureProbe(0, true, false, true, due) ||
            SessionRecorder.NeedsCaptureProbe(1, false, false, true, due) ||
            SessionRecorder.NeedsCaptureProbe(2, false, true, true, due))
            throw new InvalidOperationException("GPU path skipped a capture probe or interrupted a stable backend");
    }

    internal static int Run()
    {
        CheckDesktopCopy();
        CheckCaptureProbes();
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
