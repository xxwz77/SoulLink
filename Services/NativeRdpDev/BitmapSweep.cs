using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

// A bitmap update may contain only a few rectangles of the next desktop image.
// This is a presentation hint, never evidence of transport identity or input readiness.
internal enum BitmapBoundary { Complete, Building, PreviousComplete }

internal sealed class BitmapSweep
{
    private const int Rows = 64, Columns = 32;
    private readonly uint[] _samples = new uint[Rows * Columns];
    private readonly int[] _x = new int[Columns];
    private int _width, _height, _top, _bottom, _steps, _quietMs;
    private uint _tail, _headColumns, _bandColumns;
    private bool _split;
    private ulong _covered, _headRows;
    private long _last, _motionUntil, _minorUntil;

    internal void Reset()
    {
        _width = _height = 0;
        _motionUntil = 0;
        Finish();
    }

    internal void Finish()
    {
        _steps = 0;
        _tail = 0;
        _headColumns = 0;
        _bandColumns = 0;
        _split = false;
        _headRows = _covered = 0;
        _minorUntil = 0;
    }

    // Only a quiet interval can finish a partial update. A slow but progressing sweep
    // must not be interrupted by an absolute deadline measured from its first band.
    internal bool Waiting(long now) => _steps > 0 ? now - _last < _quietMs : now < _minorUntil;

    internal BitmapBoundary Observe(ReadOnlySpan<byte> pixels, int width, int height, long now)
    {
        if (width < 128 || height < 128 || pixels.Length != (long)width * height * 4)
        {
            Reset();
            return BitmapBoundary.Complete;
        }
        bool baseline = _width != width || _height != height;
        if (baseline)
        {
            _width = width;
            _height = height;
            for (int col = 0; col < Columns; col++) _x[col] = (2 * col + 1) * width / (2 * Columns);
        }

        bool moving = now < _motionUntil;
        var bgra = MemoryMarshal.Cast<byte, uint>(pixels);
        ulong rows = 0;
        uint tail = 0, columns = 0;
        int widest = 0, touched = 0;
        for (int row = 0; row < Rows; row++)
        {
            int origin = (2 * row + 1) * height / (2 * Rows) * width;
            uint changed = 0;
            for (int col = 0; col < Columns; col++)
            {
                uint pixel = bgra[origin + _x[col]] & 0xffffff;
                ref uint old = ref _samples[row * Columns + col];
                if (old != pixel) changed |= 1u << col;
                old = pixel;
            }
            int count = BitOperations.PopCount(changed);
            touched += count;
            if (row == Rows - 1) tail = changed;
            if (count == 0) continue;
            rows |= 1UL << row;
            columns |= changed;
            widest = Math.Max(widest, count);
        }
        if (baseline)
        {
            _motionUntil = 0;
            Finish();
            return BitmapBoundary.Complete;
        }
        // A blinking caret / moving pointer should not renew an unrelated pending
        // sweep forever. Keep narrow tiles spanning several sampling rows.
        if (rows == 0 || widest < 4 && BitOperations.PopCount(rows) <= 2)
        {
            // Static HUD tiles can arrive before the moving center of the picture.
            // Keep the last complete image for one short burst, without sliding the deadline.
            if (_steps == 0 && moving && _minorUntil == 0) _minorUntil = now + 68;
            if (Waiting(now)) return BitmapBoundary.Building;
            _motionUntil = 0;
            Finish();
            return BitmapBoundary.Complete;
        }

        int top = BitOperations.TrailingZeroCount(rows), bottom = Rows - 1 - BitOperations.LeadingZeroCount(rows);
        // The same native poll can contain the old bottom and the next top.
        // A gap between these strips is not a full-height repaint.
        int headEnd = top;
        bool wrapped = top < 10 && bottom >= Rows - 8 && BitOperations.PopCount(rows) < Rows - 8 &&
            HasMiddleGap(rows, top, bottom, out headEnd);
        if (wrapped)
        {
            bottom = headEnd;
            rows &= (1UL << (headEnd + 1)) - 1;
            tail = 0;
        }

        bool prior = _steps > 0;
        bool expired = prior && !Waiting(now);
        // The next band can reuse every column of a short first band. It is
        // only a redraw of the head if some of its rows are repeated as well.
        bool overlapsHead = (_headColumns & columns) != 0 && (_headRows & rows) != 0;
        bool newTop = top < 4 && bottom < Rows / 3 && _bottom >= Rows / 2 &&
            (columns & 0xf) != 0 && (top <= _top + 1 || overlapsHead);
        // A stationary overlay can hide the start of the next sweep. An earlier
        // band being redrawn after reaching the tail is different from filling
        // a previously missing band, which has no overlap with received rows.
        bool returned = _bottom >= Rows * 3 / 4 && bottom + 6 < _bottom &&
            BitOperations.PopCount(rows & _covered) >= 3;
        bool restart = prior && (expired || wrapped || newTop || returned || overlapsHead &&
            ((top + 4 < _bottom && top <= _top + 6) ||
             (top <= _top + 1 && bottom <= _bottom + 1 && widest >= Columns / 3)));
        // If the tail arrived only now, the previous buffer is missing that tail.
        // Neither side of this poll is a complete snapshot.
        // Repeated separated regions with nothing in between are also normal
        // desktop activity (two independently animated toolbars, for example).
        bool previousReady = restart && (wrapped ? _split && _steps == 1 : top <= _bottom &&
            !HasMiddleGap(_covered, _top, _bottom, out _) &&
            (_bottom != Rows - 1 || _tail == uint.MaxValue) && (
            expired || _bottom >= Rows * 3 / 4 || (_steps > 1 && _bottom > _top + 12) ||
            (bottom <= _bottom + 1 && top == _top)));
        if (restart) Finish();

        // Small local changes (caret, clock, mouse hover) should not wait for a sweep.
        // A fixed overlay may leave just a narrow left-edge tile below it.
        bool firstTile = bottom > top && (touched >= 12 ||
            top < Rows / 3 && ((columns & 0xf) != 0 || widest >= 2 && BitOperations.PopCount(rows) >= 3) ||
            (columns & 1) != 0 && widest >= 2 && BitOperations.PopCount(rows) >= 4);
        if (_steps == 0 && !wrapped && !firstTile && !moving && (widest < Columns / 3 || top > Rows / 3))
            return BitmapBoundary.Complete;
        if (_steps == 0)
        {
            _split = wrapped;
            _top = top;
            _bottom = bottom;
            _tail = 0;
            _quietMs = !moving && top > Rows / 3 ? 34 : 68;
        }
        else
        {
            // A status indicator animating inside an already received band
            // must not hold back the entire picture on every input poll.
            if (bottom <= _bottom && (rows & ~_covered) == 0 &&
                (columns & ~_bandColumns) == 0 && (tail & ~_tail) == 0)
                return BitmapBoundary.Building;
            if (bottom > _bottom) _bandColumns = 0;
            _quietMs = Math.Clamp((int)(now - _last) * 3 + 12, 48, 125);
            _bottom = Math.Max(bottom, _bottom);
        }
        _steps++;
        _bandColumns |= columns;
        _covered |= rows;
        if (BitOperations.PopCount(_covered) >= Rows / 3 && (widest >= Columns / 4 || _steps > 2))
            _motionUntil = now + 145;
        if (top <= _top + 1)
        {
            _headRows |= rows;
            _headColumns |= columns;
        }
        _last = now;
        _tail |= tail;
        // A staircase can touch the bottom on the left before the last tiles arrive.
        if (_bottom == Rows - 1 && _tail == uint.MaxValue &&
            !HasMiddleGap(_covered, _top, _bottom, out _))
        {
            Finish();
            return BitmapBoundary.Complete;
        }
        return previousReady ? BitmapBoundary.PreviousComplete : BitmapBoundary.Building;
    }

    private static bool HasMiddleGap(ulong rows, int top, int bottom, out int headEnd)
    {
        headEnd = top;
        for (int i = top + 1; i < bottom; i++)
        {
            if ((rows & (1UL << i)) == 0)
            {
                if (i - headEnd >= 6) return true;
            }
            else headEnd = i;
        }
        return false;
    }
}
