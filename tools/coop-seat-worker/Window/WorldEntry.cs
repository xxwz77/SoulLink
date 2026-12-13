using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Only the bottom-centre invitation on the door screen is actionable.
// The server picker ("进入游戏"), credentials and other dialogs are left to the user.
internal sealed class WorldEntry : DoorPrompt
{
    private Point? previous;
    private int clicks;
    private TimeSpan nextAttempt;
    internal bool Clicked => clicks > 0;

    internal void ResetObservation() => previous = null;

    internal bool TryOpen(IGameWindow game, Mat frame, TimeSpan elapsed, CancellationToken ct)
    {
        Observe(game, frame);
        return OpenObserved(game, elapsed, ct);
    }

    private bool OpenObserved(IGameWindow game, TimeSpan elapsed, CancellationToken ct)
    {
        if (clicks >= 2 || elapsed < nextAttempt) return false;
        var last = previous;
        previous = Observed;
        if (last is not { } a || previous is not { } b || Math.Abs(a.X - b.X) > 8 || Math.Abs(a.Y - b.Y) > 8)
            return false;
        ct.ThrowIfCancellationRequested();
        game.Click(b.X, b.Y);
        previous = null;
        clicks++;
        nextAttempt = elapsed + TimeSpan.FromSeconds(6);
        return true;
    }

    internal static async Task<GameWindow> WaitAsync(bool launching, Action<string> update, CancellationToken ct, Func<GameScreen, OpenCvSharp.Mat, string>? consult = null)
    {
        var watch = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(launching ? 180 : 20);
        var recovery = new ScreenRecovery(consult);
        var updates = new ResourceUpdateWait();
        using var screens = new GameScreens();
        using var door = new WorldEntry();
        int retries = 0;
        GameWindow? game = null;
        string? last = null;
        void Status(string message)
        {
            if (last == message) return;
            last = message;
            update(message);
        }
        try
        {
            Status("等待原神前台窗口");
            while (watch.Elapsed < limit)
            {
                ct.ThrowIfCancellationRequested();
                Mat? frame = null;
                try
                {
                    game ??= new GameWindow(ct);
                    frame = game.Capture();
                    retries = 0;
                }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    game?.Dispose();
                    game = null;
                    if (++retries > 3) throw new NavigationFailure($"窗口采集失败 0x{error.HResult:X8}");
                    door.ResetObservation();
                    recovery = new ScreenRecovery(consult);
                    updates.Hold(GameScreen.Unknown, Environment.TickCount64);
                    Status($"重新建立原神窗口采集 {retries}/3 · 0x{error.HResult:X8}");
                }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException)
                {
                    game?.Dispose();
                    game = null;
                    door.ResetObservation();
                    recovery = new ScreenRecovery(consult);
                    updates.Hold(GameScreen.Unknown, Environment.TickCount64);
                    Status(error is TimeoutException ? "等待原神窗口画面" : "请保持原神窗口在前台");
                }
                if (frame != null && game != null)
                {
                    using (frame)
                    {
                        var screen = screens.Detect(game, frame, door);
                        if (updates.Hold(screen, Environment.TickCount64))
                        {
                            door.ResetObservation();
                            recovery = new ScreenRecovery(consult);
                            limit = watch.Elapsed + TimeSpan.FromSeconds(180);
                            Status(ScreenInfo.Describe(GameScreen.Updating));
                            await Task.Delay(1400, ct);
                            continue;
                        }
                        if (screen != GameScreen.Door) door.ResetObservation();
                        if (screen == GameScreen.Fallen && screens.ReviveButton is { } button)
                        {
                            if (!await Revival.TryAsync(game, button, Status, ct)) continue;
                            screen = GameScreen.World;
                        }
                        if (screen == GameScreen.World)
                        {
                            recovery.InterruptObservation();
                            if (!await screens.ConfirmWorldAsync(game, ct)) continue;
                            Status("已进入世界");
                            game.ReportScreen = update;
                            game.Consult = consult;
                            var ready = game;
                            game = null;
                            return ready;
                        }
                        if (screen is GameScreen.Login or GameScreen.Server or GameScreen.Verification or GameScreen.Loading or GameScreen.UpdateManual or GameScreen.UpdateNotice)
                            limit = TimeSpan.FromSeconds(Math.Max(180, limit.TotalSeconds));
                        if (!door.Clicked || screen is not (GameScreen.Unknown or GameScreen.Door))
                            Status(ScreenInfo.Describe(screen));
                        if (recovery.ReturnIfStable(game, screen, ct, frame))
                        {
                            Status($"正在从{ScreenInfo.Describe(screen)}返回主界面");
                            await Task.Delay(300, ct);
                        }
                        if (screen == GameScreen.Door && door.OpenObserved(game, watch.Elapsed, ct))
                        {
                            Status("已点击进入，等待世界加载");
                            // An already running client may still be on the door screen.
                            limit = watch.Elapsed + TimeSpan.FromSeconds(180);
                        }
                    }
                }
                await Task.Delay(game == null || door.Clicked ? 900 : 550, ct);
            }
            throw new TimeoutException();
        }
        finally { game?.Dispose(); }
    }
}
