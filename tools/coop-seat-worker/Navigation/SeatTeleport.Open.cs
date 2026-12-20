using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    // Only timeouts count as missing frames. A changed client, focus loss or
    // invalid window binding must propagate before any further input.
    private Mat? CaptureMapFrame()
    {
        ct.ThrowIfCancellationRequested();
        var frame = GameVision.CaptureIfAvailable(game, fresh: true);
        if (frame == null || frame.Width == GameWindow.Width && frame.Height == GameWindow.Height &&
            frame.Type() == MatType.CV_8UC3) return frame;
        frame.Dispose();
        throw new WindowGeometryFailure("大地图截图尺寸或颜色格式发生变化。");
    }

    private sealed class MapOpenGate
    {
        private const int CleanOpenMs = 420;
        private long _nextPress, _lastPress;
        private bool? _confirmRepress;
        private long? _mapSince;
        private bool _worldSeen;
        internal int Presses { get; private set; }

        internal void Pressed(long now)
        {
            Presses++;
            _lastPress = now;
            _confirmRepress = null;
            _nextPress = now + Math.Max(TeleportTiming.SwallowProbeMs, TeleportTiming.RepressGapMs)
                + Math.Clamp(Presses-2,0,4)*250;
            Interrupted();
        }

        internal void Interrupted()
        {
            _worldSeen = false;
            _mapSince = null;
        }

        internal bool World(long now)
        {
            _mapSince = null;
            bool retry = _worldSeen && now >= _nextPress;
            _worldSeen = true;
            return retry;
        }

        internal long Canvas(long now)
        {
            _worldSeen = false;
            // Latch the first hit for this press. A lost frame resets visibility
            // without letting a fast double toggle age out of confirmation.
            _confirmRepress ??= Presses >= 2 && now - _lastPress < CleanOpenMs;
            _mapSince ??= now;
            return now - _mapSince.Value;
        }

        internal int RequiredMs => Presses == 0 ? 0 : _confirmRepress == true
            ? Math.Clamp(TeleportTiming.SwallowProbeMs, 220, 320)
            : TeleportTiming.BigMapInputReadyDelayMs;
    }

    // The callback borrows this frame only until it returns. The small map can
    // then be matched on another thread during the transition.
    private async Task<int> PrepareMapAsync(Action<string>? progress, Action<Mat>? onWorldFrame = null)
    {
        Diagnostic?.Invoke("map-open");
        _regionClickTick = 0;
        var gate = new MapOpenGate();
        var recovery = new ScreenRecovery(game is GameWindow window ? window.Consult : null);
        var screens = new Lazy<GameScreens>(() => new());
        using var stable = new MapStability();
        var watch = Stopwatch.StartNew();
        long recoverAt = TeleportTiming.BigMapRenderToleranceBaseMs;
        bool fast = TeleportTiming.FastOpenMap;
        long inspectAt=0;
        GameScreen? interruptedBy=null;
        try
        {
            while (watch.Elapsed < MapOpenBudget)
            {
                using var frame = CaptureMapFrame();
                long now = watch.ElapsedMilliseconds;
                if (frame != null && vision.Slider(frame) is { } slider)
                {
                    recovery.InterruptObservation();
                    if (PanelClose(frame) is { } close)
                    {
                        gate.Interrupted();
                        stable.Reset();
                        await CloseSidePanelAsync(close);
                        continue;
                    }
                    long visible = gate.Canvas(now);
                    bool still = stable.Observe(frame, slider.Y);
                    if (visible >= gate.RequiredMs && (still || visible >= 350))
                    {
                        // Weather can defeat a pixel comparison. Only then pay
                        // for the slower terrain registration fallback.
                        int y = still
                            ? await EnsureSurfaceAsync(frame, slider, progress)
                            : await WaitForMapAsync(MapRenderBudget, surface: new(progress));
                        progress?.Invoke($"核对当前地图位置 · 滑块 {y}");
                        return y;
                    }
                    await TeleportTiming.Delay(visible < gate.RequiredMs ? 20 : 10, ct);
                    continue;
                }

                stable.Reset();
                if (frame != null && vision.IsMain(frame))
                {
                    // Some dialogs leave the world HUD visible. After two
                    // swallowed opens check the foreground independently.
                    if (gate.Presses>=2)
                    {
                        if (now>=inspectAt)
                        {
                            var front=screens.Value.Detect(game,frame,knownHud:false);
                            var blocked=front is not (GameScreen.Unknown or GameScreen.World);
                            if (blocked && front!=interruptedBy)
                            {
                                Diagnostic?.Invoke($"map-open-interrupted-{front}");
                                progress?.Invoke($"开图等待 · {ScreenInfo.Describe(front)}");
                            }
                            interruptedBy=blocked ? front : null;
                            inspectAt=now+280;
                            if (blocked && ScreenRecovery.CanClose(front) &&
                                front is not (GameScreen.Map or GameScreen.MapDetail or GameScreen.RegionMenu))
                                recovery.ReturnIfStable(game,front,ct,frame);
                        }
                        if (interruptedBy!=null)
                        {
                            gate.Interrupted();
                            await TeleportTiming.Delay(40,ct);
                            continue;
                        }
                    }
                    recovery.InterruptObservation();
                    onWorldFrame?.Invoke(frame);
                    onWorldFrame = null;
                    if (!gate.World(now))
                    {
                        await TeleportTiming.Delay(15, ct);
                        continue;
                    }
                    if (gate.Presses >= 16) throw new NavigationFailure("连续开图后仍在主界面");
                    bool quick = fast && PaimonLit(frame);
                    if (quick)
                    {
                        fast = false;
                        if (!await TryFastOpenAsync())
                        {
                            // A delayed chat animation is not permission to
                            // send M. Restart on new, confirmed world frames.
                            gate.Interrupted();
                            continue;
                        }
                    }
                    else
                    {
                        ct.ThrowIfCancellationRequested();
                        game.Press("M");
                    }
                    gate.Pressed(watch.ElapsedMilliseconds);
                    inspectAt=0;
                    if (gate.Presses > 1) Diagnostic?.Invoke($"map-repress-{gate.Presses}");
                    recoverAt = watch.ElapsedMilliseconds + TeleportTiming.BigMapRenderToleranceBaseMs;
                    await TeleportTiming.Delay(quick ? TeleportTiming.FadeFirstPollMs : TeleportTiming.FadeFirstDelayMs, ct);
                    continue;
                }

                gate.Interrupted();
                if (frame == null) recovery.InterruptObservation();
                else if (now >= recoverAt &&
                    recovery.ReturnIfStable(game, screens.Value.Detect(game, frame, knownHud: false), ct, frame))
                    recoverAt = watch.ElapsedMilliseconds + TeleportTiming.BigMapRenderToleranceBaseMs;
                await TeleportTiming.Delay(now < recoverAt ? 25 : PollInterval(watch.Elapsed), ct);
            }
            throw new NavigationFailure("打开大地图前未确认主界面或地图");
        }
        finally
        {
            if (screens.IsValueCreated) screens.Value.Dispose();
        }
    }

    private static bool PaimonLit(Mat frame)
    {
        var badge = frame.At<Vec3b>(32, 67);
        return Math.Abs(badge.Item0 - 143) <= 10 && Math.Abs(badge.Item1 - 196) <= 10 &&
            Math.Abs(badge.Item2 - 233) <= 10;
    }

    private async Task<bool> TryFastOpenAsync()
    {
        ct.ThrowIfCancellationRequested();
        game.Press("Enter");
        await TeleportTiming.Delay(20, ct);
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 150)
        {
            using var frame = CaptureMapFrame();
            if (watch.ElapsedMilliseconds >= 150) break;
            if (frame != null && !PaimonLit(frame))
            {
                if (vision.Slider(frame) != null) return false;
                using var patch = new Mat(frame, SeatVision.MiniMap);
                Cv2.MeanStdDev(patch, out _, out var contrast);
                if (contrast.Val1 >= 8 && !vision.IsMain(frame))
                {
                    ct.ThrowIfCancellationRequested();
                    game.MoveTo(SeatVision.MiniMapCenter.X, SeatVision.MiniMapCenter.Y);
                    await TeleportTiming.Delay(5, ct);
                    ct.ThrowIfCancellationRequested();
                    game.Press("Escape");
                    await TeleportTiming.Delay(15, ct);
                    await ClickAsync(SeatVision.MiniMapCenter.X, SeatVision.MiniMapCenter.Y, 0);
                    ct.ThrowIfCancellationRequested();
                    game.Press("M");
                    Diagnostic?.Invoke("map-fast-open");
                    return true;
                }
            }
            await TeleportTiming.Delay(5, ct);
        }
        return false;
    }

    private async Task<int> EnsureSurfaceAsync(Mat frame, Point slider, Action<string>? progress)
    {
        var transition = new SurfaceTransition(progress);
        if (HasTeleportPanel(frame)) return await WaitForMapAsync(MapRenderBudget, surface: transition);
        if (transition.Observe(slider, ReadLayerControls(vision, frame), out _)) return slider.Y;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < TeleportTiming.UndergroundToGroundPollTimeoutMs)
        {
            await TeleportTiming.Delay(15, ct);
            using var next = CaptureMapFrame();
            var handle = next == null || HasTeleportPanel(next) ? null : CanvasSlider(next);
            var controls = handle == null ? default : ReadLayerControls(vision, next!);
            if (transition.Observe(handle, controls, out var click)) return handle!.Value.Y;
            if (click is not { } button) continue;
            Diagnostic?.Invoke("map-layer-ground");
            await ClickAsync(button.X, button.Y);
            await TeleportTiming.Delay(TeleportTiming.UndergroundToGroundDelayMs, ct);
            break;
        }
        // Keep the same transition: a disappearing strip after the click
        // is an animation, not evidence of the surface being selected.
        return await WaitForMapAsync(MapRenderBudget, surface: transition);
    }
}
