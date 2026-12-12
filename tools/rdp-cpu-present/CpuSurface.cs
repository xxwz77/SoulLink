using System;
using System.Runtime.InteropServices;
using SoulLink.Services;

// Research only. Input is synthetic, after packet validation. The worker owns
// all three buffers; nothing in this tool authenticates an RDP session.
internal sealed class CpuSurface
{
    internal const int Header = 48;
    private readonly byte[][] _slots;
    private readonly BitmapSweep _sweep = new();
    private readonly int _width, _height;
    private readonly long _generation;
    private int _front = -1, _building = -1, _write;
    private long _last, _buildingRevision;
    internal long Painted { get; private set; }
    internal Span<byte> Destination => _slots[_write].AsSpan(Header);

    internal CpuSurface(DevRdpRasterSize size, long generation)
    {
        if (!size.EligibleForRequest || generation <= 0) throw new ArgumentOutOfRangeException();
        (_width, _height, _generation) = (size.Width, size.Height, generation);
        _slots = new byte[3][];
        for (int i = 0; i < _slots.Length; ++i)
            _slots[i] = GC.AllocateArray<byte>(Header + _width * _height * 4, pinned: true);
    }

    // Single worker thread. A producer may reuse a destination only AFTER
    // this synchronous call. Keep the last successful source for WM_PAINT.
    internal bool Submit(long generation, long revision, bool bitmap, long now, nint dc)
    {
        if (_generation != generation || revision <= _last) return false;
        _last = revision;
        var boundary = bitmap ? _sweep.Observe(Destination, _width, _height, now) : BitmapBoundary.Complete;
        if (!bitmap) _sweep.Reset();
        bool painted;
        if (boundary == BitmapBoundary.Complete)
        {
            _building = -1;
            painted = Commit(_write, revision, dc);
        }
        else
        {
            painted = boundary == BitmapBoundary.PreviousComplete && _building >= 0 &&
                Commit(_building, _buildingRevision, dc);
            _building = _write;
            _buildingRevision = revision;
        }
        _write = 0;
        while (_write == _front || _write == _building) ++_write;
        return painted;
    }

    internal bool FlushQuiet(long now, nint dc)
    {
        if (_building < 0 || _sweep.Waiting(now) || !Commit(_building, _buildingRevision, dc)) return false;
        _sweep.Finish();
        _building = -1;
        return true;
    }

    private bool Commit(int slot, long revision, nint dc)
    {
        if (!Draw(slot, dc, _width, _height)) return false;
        _front = slot;
        Painted = revision;
        return true;
    }

    internal bool Repaint(nint dc, int width, int height) =>
        _front >= 0 && Draw(_front, dc, width, height);

    private unsafe bool Draw(int slot, nint dc, int width, int height)
    {
        fixed (byte* start = &_slots[slot][Header])
            return Dib.Draw(dc, (nint)start, _width, _height, width, height);
    }
}

// A memory DC gives a deterministic readback without capturing other windows.
internal sealed class Dib : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageBytes;
        public int Xppm, Yppm;
        public uint Colors, Important;
    }

    private static Info Format(int w, int h) => new()
        { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };

    internal nint DC { get; }
    private readonly nint _bitmap, _previous, _pixels;
    private readonly int _bytes;

    // An optional worker-local file mapping can contain both the SLF1 header
    // and the bitmap. The caller keeps it alive until the bitmap is deleted.
    internal unsafe Dib(int width, int height, nint section = 0)
    {
        _bytes = checked(width * height * 4);
        var info = Format(width, height);
        DC = CreateCompatibleDC(0);
        if (DC == 0) throw new InvalidOperationException("CreateCompatibleDC");
        _bitmap = CreateDIBSection(DC, ref info, 0, out _pixels, section, section == 0 ? 0u : CpuSurface.Header);
        if (_bitmap != 0) _previous = SelectObject(DC, _bitmap);
        if (_previous == 0 || _pixels == 0)
        {
            Dispose();
            throw new InvalidOperationException("CreateDIBSection");
        }
        if (section == 0) new Span<byte>((void*)_pixels, _bytes).Clear();
    }

    internal unsafe ReadOnlySpan<byte> Read()
    {
        if (!GdiFlush()) throw new InvalidOperationException("GdiFlush");
        return new((void*)_pixels, _bytes);
    }

    internal static bool Draw(nint dc, nint pixels, int w, int h, int targetW, int targetH)
    {
        if (dc == 0 || pixels == 0 || targetW <= 0 || targetH <= 0) return false;
        if (!CanDraw(dc, targetW, targetH)) return false;
        var info = Format(w, h);
        int rows = StretchDIBits(dc, 0, 0, targetW, targetH, 0, 0, w, h, pixels, ref info, 0, 0x00cc0020);
        // A partial clip can accept fewer lines. A successful submission is
        // not proof that the compositor showed the frame on the monitor.
        return GdiFlush() && rows > 0;
    }

    internal bool BlitTo(nint target, int width, int height)
    {
        if (!CanDraw(target, width, height)) return false;
        bool submitted = BitBlt(target, 0, 0, width, height, DC, 0, 0, 0x00cc0020);
        return GdiFlush() && submitted;
    }

    internal static bool CanDraw(nint dc, int width, int height) =>
        GetClipBox(dc, out var box) > 1 && box.Left < width && box.Top < height && box.Right > 0 && box.Bottom > 0;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("gdi32")] internal static extern int GetClipBox(nint dc, out Bounds rect);
    [DllImport("gdi32")] internal static extern int IntersectClipRect(nint dc, int left, int top, int right, int bottom);
    [DllImport("gdi32")] private static extern bool BitBlt(nint dc, int x, int y, int width, int height,
        nint source, int srcX, int srcY, uint operation);

    public void Dispose()
    {
        if (_previous != 0) SelectObject(DC, _previous);
        if (_bitmap != 0) DeleteObject(_bitmap);
        DeleteDC(DC);
    }

    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref Info info, uint use, out nint bits, nint section, uint offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern int StretchDIBits(nint dc, int x, int y, int w, int h,
        int sx, int sy, int sw, int sh, nint pixels, ref Info info, uint usage, uint op);
}
