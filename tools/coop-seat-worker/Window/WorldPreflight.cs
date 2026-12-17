using System.Diagnostics;

namespace SoulLink.CoopSeat;

// This task only backs out of recognized menus. No launch, login, revival, confirmation or route.
internal sealed class WorldPreflight
{
    private readonly ScreenRecovery recovery = new();
    private GameScreen? last;
    private long since;
    private bool loading;

    internal string? Step(IGameWindow game, GameScreen screen, long elapsed, Func<bool> exclusive, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen != last)
        {
            last = screen;
            since = elapsed;
            recovery.InterruptObservation();
        }
        if (screen == GameScreen.World) return "ready"; // caller has confirmed a fresh second frame
        if (screen is GameScreen.Updating or GameScreen.UpdateNotice) return "updating";
        if (screen == GameScreen.Loading) loading = true;
        if (screen is not (GameScreen.Loading or GameScreen.Unknown) && !ScreenInfo.CanClose(screen))
            return "manual";
        if (elapsed >= (loading ? 60_000 : 15_000) || (screen == GameScreen.Unknown && elapsed - since >= 15_000))
            return ScreenInfo.CanClose(screen) && elapsed - since >= 900 ? "menu-timeout" : "unconfirmed";
        if (ScreenInfo.CanClose(screen))
        {
            if (!exclusive()) throw new NavigationFailure("BetterGI 已重新启动，停止接管游戏");
            recovery.ReturnIfStable(game, screen, ct);
        }
        return null;
    }

    internal static async Task<string> RunAsync(GameWindow game, Action<string> progress, Func<bool> exclusive, CancellationToken ct)
    {
        using var screens = new GameScreens();
        using var door = new WorldEntry();
        var timer = Stopwatch.StartNew();
        var check = new WorldPreflight();
        while (timer.ElapsedMilliseconds < 61_000)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
            if (frame == null)
            {
                if (check.Step(game, GameScreen.Unknown, timer.ElapsedMilliseconds, exclusive, ct) is { } timeout) return timeout;
                await Task.Delay(450, ct);
                continue;
            }
            var screen = screens.Detect(game, frame, door);
            if (screen is GameScreen.Prompt or GameScreen.Unknown && screens.ReadRemoteLoginPrompt(game, frame, out _))
                return "manual";
            if (screen == GameScreen.World)
            {
                await Task.Delay(180, ct);
                using var next = GameVision.CaptureIfAvailable(game, fresh: true);
                if (next == null || screens.Detect(game, next, door) != GameScreen.World) screen = GameScreen.Unknown;
            }
            if (screen != check.last) progress(ScreenInfo.Describe(screen));
            if (check.Step(game, screen, timer.ElapsedMilliseconds, exclusive, ct) is { } outcome) return outcome;
            await Task.Delay(screen == GameScreen.Loading ? 750 : 450, ct);
        }
        return "unconfirmed";
    }
}
