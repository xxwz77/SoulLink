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
        if (clicks >= 5 || elapsed < nextAttempt) return false;
        var last = previous;
        previous = Observed;
        if (last is not { } a || previous is not { } b || Math.Abs(a.X - b.X) > 8 || Math.Abs(a.Y - b.Y) > 8)
            return false;
        ct.ThrowIfCancellationRequested();
        game.Click(b.X, b.Y);
        previous = null;
        clicks++;
        nextAttempt = elapsed + TimeSpan.FromSeconds(Math.Min(30, 6 << (clicks - 1)));
        return true;
    }

    internal static async Task<GameWindow> WaitAsync(bool launching, Action<string> update, CancellationToken ct, Func<bool> exclusive, Func<GameScreen, OpenCvSharp.Mat, string>? consult = null, bool soloRecovery = false,
        Func<GameWindow, Task>? remoteLogin = null, uint? beforeStart = null)
    {
        var watch = Stopwatch.StartNew();
        // A process found on entry can still be in the middle of a cold start.
        var limit = TimeSpan.FromMinutes(5);
        var recovery = new ScreenRecovery(consult);
        var updates = new ResourceUpdateWait();
        using var screens = new GameScreens();
        using var door = new WorldEntry();
        int retries = 0, poll = launching ? 900 : 550;
        string? lastCaptureError = null;
        bool receivedFrame = false;
        var startup = new GameWindow.StartupActivation(exclusive, () => limit - watch.Elapsed > TimeSpan.FromSeconds(7), update, beforeStart);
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
                    game ??= new GameWindow(ct, receivedFrame ? null : startup);
                    frame = game.Capture();
                }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (error is NavigationFailure { ReasonCode: "bettergi-running" }) throw;
                    bool bound = game != null;
                    game?.Dispose();
                    game = null;
                    door.ResetObservation();
                    recovery = new ScreenRecovery(consult);
                    updates.Hold(GameScreen.Unknown, Environment.TickCount64);
                    if (error is WindowCaptureFailure or System.Runtime.InteropServices.COMException)
                    {
                        lastCaptureError = error is WindowCaptureFailure capture ? capture.Detail : $"窗口采集 · 0x{error.HResult:X8}";
                        if (error is WindowCaptureFailure { Retryable: false })
                            throw new NavigationFailure($"窗口采集失败 · {lastCaptureError}");
                        Status($"正在重建窗口采集 · 0x{error.HResult:X8}");
                    }
                    else
                    {
                        lastCaptureError = null;
                        Status(error switch
                        {
                            TimeoutException => "等待原神窗口画面",
                            NavigationFailure { ReasonCode: "window-minimized" } => "原神窗口已最小化，等待还原",
                            NavigationFailure { ReasonCode: "window-keyboard" } => "原神窗口尚未获得键盘焦点",
                            NavigationFailure => "请保持原神窗口在前台",
                            _ when !bound => "等待本会话唯一可验证的原神窗口",
                            _ => "等待原神窗口尺寸稳定（16:9）"
                        });
                    }
                    // Cold startup may recreate the window several times. Use the remaining
                    // entry budget and release all capture resources between attempts.
                    int delay = Math.Min(3000, 750 * ++retries);
                    await Task.Delay(Math.Clamp((int)(limit - watch.Elapsed).TotalMilliseconds, 0, delay), ct);
                    continue;
                }
                if (frame != null && game != null)
                {
                    using (frame)
                    {
                        if (watch.Elapsed >= limit) break;
                        if (!receivedFrame || retries != 0) Status("已收到原神窗口画面");
                        receivedFrame = true;
                        lastCaptureError = null;
                        retries = 0;
                        var screen = screens.Detect(game, frame, door);
                        if (remoteLogin != null && screen is GameScreen.Prompt or GameScreen.Unknown &&
                            screens.ReadRemoteLoginPrompt(game, frame, out _))
                        {
                            await remoteLogin(game);
                            throw new InvalidOperationException("已交回联机调度");
                        }
                        if (soloRecovery && !game.NeedsStatue && screen != GameScreen.World &&
                            screen != GameScreen.Door && screen != GameScreen.Updating && screen != GameScreen.Loading &&
                            Revival.ItemPrompt(game, frame))
                        {
                            await Task.Delay(150, ct);
                            using var check = game.CaptureFresh();
                            if (!Revival.ItemPrompt(game, check)) continue;
                            ct.ThrowIfCancellationRequested();
                            game.Press("Escape");
                            game.NeedsStatue = true;
                            Status("已取消道具复苏，等待前往明蕴镇神像");
                            await Task.Delay(350, ct);
                            continue;
                        }
                        poll = screen == GameScreen.Door ? 550 :
                            watch.Elapsed.TotalSeconds >= 15 ? 1700 : door.Clicked ? 900 : 550;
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
                        if (!door.Clicked || screen is not (GameScreen.Unknown or GameScreen.Door))
                            Status(ScreenInfo.Describe(screen));
                        if (recovery.ReturnIfStable(game, screen, ct, frame))
                        {
                            Status($"正在从{ScreenInfo.Describe(screen)}返回主界面");
                            await Task.Delay(300, ct);
                        }
                        bool firstClick = !door.Clicked;
                        if (screen == GameScreen.Door && watch.Elapsed < limit && door.OpenObserved(game, watch.Elapsed, ct))
                        {
                            Status("已点击进入，等待世界加载");
                            // Only a first confirmed transition earns additional loading time.
                            if (firstClick && limit - watch.Elapsed < TimeSpan.FromMinutes(3))
                                limit = watch.Elapsed + TimeSpan.FromMinutes(3);
                        }
                    }
                }
                await Task.Delay(poll, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (lastCaptureError != null) throw new NavigationFailure($"窗口采集失败 · {lastCaptureError}");
            throw new TimeoutException();
        }
        finally { game?.Dispose(); }
    }
}
