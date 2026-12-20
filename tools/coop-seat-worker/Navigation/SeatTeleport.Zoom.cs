using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private readonly record struct ZoomReading(Point Handle, Vec3b[]? Terrain, bool Underground)
    {
        internal int Y => Handle.Y;
    }

    private Task<int> SetZoomAsync(int y) => SetZoomAsync(y, null);

    private Task<int> SetZoomAsync(int y, double? maxAllowedZoom) =>
        AdjustZoomAsync(y, maxAllowedZoom, _zoom, ReadZoomAsync, ScrollMapAsync, async (reading, aim, target, retry) =>
        {
            if (retry) Diagnostic?.Invoke("map-zoom-redrag");
            await MoveZoomSliderAsync(reading.Handle, aim, true);
            return await WaitForSliderAsync(reading, target, maxAllowedZoom, false);
        });

    private static async Task<int> AdjustZoomAsync(int y, double? maxAllowedZoom, MapZoom zoom,
        Func<Task<ZoomReading>> read, Func<int, Task> scroll,
        Func<ZoomReading, int, int, bool, Task<ZoomReading>> drag)
    {
        int target = MapZoom.SliderY(MapZoom.Level(y));
        if (maxAllowedZoom is double limit)
        {
            if (!double.IsFinite(limit) || limit < 1) throw new NavigationFailure("地图缩放上限无效");
            target = Math.Min(target, MapZoom.SliderY(limit));
            if (MapZoom.Level(target) > limit) target--;
        }

        var current = await read();
        if (MapZoom.Reached(current.Y, target, MapZoom.Precision, maxAllowedZoom)) return current.Y;

        int start = current.Y;
        int ticks = zoom.WheelNotches(start, target);
        for (int burst = 0; burst < 2 && ticks != 0; burst++)
        {
            int previous = current.Y;
            await scroll(ticks);
            current = await read();
            zoom.Observe(previous, current.Y, ticks);
            if (MapZoom.Reached(current.Y, target, MapZoom.WheelTolerance, maxAllowedZoom)) return current.Y;
            if ((previous - current.Y) * ticks <= 0) break;
            ticks = zoom.TrimNotches(start, current.Y, target);
        }

        int aim = zoom.DragTarget(target);
        for (int attempt = 0; ; attempt++)
        {
            var observed = await drag(current, aim, target, attempt > 0);
            if (MapZoom.Reached(observed.Y, target, MapZoom.SliderTolerance, maxAllowedZoom))
            {
                zoom.ObserveDrag(target, aim, observed.Y);
                return observed.Y;
            }

            // Repeat a swallowed input once, from the actual handle position.
            // Movement to a different level requires a new map decision.
            if (attempt != 0 || Math.Abs(MapZoom.Level(current.Y) - MapZoom.Level(observed.Y)) > .08)
                throw new NavigationFailure($"未能确认地图缩放到位，目标滑块 {target}，实测 {observed.Y}") { ReasonCode = "zoom-missed" };
            current = observed;
        }
    }

    private ZoomReading? CaptureZoom()
    {
        ct.ThrowIfCancellationRequested();
        using var frame = CaptureMapFrame();
        return frame != null && CanvasSlider(frame) is { } handle
            ? new ZoomReading(handle, TeleportMotion.Sample(frame), ReadLayerControls(vision, frame).Underground)
            : null;
    }

    private async Task<ZoomReading> ReadZoomAsync()
    {
        for (int i = 0; i < 3; i++)
        {
            if (i != 0) await TeleportTiming.Delay(60, ct);
            if (CaptureZoom() is { } reading) return reading;
        }
        throw new NavigationFailure("无法在无遮挡的大地图上确认缩放滑块") { ReasonCode = "zoom-unseen" };
    }

    private async Task ScrollMapAsync(int ticks)
    {
        ++_zooms;
        Diagnostic?.Invoke("map-zoom-wheel");
        ct.ThrowIfCancellationRequested();
        game.MoveTo(960, 540);
        await TeleportTiming.Delay(TeleportTiming.WheelPreScrollDelayMs, ct);
        for (int i = 0; i < Math.Abs(ticks); i++)
        {
            if (i > 0) await TeleportTiming.Delay(TeleportTiming.WheelNotchIntervalMs, ct);
            ct.ThrowIfCancellationRequested();
            int delta = 120 * Math.Sign(ticks);
            if (game is GameWindow window) window.WheelAt(960, 540, delta);
            else game.Wheel(delta);
        }
        await TeleportTiming.Delay(TeleportTiming.WheelSettleMs, ct);
    }

    private async Task MoveZoomSliderAsync(Point from, int aim, bool moveToCenter)
    {
        // The template reports the centre in the same 1920x1080 space as the input adapter.
        int step = TeleportTiming.OperationStepDelayMs;
        ++_zooms;
        Diagnostic?.Invoke("map-zoom-slider");
        ct.ThrowIfCancellationRequested();
        game.MoveTo(from.X, from.Y);
        await TeleportTiming.Delay(step, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (game is GameWindow window) window.MouseDownAt(from.X, from.Y);
            else game.MouseDown("left");
            await TeleportTiming.Delay(step, ct);
            game.MoveTo(from.X, aim);
            await TeleportTiming.Delay(step, ct);
        }
        finally { game.MouseUp("left"); }
        if (moveToCenter)
        {
            await TeleportTiming.Delay(step, ct);
            game.MoveTo(960, 540);
            await TeleportTiming.Delay(TeleportTiming.SliderPostMoveSettleMs, ct);
        }
    }

    private async Task<ZoomReading> WaitForSliderAsync(ZoomReading from, int target, double? maxAllowedZoom, bool onHandle)
    {
        bool Accepted(int y) => MapZoom.Reached(y, target, MapZoom.SliderTolerance, maxAllowedZoom);
        double distance = Math.Abs(MapZoom.Level(target) - MapZoom.Level(from.Y));
        var settle = new MapZoom.SliderSettle(from.Terrain, distance, from.Underground);
        var watch = Stopwatch.StartNew();
        while (!settle.Expired(watch.ElapsedMilliseconds))
        {
            ct.ThrowIfCancellationRequested();
            using (var frame = CaptureMapFrame())
            {
                var samples = TeleportMotion.Sample(frame);
                long ms = watch.ElapsedMilliseconds;
                bool early = settle.CheckHandle(ms) && frame != null &&
                    CanvasSlider(frame) is { } handle && Accepted(handle.Y);
                if (settle.Ready(samples, ms, early) && frame != null)
                {
                    var slider = CanvasSlider(frame);
                    if (slider is { } actual && Accepted(actual.Y))
                        return new(actual, samples, from.Underground);
                    if (slider == null && onHandle)
                    {
                        game.MoveTo(960, 540);
                        onHandle = false;
                    }
                }
            }
            await TeleportTiming.Delay(13, ct);
        }

        // One last fresh frame catches a late render at the timeout boundary.
        if (CaptureZoom() is { } final) return final;
        if (onHandle)
        {
            game.MoveTo(960, 540);
            if (CaptureZoom() is { } clear) return clear;
        }
        throw new NavigationFailure("地图缩放超时，无法确认滑块位置") { ReasonCode = "zoom-unseen" };
    }
}
