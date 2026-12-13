using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed class ScreenRecovery(Func<GameScreen, Mat, string>? consult = null, Func<long>? clock = null)
{
    private const long EscalationMs = 12_000;
    private GameScreen? _previous;
    private long _since;
    private int _backs;
    private int _attempts;
    private bool _consulted;
    private bool _mayRetry;
    private readonly HashSet<GameScreen> _dismissed = [];
    internal static bool CanClose(GameScreen screen) => ScreenInfo.CanClose(screen);

    internal void InterruptObservation() => _previous = null;

    internal bool ReturnIfStable(IGameWindow game, GameScreen screen, CancellationToken ct, Mat? frame = null)
    {
        ct.ThrowIfCancellationRequested();
        long now = clock?.Invoke() ?? Environment.TickCount64;
        if (_previous != screen)
        {
            _previous = screen;
            _since = now;
            _consulted = _mayRetry = false;
            _attempts = 0;
            return false;
        }
        if (screen is GameScreen.World or GameScreen.Door or GameScreen.Loading or GameScreen.Login
            or GameScreen.Server or GameScreen.Verification or GameScreen.Updating or GameScreen.UpdateManual) return false;

        // No cross-module call on a normal return. The advisor can authorize only one final local retry.
        if (!_consulted && now - _since >= EscalationMs && consult != null && frame != null)
        {
            _consulted = true;
            _mayRetry = consult(screen, frame) == "back" && CanClose(screen);
            return false; // Always re-observe after a potentially slow consultation.
        }
        if (screen is (GameScreen.ExpiredItems or GameScreen.UpdateNotice) && !_dismissed.Contains(screen) && frame != null)
        {
            var words = game.ReadText(frame, new Rect(855, 595, 210, 315)).OrderBy(w => w.X).ToArray();
            if (string.Concat(words.Select(w => w.Text)).Replace(" ", "") is not ("确定" or "确认")) return false;
            int x = (words[0].X + words[^1].X + words[^1].Width) / 2;
            int y = words[0].Y + words[0].Height / 2;
            if (Math.Abs(x - 960) > 45 || y is < 610 or > 895 || words.Any(w => Math.Abs(w.Y - words[0].Y) > 12))
                return false;
            ct.ThrowIfCancellationRequested();
            _dismissed.Add(screen);
            game.Click(x, y);
            return true;
        }
        if (!CanClose(screen) || _backs >= 4 || (_attempts >= 2 && !_mayRetry)) return false;
        _mayRetry = false;
        ct.ThrowIfCancellationRequested();
        game.Press("Escape");
        _backs++;
        _attempts++;
        return true;
    }
}
