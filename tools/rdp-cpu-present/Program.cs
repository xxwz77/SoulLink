using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--child"]) return WindowCheck.Child();
            CheckFrames();
            if (args is not ["--memory-only"]) WindowCheck.Run();
            foreach (var size in new DevRdpRasterSize[] { new(1280, 720), new(1920, 1080) })
                Measure(size);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckFrames()
    {
        const int w = 384, h = 256, band = w * h * 4 / 8;
        using var dc = new Dib(w, h);
        var surface = new CpuSurface(new(w, h), 7);
        var frame = new byte[w * h * 4];
        var random = new Random(731);
        long revision = 0;
        Require(!surface.Repaint(dc.DC, w, h), "No valid frame before first commit");
        random.NextBytes(frame);
        frame.CopyTo(surface.Destination);
        Require(surface.Submit(7, ++revision, true, 0, dc.DC), "Initial bitmap");
        Require(dc.Read().SequenceEqual(frame), "BGRA, stride and orientation");
        for (int update = 0; update < 128; ++update)
        {
            long last = revision;
            for (int part = 0; part < 8; ++part)
            {
                frame.AsSpan(part * band, band).Fill((byte)(update + 1));
                frame.CopyTo(surface.Destination);
                long now = (update * 8 + part + 1) * 3;
                bool presented = surface.Submit(7, ++revision, true, now, dc.DC);
                Require(presented == (part == 7), "Partial bitmap committed or complete bitmap lost");
                Require(surface.Painted == (presented ? revision : last), "Wrong painted revision");
            }
            Require(dc.Read().SequenceEqual(frame), "Bitmap differs after eight strips");
        }
        long before = surface.Painted;
        surface.Destination.Clear();
        Require(!surface.Submit(6, revision + 1, false, 0, dc.DC), "Wrong generation");
        Require(!surface.Submit(7, revision, false, 0, dc.DC), "Duplicate revision");
        Require(!surface.Submit(7, ++revision, false, 0, 0), "Failed blit marked as presented");
        Require(surface.Painted == before && surface.Repaint(dc.DC, w, h) &&
            dc.Read().SequenceEqual(frame), "Last complete frame lost");
        using var clipped = new Dib(w, h);
        int result = Dib.IntersectClipRect(clipped.DC, 0, 0, 0, 0);
        int actual = Dib.GetClipBox(clipped.DC, out _);
        Require(result > 0 && actual == 1, $"Expected empty clip, intersection={result}, clip={actual}");
        Require(!surface.Submit(7, ++revision, false, 0, clipped.DC) && surface.Painted == before,
            "Empty clip advanced frame");
        using var partial = new Dib(w, h);
        Require(Dib.IntersectClipRect(partial.DC, 0, 0, w, h / 2) > 0 &&
            surface.Repaint(partial.DC, w, h) && partial.Read()[..(frame.Length/2)].SequenceEqual(frame.AsSpan(0, frame.Length/2)) &&
            partial.Read()[(frame.Length/2)..].IndexOfAnyExcept((byte)0) < 0, "Partial clip");
        for (int i = 0; i < 128; ++i)
        {
            random.NextBytes(frame);
            frame.CopyTo(surface.Destination);
            Require(surface.Submit(7, ++revision, false, 0, dc.DC), "Complete GFX frame");
            surface.Destination.Clear();
            Require(surface.Repaint(dc.DC, w, h) && dc.Read().SequenceEqual(frame), "Frozen GFX mismatch");
        }
        using var scaled = new Dib(w / 2, h / 2);
        Require(surface.Repaint(scaled.DC, w / 2, h / 2), "Scaled repaint");
        Require(surface.Painted == revision, "Resize advanced frame");
        frame.CopyTo(surface.Destination);
        Require(surface.Submit(7, ++revision, true, 4000, dc.DC), "Bitmap restart");
        frame.AsSpan(0, band).Fill(12);
        frame.CopyTo(surface.Destination);
        Require(!surface.Submit(7, ++revision, true, 4003, dc.DC), "Partial update");
        Require(!surface.FlushQuiet(4005, dc.DC) && surface.FlushQuiet(4200, dc.DC) &&
            dc.Read().SequenceEqual(frame), "Quiet flush");
        Console.WriteLine("PASS 1024 bitmap strips, 128 complete GFX samples, frozen, rejected, clipped, resized and quiet frames");
    }

    private static void Measure(DevRdpRasterSize size)
    {
        int w = size.Width, h = size.Height, stride = w * 4;
        using var process = Process.GetCurrentProcess();
        using var section = NativeRdpWorkerRaster.Create(size);
        using var writer = NativeRdpWorkerRaster.Receive(section.DuplicateFor(process.SafeHandle), size);
        using var target = new Dib(w, h);
        using var storage = MemoryMappedFile.CreateNew(null, section.Capacity);
        using var local = storage.CreateViewAccessor();
        using var source = new Dib(w, h, storage.SafeMemoryMappedFileHandle.DangerousGetHandle());
        const int offset = CpuSurface.Header;
        var managed = new byte[section.Capacity];
        new Random(170).NextBytes(managed);
        for (int i = offset + 3; i < managed.Length; i += 4) managed[i] = 255;
        Marshal.Copy(managed, 0, writer.WriteView, managed.Length);
        local.WriteArray(0, managed, 0, managed.Length);
        nint pixels = writer.WriteView + offset;
        var rect = new Int32Rect(0, 0, w, h);
        var view = new System.Windows.Controls.Image();
        var pair = new[] { NewBitmap(), NewBitmap() };
        WriteableBitmap NewBitmap() => new(w, h, 96, 96, PixelFormats.Bgra32, null);
        int next = 0;
        void Run(int mode)
        {
            if (mode == 3)
            {
                Require(source.BlitTo(target.DC, w, h), "Mapped DIB copy");
                return;
            }
            if (mode == 2)
            {
                Require(Dib.Draw(target.DC, pixels, w, h, w, h), "GDI copy");
                return;
            }
            var bitmap = pair[next ^= 1];
            if (mode == 0)
            {
                section.CopyTo(managed);
                bitmap.WritePixels(rect, managed, stride, offset);
            }
            else bitmap.WritePixels(rect, pixels, w * h * 4, stride, 0, 0);
            view.Source = bitmap;
        }
        // Keep each input immutable until the synchronous call returns.
        // Check each path on a different pixel before timing warm buffers.
        var readback = new byte[w * h * 4];
        string[] names = ["mapped+array+WPF", "pointer+WPF", "StretchDIBits", "mapped-DIB+BitBlt"];
        for (int mode = 0; mode < names.Length; ++mode)
        {
            managed[offset] = (byte)(mode + 41);
            Marshal.WriteByte(pixels, managed[offset]);
            local.Write(offset, managed[offset]);
            Run(mode);
            if (mode >= 2) target.Read().CopyTo(readback);
            else pair[next].CopyPixels(readback, stride, 0);
            Require(readback.AsSpan().SequenceEqual(managed.AsSpan(offset)), "Readback mismatch");
        }
        const int rounds = 60;
        double[][] samples = Array.ConvertAll(names, _ => new double[rounds]);
        for (int i = 0; i < rounds + 12; ++i)
        for (int j = 0; j < names.Length; ++j)
        {
            int mode = (i + j) % names.Length;
            int marker = unchecked((int)0xff000000) | (i << 4) | mode;
            Marshal.WriteInt32(pixels, marker);
            local.Write(offset, marker);
            long start = Stopwatch.GetTimestamp();
            Run(mode);
            if (i >= 12) samples[mode][i - 12] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        for (int i = 0; i < samples.Length; ++i)
        {
            var values = samples[i];
            Array.Sort(values);
            Console.WriteLine($"{w}x{h} {names[i]} n={rounds} median={(values[29]+values[30])/2:F1}us p95={values[56]:F1}us");
        }
    }
}
