using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// This task only backs out of recognized menus. No launch, login, revival, confirmation or route.
internal sealed class WorldPreflight
{
    private readonly ScreenRecovery recovery = new();
    private GameScreen? last;
    private long since;
    private bool loading;

    private static NavigationFailure Failure(string code) =>
        new(ExecutionDiagnostics.Reason(code)!) { ReasonCode = code };

    internal static async Task<string> ProbeAsync(Func<bool> exclusive, Func<bool> running,
        Action<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!exclusive()) throw Failure("bettergi-running");
        if (!running()) return "absent";
        using var game = await BindAsync(startup => new GameWindow(ct, startup), exclusive, progress, ct,
            GameWindow.LastInputTick());
        return await RunAsync(game, progress, exclusive, ct);
    }

    // Only retry initial binding. Once bound, a focus change must never replay input or steal focus.
    internal static async Task<T> BindAsync<T>(Func<GameWindow.StartupActivation, T> open,
        Func<bool> exclusive, Action<string> progress, CancellationToken ct, uint? beforeStart = null)
    {
        int attempt = 0;
        const int lastCheck = 6;
        // A bounded caption attempt still fits after a restore, two activations and a
        // focus request. Keep the longer allowance for UI Automation and the final poll.
        var startup = new GameWindow.StartupActivation(exclusive, () => lastCheck - attempt >= 3, progress,
            beforeStart, captionTimeLeft: () => lastCheck - attempt >= 2);
        string? lastStatus = null;
        for (; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!exclusive()) throw Failure("bettergi-running");
            string code;
            try { return open(startup); }
            catch (NavigationFailure ex) when (ex.ReasonCode is "window-minimized" or "window-focus-lost" or "window-keyboard")
            {
                code = ex.ReasonCode == "window-focus-lost" ? "window-background" : ex.ReasonCode;
            }
            catch (WindowBindingFailure)
            {
                code = "window-unverified";
            }
            // Allow one final check after the six bounded asynchronous restore/activate attempts.
            if (attempt >= lastCheck) throw Failure(code);
            string status = code switch
            {
                "window-unverified" => "等待本会话唯一可验证的原神窗口",
                "window-minimized" => "正在还原原神窗口",
                "window-keyboard" => "原神窗口尚未获得键盘焦点",
                _ => "等待原神前台窗口"
            };
            if (status != lastStatus) progress(status);
            lastStatus = status;
            await Task.Delay(500, ct);
        }
    }

    internal static bool IsBlack(Mat frame)
    {
        var mean = Cv2.Mean(frame);
        return mean.Val0 < 4 && mean.Val1 < 4 && mean.Val2 < 4;
    }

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
            if (!exclusive()) throw Failure("bettergi-running");
            recovery.ReturnIfStable(game, screen, ct);
        }
        return null;
    }

    private static async Task<string> RunAsync(GameWindow game, Action<string> progress, Func<bool> exclusive, CancellationToken ct)
    {
        using var screens = new GameScreens();
        using var door = new WorldEntry();
        var timer = Stopwatch.StartNew();
        var check = new WorldPreflight();
        int captureRetries = 0;
        string? waiting = null;
        Mat? Capture()
        {
            ct.ThrowIfCancellationRequested();
            if (!exclusive()) throw Failure("bettergi-running");
            try
            {
                var frame = GameVision.CaptureIfAvailable(game, fresh: true);
                if (frame != null) captureRetries = 0;
                return frame;
            }
            catch (Exception error) when (error is WindowCaptureFailure or COMException)
            {
                if (error is WindowCaptureFailure { Retryable: false } || ++captureRetries > 2)
                    throw Failure("capture-failed");
                game.SuspendCapture();
                return null;
            }
            catch (WindowGeometryFailure)
            {
                if (++captureRetries > 2) throw Failure("window-geometry");
                game.SuspendCapture();
                return null;
            }
        }
        while (timer.ElapsedMilliseconds < 61_000)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = Capture();
            if (frame == null || IsBlack(frame))
            {
                waiting = frame == null ? "frame-timeout" : "loading-timeout";
                if (check.last != GameScreen.Loading) progress(frame == null ? "等待原神窗口画面" : "游戏加载中");
                if (check.Step(game, GameScreen.Loading, timer.ElapsedMilliseconds, exclusive, ct) != null)
                    throw Failure(waiting);
                await Task.Delay(450, ct);
                continue;
            }
            var screen = screens.Detect(game, frame, door);
            if (screen is GameScreen.Prompt or GameScreen.Unknown && screens.ReadRemoteLoginPrompt(game, frame, out _))
                return "manual";
            if (screen == GameScreen.World)
            {
                await Task.Delay(180, ct);
                using var next = Capture();
                if (next == null || IsBlack(next)) screen = GameScreen.Loading;
                else if (screens.Detect(game, next, door) != GameScreen.World) screen = GameScreen.Unknown;
            }
            waiting = screen == GameScreen.Loading ? "loading-timeout" : null;
            if (screen != check.last) progress(ScreenInfo.Describe(screen));
            if (check.Step(game, screen, timer.ElapsedMilliseconds, exclusive, ct) is { } outcome)
            {
                if (screen == GameScreen.Loading) throw Failure("loading-timeout");
                return outcome;
            }
            await Task.Delay(screen == GameScreen.Loading ? 750 : 450, ct);
        }
        if (waiting != null) throw Failure(waiting);
        return "unconfirmed";
    }
}
