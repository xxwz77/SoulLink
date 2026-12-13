namespace SoulLink.CoopSeat;

// One path node owns its movement keys. A stalled capture must not leave them held.
internal sealed class SeatMovement : IDisposable
{
    private readonly IGameWindow _game;
    private readonly CancellationTokenSource _deadline = new();
    private readonly CancellationTokenRegistration _release;
    private string? _first, _second;
    private bool _sprinting;
    public bool Forward => _first == "W" && _second == null && !_sprinting;

    public SeatMovement(IGameWindow game)
    {
        _game = game;
        _release = _deadline.Token.Register(game.ReleaseAll);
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

    public void Dispose()
    {
        _release.Dispose();
        try { Stop(); }
        finally { _deadline.Dispose(); }
    }
}
