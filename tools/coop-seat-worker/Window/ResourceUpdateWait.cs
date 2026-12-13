namespace SoulLink.CoopSeat;

// Each recovery owns a separate guard. Missing OCR is never evidence that an update finished.
internal sealed class ResourceUpdateWait
{
    private long? _started;
    private long _spent;
    private int _clear;
    internal bool Active => _started.HasValue;
    internal bool Hold(GameScreen screen, long now)
    {
        if (screen == GameScreen.Updating) _started ??= now;
        if (_started is not { } started) return false;
        if (_spent + now - started >= 3_600_000) throw new TimeoutException("游戏资源更新等待超时。");
        _clear = screen is GameScreen.World or GameScreen.Login or GameScreen.Verification or GameScreen.Door
            or GameScreen.Server or GameScreen.Inventory or GameScreen.Map or GameScreen.UpdateNotice or GameScreen.UpdateManual
            ? _clear + 1 : 0;
        if (_clear >= 2)
        {
            _spent += now - started;
            _started = null;
            _clear = 0;
        }
        return true;
    }
}
