using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private bool _confirmationStarted;
    internal bool TransitionObserved { get; private set; }


    // Returns button-down time. Animation budgets are measured from the
    // actual input and include cursor hold, image capture and recognition.
    private async Task<long> ClickAsync(int x, int y, int? preMs = null)
    {
        ct.ThrowIfCancellationRequested();
        if (game is not GameWindow window)
        {
            long now = Stopwatch.GetTimestamp();
            game.Click(x, y);
            return now;
        }

        window.MoveTo(x, y);
        await TeleportTiming.Delay(preMs ?? TeleportTiming.ClickPreDownMs, ct);
        long down;
        try
        {
            ct.ThrowIfCancellationRequested();
            window.MouseDownAt(x, y);
            down = Stopwatch.GetTimestamp();
            await TeleportTiming.Delay(TeleportTiming.ClickHoldMs, ct);
        }
        finally { window.MouseUp("left"); }
        return down;
    }

    // Brightness by itself is a reason to stop input, never proof of arrival.
    // Sample the same central area as the plugin in normalized coordinates.
    internal static (double Luma, bool Loading) TransitionImage(Mat frame)
    {
        if (frame.Empty() || frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
            return (double.NaN, false);
        using var center = new Mat(frame, new Rect(480, 80, 960, 540));
        using var sample = new Mat();
        Cv2.Resize(center, sample, new Size(160, 90), interpolation: InterpolationFlags.Nearest);
        using var gray = sample.CvtColor(ColorConversionCodes.BGR2GRAY);
        double lum = Cv2.Mean(gray).Val0;
        // Ignore missing capture surfaces (all zeroes), and avoid conversion
        // on the common case of a mid-tone map or a fading panel.
        if (lum <= .25 || lum is > 98 and < 187) return (lum, false);
        using var extreme = new Mat();
        Cv2.Threshold(gray, extreme, lum < 100 ? 70 : 220, 255,
            lum < 100 ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);
        if (Cv2.CountNonZero(extreme) <= gray.Rows * gray.Cols * .85) return (lum, false);
        using var hsv = sample.CvtColor(ColorConversionCodes.BGR2HSV);
        Cv2.MeanStdDev(hsv, out var mean, out var deviation);
        // A uniform blue overlay also has almost no saturation variance.
        return (lum, mean.Val1 < 65 && deviation.Val1 < 25);
    }

    internal bool LoadingScreen(Mat frame) =>
        TransitionImage(frame).Loading && vision.Slider(frame) == null && PanelClose(frame) == null;

    private sealed class ConfirmGate(bool isolated)
    {
        private int retries;
        private long last;
        private bool left;
        private long? returnedAt;
        internal bool Observe(long elapsed, bool sameAction, double delta, bool changing)
        {
            if (changing || delta >= 20) left = true;
            return !left && sameAction && delta < 12 && retries < (isolated ? 3 : 4) &&
                elapsed - last >= TeleportTiming.RepressGapMs && elapsed <= TeleportTiming.UiConfirmRepressTimeoutMs;
        }

        internal void Pressed(long elapsed) { last = elapsed; retries++; }

        // A plain return to the HUD is not a loading transition. Allow late
        // animation to start before declaring that the panel just closed.
        internal bool ReturnedWithoutTransition(long now, bool world)
        {
            returnedAt = world ? returnedAt ?? now : null;
            return returnedAt is { } since && now - since >= TeleportTiming.SwallowProbeMs;
        }
    }

    private static bool ObservedTransition(bool world, bool loading, double delta) =>
        !world && (loading || delta >= 20);

    private bool SameTargetForRetry(Mat before, Mat now, SeatTeleportPoint target, MapTransform selected, bool isolated)
    {
        if (vision.Slider(now) is not { } slider || !SeatMapDrag.ScaleMatches(selected, slider.Y) ||
            vision.ConflictingPanelIcon(now, target.Type)) return false;
        if (!isolated) return TargetIssue(now, target, true, selected) == null;
        // The newly visible details panel can hide the ring of an isolated
        // waypoint. Reject map motion without running another global search.
        return vision.Slider(before) is { } old && Math.Abs(old.Y - slider.Y) <= 2 &&
            TeleportMotion.Sample(before) is { } a && TeleportMotion.Sample(now) is { } b &&
            TeleportMotion.CloseCount(a, b, 8) >= 10;
    }

    private async Task SendTeleportAsync(Mat frame, Point action, SeatTeleportPoint target,
        MapTransform selected, bool isolated, long capturedAt = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (_confirmationStarted) throw new NavigationFailure("传送操作已提交，停止重复输入");
        // A scene change during target recognition must not turn F into
        // a world interaction. Recheck the same title, button and facility.
        using var title = new Mat(frame, new Rect(1430, 0, 435, 151));
        if (vision.IsMain(frame)) throw new NavigationFailure("已回到主界面，停止传送输入");
        double before;
        // The fast path already validated this exact panel in TryConfirmAsync.
        // Reacquire only when recognition or scheduling made the proof stale.
        if (capturedAt == 0 || Stopwatch.GetElapsedTime(capturedAt).TotalMilliseconds >= 250)
        {
            using var ready = CaptureMapFrame();
            if (ready == null || vision.IsMain(ready) || PanelClose(ready) == null ||
                vision.ConflictingPanelIcon(ready, target.Type) ||
                vision.CheckedTeleportAction(game, ready) is not { } armed || armed.DistanceTo(action) > 4)
                throw new NavigationFailure("提交前未确认原传送面板，停止输入");
            using var readyTitle = new Mat(ready, new Rect(1430, 0, 435, 151));
            if (!SameHeader(title, readyTitle))
                throw new NavigationFailure("提交前传送标题已变化，停止输入");
            before = TransitionImage(ready).Luma;
        }
        else before = TransitionImage(frame).Luma;
        _confirmationStarted = true;
        // A long search must not exhaust the time to observe a submitted F.
        // Lifetime cancellation remains linked and always wins.
        const int readOnlyLimitMs = 30000;
        int normalLimitMs = TeleportTiming.LoadingConfirmTimeoutMs;
        int limitMs = normalLimitMs;
        _selectionLimit?.CancelAfter(normalLimitMs + 1000);
        var gate = new ConfirmGate(isolated);
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        game.Press("F");
        Diagnostic?.Invoke("map-confirm-key");
        await TeleportTiming.Delay(TeleportTiming.FadeFirstPollMs - (int)watch.ElapsedMilliseconds, ct);
        bool announced = false, retryPending = false;
        while (watch.ElapsedMilliseconds < limitMs)
        {
            if (!announced && watch.ElapsedMilliseconds >= normalLimitMs)
            {
                announced = true;
                Diagnostic?.Invoke("map-confirm-read-only");
            }
            using var next = CaptureMapFrame();
            ct.ThrowIfCancellationRequested();
            if (watch.ElapsedMilliseconds >= limitMs) break;
            bool verifyRetry = retryPending;
            retryPending = false;
            if (next == null)
            {
                if (verifyRetry) Diagnostic?.Invoke("map-retry-suppressed");
                gate.ReturnedWithoutTransition(0, false);
            }
            else
            {
                var (luma, loading) = TransitionImage(next);
                double delta = Math.Abs(before - luma);
                bool panel = PanelClose(next) != null;
                bool map = panel || vision.Slider(next) != null;
                if (verifyRetry && !panel) Diagnostic?.Invoke("map-retry-suppressed");
                if (!map && double.IsFinite(luma) && luma > .25)
                {
                    // Fresh changed pixels can authorize more observation only.
                    // Unchanged frames and missing capture surfaces cannot.
                    bool changed = delta >= 12;
                    if (!changed)
                    {
                        using var area = new Mat(next, new Rect(1430, 0, 435, 151));
                        changed = !SameHeader(title, area);
                    }
                    bool world = vision.IsMain(next);
                    ct.ThrowIfCancellationRequested();
                    long now = watch.ElapsedMilliseconds;
                    if (now >= limitMs) break;
                    if (ObservedTransition(world, loading, delta))
                    {
                        TransitionObserved = true;
                        return;
                    }
                    if (gate.ReturnedWithoutTransition(now, world))
                    {
                        _confirmationStarted = false;
                        throw new NavigationFailure("已返回主界面，未观察到传送过渡") { ReasonCode = "map-exited" };
                    }
                    if (changed && limitMs == normalLimitMs)
                    {
                        // Absolute from first F. No resets on further captures.
                        limitMs = readOnlyLimitMs;
                        _selectionLimit?.CancelAfter(limitMs - (int)now + 1000);
                    }
                }
                else gate.ReturnedWithoutTransition(0, false);
                bool same = false;
                if (limitMs == normalLimitMs && panel && delta < 12 &&
                    watch.ElapsedMilliseconds <= TeleportTiming.UiConfirmRepressTimeoutMs)
                {
                    using var header = new Mat(next, new Rect(1430, 0, 435, 151));
                    same = SameHeader(title, header) &&
                        vision.FindTeleportAction(game, next) is { } here && here.DistanceTo(action) <= 4;
                }
                // Reacquire the same button before each bounded confirmation.
                // A disappearing detail is handled by the normal observation
                // logic above. Cancellation (including login guards) propagates.
                if (!verifyRetry && gate.Observe(watch.ElapsedMilliseconds, same, delta,
                    !panel || loading))
                {
                    retryPending = true;
                    continue;
                }
                if (verifyRetry && panel)
                {
                    if (!same || loading || vision.IsMain(next) ||
                        !gate.Observe(watch.ElapsedMilliseconds, same, delta, !same || loading) ||
                        !SameTargetForRetry(frame, next, target, selected, isolated))
                    {
                        Diagnostic?.Invoke("map-retry-suppressed");
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    game.Press("F");
                    gate.Pressed(watch.ElapsedMilliseconds);
                    Diagnostic?.Invoke("map-confirm-repress");
                }
            }
            long elapsed = watch.ElapsedMilliseconds;
            int poll = elapsed < 550 ? TeleportTiming.ConfirmPollMs :
                elapsed < normalLimitMs ? TeleportTiming.FadeFirstPollMs : elapsed < 10000 ? 200 : 350;
            await TeleportTiming.Delay((int)Math.Min(poll, limitMs - elapsed), ct);
        }
        throw new NavigationFailure(limitMs == normalLimitMs
            ? "传送操作后未检测到加载或主界面，已停止重复输入"
            : "传送面板已消失，但等待加载或主界面超时，停止重复输入");
    }
}
