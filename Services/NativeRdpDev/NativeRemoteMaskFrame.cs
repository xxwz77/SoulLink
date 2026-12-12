using System;
using Marker = SoulLink.Services.RdpRemoteMaskSession.Marker;

namespace SoulLink.Services;

internal enum NativeRemoteMaskFrameState { Off, Waiting, Presented, TimedOut }

internal sealed class NativeRemoteMaskFrameWindow
{
    private const long PreparationBudgetMs = 3000, FrameBudgetMs = 8000;
    private bool _visible, _hasMarker, _retriedInForeground;

    internal NativeRemoteMaskFrameState State { get; private set; }
    internal long Started { get; private set; }
    internal long Deadline { get; private set; }
    internal bool ConcealUnconfirmed { get; private set; }
    internal bool ReadyForBackgroundPause => !_visible && _hasMarker && State == NativeRemoteMaskFrameState.TimedOut;
    internal bool CanRequestRepaint(long now, long previousRepaint) =>
        State == NativeRemoteMaskFrameState.Waiting && _hasMarker && Deadline > now && previousRepaint < Started;
    internal bool ConfirmsGpuFrame(long now, long repaintAt, long committedAt) =>
        State == NativeRemoteMaskFrameState.Waiting && _hasMarker && Deadline > now &&
        repaintAt >= Started && now - repaintAt >= 350 && committedAt > repaintAt && committedAt <= now;

    internal void Begin(long now, bool visible)
    {
        _visible = visible;
        _hasMarker = _retriedInForeground = false;
        ConcealUnconfirmed = !visible;
        State = NativeRemoteMaskFrameState.Waiting;
        Started = now;
        Deadline = now + PreparationBudgetMs;
    }

    internal void ChangeMarker(long now, bool hasMarker)
    {
        if (!_visible || State == NativeRemoteMaskFrameState.Presented) ConcealUnconfirmed = true;
        _retriedInForeground = false;
        _hasMarker = hasMarker;
        State = NativeRemoteMaskFrameState.Waiting;
        Started = now;
        Deadline = hasMarker ? now + FrameBudgetMs : 0;
    }

    internal bool ObserveVisibility(long now, bool visible)
    {
        if (_visible == visible) return false;
        _visible = visible;
        if (State is NativeRemoteMaskFrameState.Off or NativeRemoteMaskFrameState.Presented) return false;
        ConcealUnconfirmed = true;
        // Focus churn must not extend an active retry. Once it expires, a later
        // foreground transition can request a fresh frame for the same helper.
        if (!visible || !_hasMarker || (_retriedInForeground && Deadline > now)) return false;
        _retriedInForeground = true;
        State = NativeRemoteMaskFrameState.Waiting;
        Started = now;
        Deadline = now + FrameBudgetMs;
        return true;
    }

    internal void ObserveFrame(long now, bool presented)
    {
        if (State != NativeRemoteMaskFrameState.Waiting) return;
        if (_hasMarker && presented && Deadline > now)
        {
            State = NativeRemoteMaskFrameState.Presented;
            ConcealUnconfirmed = false;
            Deadline = 0;
        }
        else if (Deadline != 0 && now >= Deadline)
        {
            Deadline = 0;
            if (_hasMarker) State = NativeRemoteMaskFrameState.TimedOut;
        }
    }

    internal void Reset()
    {
        State = NativeRemoteMaskFrameState.Off;
        Started = Deadline = 0;
        _visible = _hasMarker = _retriedInForeground = ConcealUnconfirmed = false;
    }
}

internal sealed class NativeRemoteMaskFrameCadence
{
    private const long SampleIntervalMs = 250;
    private readonly object _gate = new();
    private long _deadline, _nextSample;

    internal long Deadline => System.Threading.Volatile.Read(ref _deadline);
    internal bool Active(long now) => Deadline > now;

    internal void Set(long deadline)
    {
        lock (_gate)
        {
            if (_deadline == deadline) return;
            _nextSample = 0;
            System.Threading.Volatile.Write(ref _deadline, deadline);
        }
    }

    internal bool TrySample(long now)
    {
        if (!Active(now)) return false;
        lock (_gate)
        {
            if (_deadline <= now || _nextSample > now) return false;
            _nextSample = now + SampleIntervalMs;
            return true;
        }
    }
}

internal sealed class NativeRemoteMaskFrame
{
    private const int CellSize = 8, Cells = 10;
    // The helper locates the marker six pixels below the virtual desktop's top.
    // Its X may vary with monitor arrangement. Keep just that one committed row.
    private const int MarkerTop = 6, CachedRow = MarkerTop + CellSize / 2;
    private readonly object _gate = new();
    private bool _capturing, _presented;
    private Marker? _marker;
    private byte[]? _row;
    private int _rowWidth;
    private Marker? _appearance;

    internal bool Presented { get { lock (_gate) return _presented; } }

    internal void SetCapture(bool capture)
    {
        lock (_gate)
        {
            if (_capturing == capture) return;
            _capturing = capture;
            _presented = false;
            _marker = null;
            _appearance = null;
            _rowWidth = 0;
        }
    }

    internal void SetMarker(Marker? marker)
    {
        lock (_gate)
        {
            if (!_capturing || _marker == marker) return;
            _marker = marker;
            // The fixed image may have arrived before its helper's pipe reply.
            // Check only the latest front buffer sampled for this capture.
            _presented = marker is { X: < 0 } ? MatchesAppearance(marker, _appearance) : marker is { Y: MarkerTop } && _rowWidth > 0 && Matches(marker, _rowWidth, _row!);
        }
    }

    internal void ObserveCommitted(int width, int height, int stride, ReadOnlySpan<byte> pixels)
    {
        lock (_gate)
        {
            if (!_capturing || width <= 0 || height <= 0 || stride < (long)width * 4 ||
                pixels.Length < (long)height * stride) return;
            if (_presented) return;
            _appearance=SampleAppearance(width,height,stride,pixels);
            if (_marker is { X: < 0 } sample)
            {
                _presented=MatchesAppearance(sample,_appearance);
                return;
            }
            _rowWidth = 0;
            if (height > CachedRow)
            {
                int bytes = width * 4;
                if (_row == null || _row.Length < bytes) _row = new byte[bytes];
                pixels.Slice(CachedRow * stride, bytes).CopyTo(_row);
                _rowWidth = width;
            }
            if (_presented || _marker is not { } marker || marker.Y < 0 || marker.Y > height - CellSize) return;
            int row = (marker.Y + CellSize / 2) * stride;
            _presented = Matches(marker, width, pixels.Slice(row, width * 4));
        }
    }

    private static Marker? SampleAppearance(int width,int height,int stride,ReadOnlySpan<byte> pixels)
    {
        if (width<18 || height<12) return null;
        Span<int> colors=stackalloc int[3];
        for (int i=0;i<3;i++)
        {
            int x=width*(2*i+1)/6, y=height/4;
            int r=0,g=0,b=0;
            for (int dy=-2;dy<=2;dy++)
                for (int dx=-2;dx<=2;dx++)
                {
                    var offset=(y+dy)*stride+(x+dx)*4;
                    b+=pixels[offset]; g+=pixels[offset+1]; r+=pixels[offset+2];
                }
            colors[i]=((r/25)<<16)|((g/25)<<8)|(b/25);
        }
        int last=colors[2];
        return new(~colors[0], colors[1], (byte)((77*(last>>16)+150*((last>>8)&255)+29*(last&255))>>8));
    }

    private static bool MatchesAppearance(Marker expected,Marker? actual)
    {
        static bool Close(int a,int b)
        {
            for (int shift=0;shift<=16;shift+=8)
                if (Math.Abs(((a>>shift)&255)-((b>>shift)&255))>14) return false;
            return true;
        }
        return actual!=null && Close(~expected.X,~actual.X) && Close(expected.Y,actual.Y) &&
            Math.Abs(expected.Nonce-actual.Nonce)<=14;
    }

    private static bool Matches(Marker marker, int width, ReadOnlySpan<byte> row)
    {
        if (marker.X < 0 || marker.X > width - CellSize * Cells) return false;
        for (int cell = 0; cell < Cells; cell++)
        {
            int center = marker.X + (cell * CellSize) + CellSize / 2;
            int sum = 0;
            for (int dx = -1; dx <= 1; dx++)
            {
                int pixel = (center + dx) * 4;
                sum += (77 * row[pixel + 2] + 150 * row[pixel + 1] + 29 * row[pixel]) >> 8;
            }
            int luminance = sum / 3;
            bool light = cell == 1 || cell >= 2 && (marker.Nonce & (1 << (cell - 2))) != 0;
            if (light ? luminance is < 73 or > 132 : luminance is < 16 or > 64) return false;
        }
        return true;
    }
}
