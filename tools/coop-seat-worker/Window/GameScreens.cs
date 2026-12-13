using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Classify only at task boundaries and on recovery, never on a background timer.
internal sealed class GameScreens : IDisposable
{
    private readonly GameHud _hud = new();
    private readonly GameTemplates _map = new(AppContext.BaseDirectory);
    private readonly Dictionary<string, Mat> _images = new();

    private bool Has(Mat frame, string name, Rect area, double threshold = 0.86)
    {
        if (name == "MapCloseButtonWhite" && area.X == GameTemplates.MapClose.X)
            return _map.Find(frame, "MapCloseButtonWhite.png", GameTemplates.MapClose, minimum: 0.85) != null;
        if (!_images.TryGetValue(name, out var image))
            _images[name] = image = GameVision.Load("RecognitionObject", name + ".png");
        return GameVision.Match(frame, image, area, threshold) is not null;
    }

    internal Point? ReviveButton { get; private set; }

    internal GameScreen Detect(IGameFrame game, Mat frame, DoorPrompt? door = null, bool? knownHud = null)
    {
        ReviveButton = null;
        bool? hud = knownHud;
        bool World() => hud ??= _hud.Visible(frame);
        return ScreenRules.Detect(
            (name, area, threshold) => name == "MainUI" ? World() : Has(frame, name, Convert(area), threshold),
            () => _map.Slider(frame) != null, () => door?.Observe(game, frame) is not null,
            area => string.Concat(game.ReadText(frame, Convert(area)).Select(word => word.Text)).Replace(" ", ""),
            () => !World() && (ReviveButton = Revival.Find(game, frame)) != null);

        static Rect Convert(ScreenRules.Area area) => new(area.X, area.Y, area.Width, area.Height);
    }

    // Called only at a transition, never inside the movement loop.
    internal async Task<bool> ConfirmWorldAsync(IGameWindow game, CancellationToken ct)
    {
        await Task.Delay(180, ct);
        using var next = GameVision.CaptureIfAvailable(game);
        return next is not null && Detect(game, next) == GameScreen.World;
    }

    internal async Task WaitForWorldAsync(IGameWindow game, Action<string>? report,
        Func<GameScreen, Mat, string>? consult, CancellationToken ct, TimeSpan? limit = null)
    {
        var recovery = new ScreenRecovery(consult);
        var updates = new ResourceUpdateWait();
        GameScreen? previous = null;
        GameScreen? reported = null;
        long started = Environment.TickCount64;
        long? hudMissingSince = null;
        double budget = limit?.TotalMilliseconds ?? 18_000;
        while (Environment.TickCount64 - started < budget)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game);
            long now = Environment.TickCount64;
            if (frame is null)
            {
                previous = null;
                recovery.InterruptObservation();
                hudMissingSince ??= now;
                if (updates.Active)
                {
                    updates.Hold(GameScreen.Unknown, now);
                    started = now;
                }
                await Task.Delay(updates.Active ? 1400 : 400, ct).ConfigureAwait(false);
                continue;
            }

            bool hud = _hud.Visible(frame);
            hudMissingSince = hud ? null : hudMissingSince ?? now;
            if (!updates.Active && hudMissingSince is long missing && now - missing < 700)
            {
                // Transitions can briefly hide the HUD. Wait using only small template checks.
                previous = null;
                recovery.InterruptObservation();
                await Task.Delay(250, ct).ConfigureAwait(false);
                continue;
            }

            var screen = Detect(game, frame, knownHud: hud);
            if (updates.Hold(screen, now))
            {
                Status(GameScreen.Updating);
                previous = null;
                recovery.InterruptObservation();
                started = now;
                await Task.Delay(1400, ct).ConfigureAwait(false);
                continue;
            }
            if (screen == GameScreen.World)
            {
                if (previous == GameScreen.World) return;
                previous = screen;
                recovery.InterruptObservation();
                await Task.Delay(180, ct).ConfigureAwait(false);
                continue;
            }
            previous = screen;
            Status(screen);
            if (screen == GameScreen.Fallen && ReviveButton is { } button &&
                await Revival.TryAsync(game, button, report, ct).ConfigureAwait(false)) return;

            bool closed = recovery.ReturnIfStable(game, screen, ct, frame);
            int interval = closed ? 850 : screen is GameScreen.Unknown or GameScreen.Loading ? 750 : 450;
            await Task.Delay(interval, ct).ConfigureAwait(false);
        }
        throw new NavigationFailure("未能确认返回原神主界面");

        void Status(GameScreen screen)
        {
            if (reported == screen) return;
            reported = screen;
            report?.Invoke(ScreenInfo.Describe(screen));
        }
    }

    public void Dispose()
    {
        _hud.Dispose();
        _map.Dispose();
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear();
    }
}
