using System.Threading;

namespace SoulLink.Services;

// A remote-control program can produce screen positions without WM_INPUT. Keep
// the origin and the pending displacement private to one Windows RDP capture.
internal sealed class WindowsRdpLookMotion
{
    internal const int BatchMs = 8;
    internal const int RawPriorityMs = 32;
    private readonly Lock _gate = new();
    private (int X, int Y)? _last;
    private long _preferRawUntil, _postedAt;
    private int _dx, _dy;
    private bool _posted;

    internal void Raw(long now)
    {
        lock (_gate)
        {
            _preferRawUntil = now + RawPriorityMs;
            _last = null;
            _dx = _dy = 0;
        }
    }

    // True schedules a single drain. The low-level hook must not wait for the
    // dispatcher, reference a WPF control, clip the virtual path or send I/O.
    internal bool Move(int x, int y, long now)
    {
        lock (_gate)
        {
            if (now < _preferRawUntil) return false;
            var previous = _last;
            _last = (x, y);
            if (previous is not { } from) return false;
            _dx += x - from.X;
            _dy += y - from.Y;
            if (_posted || (_dx == 0 && _dy == 0)) return false;
            _postedAt = now;
            return _posted = true;
        }
    }

    internal (int X, int Y) Take(long now)
    {
        lock (_gate)
        {
            _posted = false;
            var result = (_dx, _dy);
            _dx = _dy = 0;
            if (now - _postedAt <= InputSnapshot<WindowsRdpLookMotion>.ExpiryMs) return result;
            _last = null;
            return default;
        }
    }
}
