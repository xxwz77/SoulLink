using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatMapDrag
{
    private readonly record struct Run(Point Start, double Capacity, bool Interior);

    // Four outer rails for a long throw, plus a grid inside the normal canvas.
    // The input driver checks every intermediate point against the bound client.
    private static IEnumerable<Point> Contacts()
    {
        for (int y = 180; y <= 900; y += 120)
        for (int x = 160; x <= 1760; x += 160)
            yield return new Point(x, y);
        for (int y = 100; y < 1080; y += 110)
        {
            yield return new Point(2, y);
            yield return new Point(1918, y);
        }
        for (int x = 140; x < 1920; x += 140)
        {
            yield return new Point(x, 2);
            yield return new Point(x, 1078);
        }
        yield return new Point(2, 2);
        yield return new Point(2, 1078);
        yield return new Point(1918, 2);
        yield return new Point(1918, 1078);
    }

    internal Point? Runway(IReadOnlyList<SeatTeleportPoint> catalog, int slider,
        ref (int X, int Y) move, string? country, TeleportSafeArea? area, Func<Point, bool> clear)
    {
        int dx = move.X, dy = move.Y;
        double length = double.Hypot(dx, dy);
        if (length <= Lead) return null;
        var icons = new List<Point2d>();
        double scale = Scale(slider);
        foreach (var pin in catalog)
        {
            double x = 960 + (Center.X - pin.Marker.X) * scale;
            double y = 540 + (Center.Y - pin.Marker.Y) * scale;
            if (x is >= -45 and <= 1965 && y is >= -45 and <= 1125) icons.Add(new(x, y));
        }

        var runs = new List<Run>();
        foreach (var p in Contacts())
        {
            bool interior = p.X is > 2 and < 1918 && p.Y is > 2 and < 1078;
            if (interior && (!TeleportSafeArea.Clear(p.X, p.Y, 45, 22, country) ||
                area == null && (p.X is < 195 or > 1724 || p.Y is < 181 or > 901))) continue;
            if (!AllowsStart(p.X, p.Y) || area?.Blocked(p.X, p.Y, drag: true) == true ||
                icons.Exists(icon => (p.X - icon.X) * (p.X - icon.X) + (p.Y - icon.Y) * (p.Y - icon.Y) <= 45 * 45)) continue;

            double Limit(int start, int delta, int size) => delta == 0 ? double.PositiveInfinity :
                ((delta > 0 ? size - 22 : 22) - start) * length / delta;
            double capacity = Math.Min(Limit(p.X, dx, 1920), Limit(p.Y, dy, 1080));
            double factor = Math.Min(1, capacity / length);
            if (capacity <= Lead || p.X + dx * factor is < 21.99 or > 1898.01 ||
                p.Y + dy * factor is < 21.99 or > 1058.01) continue;
            runs.Add(new(p, capacity, interior));
        }

        // Never trade a one-stroke landing for a random shorter one. Contacts
        // with essentially the same travel vary to avoid persistent missed input.
        var ranked = runs.OrderByDescending(r => r.Capacity >= length && r.Interior)
            .ThenByDescending(r => r.Capacity).ToArray();
        int pool = (int)Math.Ceiling(ranked.Length * .15);
        if (pool > 1)
        {
            var best = ranked[0];
            while (pool > 1 && (best.Capacity >= length
                ? ranked[pool - 1].Capacity < length || best.Interior != ranked[pool - 1].Interior
                : ranked[pool - 1].Capacity < best.Capacity * .98)) pool--;
            Random.Shared.Shuffle(ranked.AsSpan(0, pool));
        }
        foreach (var run in ranked)
        {
            if (!clear(run.Start)) continue;
            move = Fit(dx, dy, Math.Min(1, run.Capacity / length));
            return run.Start;
        }
        return null;
    }
}

internal sealed partial class SeatTeleport
{
    private Point? SelectPanStart(Mat canvas, SeatMapDrag drag, int slider, ref (int X, int Y) move,
        string? country = null, TeleportSafeArea? area = null)
    {
        if (!TeleportSafeArea.Valid(canvas)) return null;
        area ??= TeleportSafeArea.Detect(canvas);
        // Check only shortlisted contacts for extra map icons not in the catalog.
        // Clip at the image boundary so even the 2px rail can be inspected.
        bool Clear(Point p)
        {
            int left = Math.Max(0, p.X - 42), top = Math.Max(0, p.Y - 42);
            var box = new Rect(left, top, Math.Min(canvas.Width, p.X + 42) - left,
                Math.Min(canvas.Height, p.Y + 42) - top);
            using var patch = new Mat(canvas, box);
            using var mask = new Mat();
            Cv2.InRange(patch, Scalar.All(186), Scalar.All(255), mask);
            if (Cv2.CountNonZero(mask) > 90) return false;
            return vision.Find(canvas, "TeleportWaypoint.png", box, minimum: .61) == null &&
                vision.Find(canvas, "StatueOfTheSeven.png", box, minimum: .64) == null;
        }
        return drag.Runway(Destinations.Points, slider, ref move, country, area, Clear);
    }

    internal static int PanSteps(int dx, int dy) => Math.Clamp((int)(double.Hypot(dx, dy) / 40), 3, 40);

    // Cumulative sum of cos(i*pi/(2*n)), normalized to 1 at the final step.
    internal static double PanFraction(int step, int count)
    {
        if (step == count) return 1;
        double a = Math.PI / (4 * count);
        return (Math.Sin((2 * step - 1) * a) + Math.Sin(a)) / (Math.Cos(a) + Math.Sin(a));
    }

    private enum PanState { Settled, Uncertain, NoMotion, Popup }

    private async Task<PanState> DragPanAsync(int x, int y, int dx, int dy, bool retry, int slider,
        bool blind, bool underground, Action<Mat>? onSettled = null)
    {
        void Move(int px, int py)
        {
            ct.ThrowIfCancellationRequested();
            if (retry) game.MoveDragTo(px, py);
            else game.MoveTo(px, py);
        }
        double length = double.Hypot(dx, dy);
        if (length <= SeatMapDrag.Lead || x is < 0 or >= 1920 || y is < 0 or >= 1080 ||
            (long)x + dx is < 22 or > 1898 || (long)y + dy is < 22 or > 1058)
            throw new NavigationFailure("地图拖动距离或范围无效");
        await WaitForRegionDragAsync();
        Move(x, y);
        await TeleportTiming.Delay(TeleportTiming.DragPreHoldMs, ct);
        ct.ThrowIfCancellationRequested();
        PanState result;
        try
        {
            if (game is GameWindow window) window.MouseDownAt(x, y);
            else game.MouseDown("left");
            await TeleportTiming.Delay(TeleportTiming.DragPreHoldMs, ct);
            Vec3b[] before;
            using (var frame = CaptureMapFrame())
            {
                if (!PanCanvas(frame, slider) || TeleportMotion.Sample(frame) is not { } sample)
                    throw new NavigationFailure("地图拖动前画面被遮挡或缩放发生变化");
                before = TeleportMotion.Flat(sample, 30) ? TeleportMotion.Sample(frame, true)! : sample;
            }
            result = await SweepAsync(before);
        }
        finally { game.MouseUp("left"); }

        if (result == PanState.Popup)
        {
            await TeleportTiming.Delay(TeleportTiming.WhitePanelDismissDelayMs, ct);
            using var check = CaptureMapFrame();
            if (check != null && vision.Slider(check) != null && PanelClose(check) is { } close)
                await CloseSidePanelAsync(close);
        }
        if (blind && result is (PanState.NoMotion or PanState.Popup))
            throw new NavigationFailure("地图拖动未生效，停止推算位置");
        return result;

        async Task<PanState> SweepAsync(Vec3b[] before)
        {
            bool low = before.Length == 48;
            int steps = PanSteps(dx, dy);
            int interval = TeleportTiming.DragStepIntervalMs;
            for (int step = 1; step <= steps; step++)
            {
                double t = PanFraction(step, steps);
                Move(x + (int)Math.Round(dx * t), y + (int)Math.Round(dy * t));
                if (step == 1) await TeleportTiming.Delay(TeleportTiming.DragStep0HoldMs, ct);
                await TeleportTiming.Delay(interval, ct);
                if (steps <= 3 || step != steps / 2 + 1) continue;
                using var mid = CaptureMapFrame();
                if (mid == null) continue;
                if (PanelClose(mid) != null && vision.Slider(mid) != null) return PanState.Popup;
                if (!low && interval > 6 && length >= 120 && TeleportMotion.Sample(mid) is { } halfway &&
                    TeleportMotion.CloseCount(before, halfway, TeleportMotion.Threshold(2, underground)) == 12)
                    return PanState.NoMotion;
            }

            var brake = Stopwatch.StartNew();
            var status = await SettlePanAsync(before, length, slider, blind, underground, onSettled);
            int remaining = TeleportTiming.DragMinBrakeHoldMs - (int)brake.ElapsedMilliseconds;
            if (remaining > 0) await TeleportTiming.Delay(remaining, ct);
            return status;
        }
    }

    private bool PanCanvas(Mat? frame, int slider) =>
        frame != null && CanvasSlider(frame) is { } handle && Math.Abs(handle.Y - slider) <= 2;

    private async Task<PanState> SettlePanAsync(Vec3b[] before, double length, int slider,
        bool blind, bool underground, Action<Mat>? onSettled)
    {
        bool low = before.Length == 48;
        bool high = SeatMapDrag.HighZoom(slider);
        bool longDrag = length > 950;
        int minimum = high ? TeleportTiming.DragMinSettleHighZoomMs :
            longDrag ? TeleportTiming.DragMinSettleLongMs : TeleportTiming.DragMinSettleShortMs;
        int budget = longDrag || high ? TeleportTiming.DragStableTimeoutLongMs : TeleportTiming.DragStableTimeoutShortMs;
        int motion = TeleportMotion.Threshold(low ? 2 : 3, underground);
        int stable = low ? 2 : TeleportMotion.Threshold(2, underground);
        bool waiting = !(low && TeleportMotion.Flat(before, 2)) &&
            (low || blind || length / SeatMapDrag.PixelsPerUnit(slider) > 180);
        var watch = Stopwatch.StartNew();
        long lastChange = 0;
        int hits = 0, unchanged = 0;
        Vec3b[]? previous = null;
        while (watch.ElapsedMilliseconds < (waiting ? TeleportTiming.DragMotionWaitMs : budget))
        {
            ct.ThrowIfCancellationRequested();
            using var frame = CaptureMapFrame();
            if (!PanCanvas(frame, slider) || TeleportMotion.Sample(frame, low) is not { } current)
            {
                if (frame != null && PanelClose(frame) != null && vision.Slider(frame) != null)
                    return PanState.Popup;
                previous = null;
                hits = unchanged = 0;
            }
            else if (waiting)
            {
                // Never accept two identical stale frames before the gesture
                // has actually moved terrain. A flat sea needs a denser grid.
                unchanged++;
                if (TeleportMotion.CloseCount(before, current, motion) <= (low ? 36 : 11))
                {
                    waiting = false;
                    watch.Restart();
                    previous = current;
                }
            }
            else
            {
                if (previous != null && TeleportMotion.CloseCount(previous, current, stable) >= (low ? 46 : 12))
                    hits++;
                else
                {
                    hits = 0;
                    lastChange = watch.ElapsedMilliseconds;
                }
                previous = current;
                if (hits >= 2 && watch.ElapsedMilliseconds - lastChange >= minimum)
                {
                    if (onSettled == null) return PanState.Settled;
                    onSettled(frame!);
                    ct.ThrowIfCancellationRequested();
                    using var check = CaptureMapFrame();
                    if (!PanCanvas(check, slider) || TeleportMotion.Sample(check, low) is not { } after ||
                        TeleportMotion.CloseCount(current, after, motion) <= (low ? 36 : 9))
                        return PanState.Uncertain;
                    return PanState.Settled;
                }
            }
            await TeleportTiming.Delay(waiting ? 15 : 20, ct);
        }
        return waiting && unchanged >= 2 ? PanState.NoMotion : PanState.Uncertain;
    }
}
