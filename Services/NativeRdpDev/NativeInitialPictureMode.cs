using SoulLink.Models;

namespace SoulLink.Services;

internal sealed class NativeInitialPictureMode
{
    private const long DelayMilliseconds = 10000;
    private (long Generation, int Attempt)? _connection;
    private long? _paintedAt;
    private DevGraphicsMode _mode;
    private bool _consumed;

    internal bool PendingAuto => !_consumed && _mode == DevGraphicsMode.Auto;

    internal void Begin(long generation, int attempt, RdpRenderMode configured)
    {
        if (_connection == (generation, attempt)) return;
        _connection = (generation, attempt);
        _paintedAt = null;
        _consumed = false;
        _mode = configured switch
        {
            RdpRenderMode.Auto => DevGraphicsMode.Auto,
            RdpRenderMode.Off => DevGraphicsMode.Hidden,
            RdpRenderMode.Reduced => DevGraphicsMode.Reduced,
            _ => DevGraphicsMode.Normal
        };
    }

    internal void Cancel() => _consumed = true;

    internal DevGraphicsMode? Observe(bool painted, long now)
    {
        if (_consumed || !painted || _mode == DevGraphicsMode.Normal) return null;
        _paintedAt ??= now;
        // Auto can start its own idle checks as soon as the first frame is shown.
        // Keep the startup grace period for modes that immediately reduce or hide the picture.
        if (_mode != DevGraphicsMode.Auto && now - _paintedAt.Value < DelayMilliseconds) return null;
        _consumed = true;
        return _mode;
    }
}
