namespace SoulLink.Services;

// Sample cumulative counters on the UI heartbeat. A static desktop and an
// intentionally suppressed presenter provide no evidence of a local stall.
internal struct RdpLocalFrameStall
{
    private nint _window;
    private long _received, _presented, _lastSample, _lastProgress;
    private int _intervals;
    internal bool Stalled { get; private set; }

    internal void Suspend()
    {
        // Hidden time cannot establish a stall or prove that it ended.
        if (!Stalled) this = default;
    }

    internal void Observe(nint window, long received, long presented, long now)
    {
        if (window == 0 || received <= 0 || presented <= 0)
        {
            this = default;
            return;
        }
        if (_window != window || _presented != presented || received < _received)
        {
            this = default;
            _window = window;
            _lastProgress = now;
        }
        else if (!Stalled)
        {
            if (received == _received || now <= _lastSample || now - _lastSample > 2500)
            {
                _intervals = 0;
                _lastProgress = now;
            }
            else if (++_intervals >= 3 && now - _lastProgress >= 2500)
                Stalled = true;
        }
        _lastSample = now;
        _received = received;
        _presented = presented;
    }
}
