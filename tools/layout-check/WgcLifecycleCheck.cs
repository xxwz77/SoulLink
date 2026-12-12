using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SoulLink.Relay;

internal static class WgcLifecycleCheck
{
    static void Main()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int nativeThread = 0, cleanupThread = 0, cleanups = 0, staleCalls = 0;
        var pump = new WgcPump(() =>
        {
            cleanupThread = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref cleanups);
        });
        pump.Start();
        var first = Task.Run(() => pump.Invoke(() =>
        {
            nativeThread = Environment.CurrentManagedThreadId;
            entered.Set();
            release.Wait();
        }, TimeSpan.FromSeconds(5)));
        Check(entered.Wait(TimeSpan.FromSeconds(3)), "pump did not start");
        try
        {
            pump.Invoke(() => staleCalls++, TimeSpan.FromMilliseconds(20));
            throw new InvalidOperationException("blocked call did not time out");
        }
        catch (TimeoutException) { }
        Check(pump.Closing && !pump.Finished && cleanups == 0, "premature cleanup");
        try
        {
            pump.Invoke(() => staleCalls++, TimeSpan.Zero);
            throw new InvalidOperationException("closing pump accepted work");
        }
        catch (ObjectDisposedException) { }
        release.Set();
        first.GetAwaiter().GetResult();
        Check(pump.Close(TimeSpan.FromSeconds(2)) && pump.Close(TimeSpan.Zero), "pump retirement");
        Check(nativeThread == cleanupThread && cleanups == 1 && staleCalls == 0, "wrong thread or stale dispatch");

        var frames = new WgcFrameSlot<Frame>();
        var old = new object();
        frames.Reset(old);
        Check(frames.TryBegin(old, out var epoch), "checkout");
        var firstFrame = new Frame();
        var stale = new Frame();
        var current = new Frame();
        var replacement = new Frame();
        frames.Publish(epoch, firstFrame);
        frames.Reset(null);
        frames.Reset(old);
        Check(!frames.Publish(epoch, stale) && firstFrame.Closes == 1 && stale.Closes == 1, "late frame after resize");
        var next = new object();
        frames.Reset(next);
        Check(!frames.TryBegin(old, out _), "old pool callback after restart");
        Check(frames.TryBegin(next, out epoch) && frames.Publish(epoch, current) && frames.Publish(epoch, replacement), "new frames");
        Check(current.Closes == 1 && frames.Sequence == 3 && frames.Take() == replacement, "stash replacement");
        frames.Reset(null);
        Check(replacement.Closes == 0 && frames.Take() == null, "consumer owns checked-out frame");
        replacement.Dispose();
        using var capture = new WgcCapture();
        capture.Dispose();
        capture.Release();
        capture.AddRef();
        Check(!capture.IsActive && capture.CaptureBgra(out _, out _) == null, "disposed capture cannot restart");
        Console.WriteLine("PASS WGC timeouts, pump-thread cleanup, stale callbacks, frame ownership and disposal");
        CheckReadbacks();
        CheckSharedFrames();
    }

    private static void CheckReadbacks()
    {
        // Software D3D11 only. No capture item, input desktop or real user session is opened.
        static (ID3D11Device Device, ID3D11DeviceContext Context) Open()
        {
            D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out var device, out _, out var context).CheckError();
            return (device!, context!);
        }
        static ID3D11Texture2D Texture(ID3D11Device device, int w, int h) => device.CreateTexture2D(
            new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default
            });
        var first = Open();
        using var device = first.Device;
        using var context = first.Context;
        var next = Open();
        using var other = next.Device;
        using var otherContext = next.Context;
        using var copy = new WgcCapture.Readback();
        const int w = 257, h = 127;
        using var src = Texture(device, w, h);
        byte[] pixels = Enumerable.Range(0, w * h * 4).Select(i => (byte)i).ToArray();
        context.UpdateSubresource(pixels, src, 0, w * 4);
        var old = copy.Read(device, context, src, w, h)!;
        var staging = copy.Staging!;
        Check(old.SequenceEqual(pixels), "padded readback mismatch");
        pixels[^1] ^= 1;
        context.UpdateSubresource(pixels, src, 0, w * 4);
        var current = copy.Read(device, context, src, w, h)!;
        Check(ReferenceEquals(copy.Staging, staging) && !ReferenceEquals(old, current) &&
            current.SequenceEqual(pixels) && old[^1] != current[^1], "reused texture overwrote published pixels");
        using var resized = Texture(device, w + 1, h);
        Check(copy.Read(device, context, resized, w + 1, h)?.Length == (w + 1) * h * 4 &&
            staging.NativePointer == IntPtr.Zero, "resize retained old staging");
        staging = copy.Staging!;
        using var afterRestart = Texture(other, w + 1, h);
        Check(copy.Read(other, otherContext, afterRestart, w + 1, h) != null && staging.NativePointer == IntPtr.Zero,
            "device restart reused foreign staging");
        staging = copy.Staging!;
        Check(copy.Read(other, otherContext, afterRestart, 0, h) == null && staging.NativePointer == IntPtr.Zero,
            "invalid size retained staging");

        const int count = 100;
        foreach (bool reuse in new[] { false, true })
        {
            int created = 0;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                if (!reuse) copy.Dispose();
                var prior = copy.Staging;
                Check(copy.Read(device, context, src, w, h)![^1] == pixels[^1], "benchmark pixels changed");
                if (!ReferenceEquals(prior, copy.Staging)) created++;
            }
            Check(created == (reuse ? 1 : count), "unexpected staging churn");
            Console.WriteLine($"PASS WARP {count} readbacks, reuse={reuse}, staging={created}, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
            copy.Dispose();
        }
    }

    private static void CheckSharedFrames()
    {
        var slot = new SharedVideoFrame();
        var window = new SharedVideoFrame.Target(SharedVideoFrame.Source.WgcWindow, new IntPtr(1));
        var monitor = new SharedVideoFrame.Target(SharedVideoFrame.Source.WgcMonitor, new IntPtr(1));
        byte[] pixels = [1, 2, 3, 4];
        void Publish() => slot.Publish(window, pixels, 1, 1, 123);
        byte[]? Take(SharedVideoFrame.Target target, long now) => slot.Take(target, now, 20, out _, out _);
        Publish();
        slot.SetEnabled(true);
        Check(Take(window, 123) == null, "inactive cloud worker retained pixels");
        Publish();
        Check(Take(monitor, 123) == null, "different surface");
        Publish();
        Check(Take(window, 144) == null, "stale frame");
        Publish();
        Check(ReferenceEquals(pixels, Take(window, 140)) && Take(window, 141) == null, "consume once without copying");
        Publish();
        slot.Clear();
        Check(Take(window, 140) == null, "stale frame after mode change");
        Publish();
        slot.SetEnabled(false);
        Check(Take(window, 140) == null, "cloud worker detached");
        Console.WriteLine("PASS shared frame freshness, target checks, consumption, reset and detach");
    }

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private sealed class Frame : IDisposable
    {
        internal int Closes;
        public void Dispose() => Closes++;
    }
}

internal static class RelayAgent { internal static void LogQuiet(string text) => Console.WriteLine(text); }
internal static class BitBltCapture
{
    internal static bool TryGetPrimaryMonitorGeometry(out int w, out int h, out int x, out int y)
        => throw new InvalidOperationException("fixture must not capture");
}
