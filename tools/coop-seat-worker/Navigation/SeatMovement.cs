namespace SoulLink.CoopSeat;

// A route owns its movement keys. A stalled capture must not leave them held.
internal sealed class SeatMovement : IDisposable
{
    private readonly IGameWindow _game;
    private CancellationTokenSource _deadline = new();
    private CancellationTokenRegistration _release;
    private string? _first, _second;
    private bool _sprinting;
    public bool Moving => _first != null && !_deadline.IsCancellationRequested;
    internal string Keys => Moving ? _first + _second : "stop";
    public bool Advancing => _first == "W" && _second == null;
    public bool Forward => Advancing && !_sprinting;

    public SeatMovement(IGameWindow game)
    {
        _game = game;
        _release = _deadline.Token.Register(game.ReleaseAll);
    }

    private long? lastDash;

    public void HoldForward(string mode, double distance, long now) =>
        HoldTravel("W", null, mode, distance, now);

    public void HoldTravel(string first, string? second, string mode, double distance, long now)
    {
        // BGI's 2048 map uses two image pixels per world unit. Keep the
        // cooldown across transit points, and release the mouse independently of W.
        bool sprint = mode == "continuous" || mode == "run" && distance > 10;
        if (mode == "dash" && distance > 17.5)
        {
            if (lastDash == null || now - lastDash.Value >= 1000) lastDash = now;
            sprint = now - lastDash.Value < 85;
        }
        Hold(first, second, sprint);
    }

    public void Hold(string first, string? second, bool sprint)
    {
        CheckDeadline();
        _deadline.CancelAfter(600);
        if (_sprinting && !sprint)
        {
            _game.MouseUp("right");
            _sprinting = false;
        }
        if (_second != null && _second != second && _second != first) _game.KeyUp(_second);
        if (_first != null && _first != first && _first != second) _game.KeyUp(_first);
        if (first != _first && first != _second) _game.KeyDown(first);
        if (second != null && second != _first && second != _second) _game.KeyDown(second);
        _first = first;
        _second = second;
        if (sprint && !_sprinting)
        {
            _game.MouseDown("right");
            _sprinting = true;
        }
        CheckDeadline();
    }

    public void Stop()
    {
        _deadline.CancelAfter(Timeout.Infinite);
        if (_sprinting) _game.MouseUp("right");
        if (_second != null) _game.KeyUp(_second);
        if (_first != null) _game.KeyUp(_first);
        _first = _second = null;
        _sprinting = false;
    }

    public void CheckDeadline()
    {
        if (_deadline.IsCancellationRequested)
            throw new NavigationFailure("移动期间定位超时，已松开按键");
    }

    internal bool RecoverFromStall()
    {
        if (!_deadline.IsCancellationRequested) return false;
        // Join the watchdog before allowing another key press. The failed sample
        // has no authority to move the character until a new position is read.
        _release.Dispose();
        _deadline.Dispose();
        _first = _second = null;
        _sprinting = false;
        _deadline = new();
        _release = _deadline.Token.Register(_game.ReleaseAll);
        return true;
    }

    public void Dispose()
    {
        _release.Dispose();
        try { Stop(); }
        finally { _deadline.Dispose(); }
    }
}
