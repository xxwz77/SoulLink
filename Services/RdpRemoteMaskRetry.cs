namespace SoulLink.Services;

// Evaluated by the existing mask refresh on the UI thread. No timers or retained views.
internal sealed class RdpRemoteMaskRetry
{
    private int _attempt;
    private long? _due;
    private long? _visibleSince;

    internal void ObserveVisible(long now)
    {
        if (_attempt == 0) return;
        _visibleSince ??= now;
        if (now - _visibleSince.Value >= 30000) Reset();
    }

    internal bool TryRestart(long now, bool hidden)
    {
        _visibleSince = null;
        if (!hidden || _attempt >= 3) return false;
        _due ??= now + (_attempt switch { 0 => 2000, 1 => 5000, _ => 15000 });
        if (now < _due.Value) return false;
        _due = null;
        _attempt++;
        return true;
    }

    internal void Reset()
    {
        _attempt = 0;
        _due = null;
        _visibleSince = null;
    }
}
