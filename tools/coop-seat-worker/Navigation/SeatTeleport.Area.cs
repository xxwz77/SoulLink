using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private static readonly Rect RegionList = new(1280, 75, 620, 930);
    private long _regionClickTick;

    private bool HasTeleportPanel(Mat frame) =>
        vision.Find(frame, "GoTeleport.png", SeatVision.TeleportButton, minimum: 0.82) != null;

    // A white close button can also belong to a waypoint. Require the map
    // slider before dismissing it and never send a second blind click.
    private async Task CloseSidePanelAsync(Point? close = null)
    {
        var watch = Stopwatch.StartNew();
        bool clicked = false;
        while (watch.Elapsed < PanelBudget)
        {
            if (close is { } button && !clicked)
            {
                await ClickAsync(button.X, button.Y);
                clicked = true;
                await TeleportTiming.Delay(TeleportTiming.AreaDrawerCloseInitialDelayMs, ct);
            }
            using var frame = CaptureMapFrame();
            if (frame != null && vision.Slider(frame) != null)
            {
                close = PanelClose(frame);
                if (close == null && !HasTeleportPanel(frame)) return;
                if (!clicked && close != null) continue;
            }
            await TeleportTiming.Delay(watch.ElapsedMilliseconds < TeleportTiming.AreaDrawerCloseTimeoutMs
                ? 15 : PollInterval(watch.Elapsed), ct);
        }
        throw new NavigationFailure("无法确认地图侧栏已经关闭");
    }

    private async Task<(MapTransform, int)> RecoverRegionAsync(Action<string>? progress)
    {
        Diagnostic?.Invoke("map-region-pan");
        progress?.Invoke("未找到区域入口 · 从当前地图重新定位");
        // Closing a drawer may move the canvas. Discard all previous fixes.
        int slider = await WaitForMapAsync(MapRenderBudget, surface: new(progress));
        var view = await TryReadMapAsync(1, slider);
        if (view == null && !ZoomReached(slider, 585))
        {
            slider = await SetZoomAsync(585);
            view = await TryReadMapAsync(2, slider);
        }
        if (view == null) throw new NavigationFailure("缺少区域入口且无法确认当前地图位置");
        return (view.Value, slider);
    }

    private static int RegionWaitMs(double elapsedMs, bool dragNext) =>
        Math.Max(0, (int)Math.Ceiling((dragNext ? TeleportTiming.TeyvatDragReadyAfterClickMs :
            TeleportTiming.TeyvatDirectClickOrZoomReadyAfterClickMs) - elapsedMs));

    // A zoom, lookup or path calculation may have consumed the entire delay.
    private Task WaitForRegionDragAsync() => WaitForRegionInputAsync(true);

    private Task WaitForRegionInputAsync(bool dragNext)
    {
        if (_regionClickTick == 0) return Task.CompletedTask;
        int remaining = RegionWaitMs(Stopwatch.GetElapsedTime(_regionClickTick).TotalMilliseconds, dragNext);
        return remaining == 0 ? Task.CompletedTask : TeleportTiming.Delay(remaining, ct);
    }

    private async Task<int?> SelectRegionAsync(string country, string name, bool dragNext = false)
    {
        if (!SeatMapDrag.Regions.TryGetValue(country, out var region) || region.Template != name)
            throw new NotSupportedException($"未识别的大地图区域入口 {country}");
        Diagnostic?.Invoke("map-region");
        using (var canvas = await ReadCanvasFrameAsync())
            if (HasTeleportPanel(canvas)) throw new NavigationFailure("地图详情仍然遮挡区域入口");
        await ClickAsync(1840, 1018);
        await TeleportTiming.Delay(TeleportTiming.AreaDrawerOpenInitialDelayMs, ct);
        using var header = GameVision.Load("RecognitionObject", "MapChoose.png");
        var target = await FindRegionAsync(country, name, header);
        if (target == null) return null;
        _regionClickTick = await ClickAsync(target.Value.X, target.Value.Y);
        await TeleportTiming.Delay(TeleportTiming.AreaDrawerCloseInitialDelayMs, ct);
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < TeleportTiming.AreaDrawerCloseTimeoutMs)
        {
            using var frame = CaptureMapFrame();
            if (frame != null && CanvasSlider(frame) is { } handle && !HasTeleportPanel(frame))
            {
                _switches++;
                await TeleportTiming.Delay(TeleportTiming.TeyvatPostDrawerCloseSettleMs, ct);
                await WaitForRegionInputAsync(dragNext);
                return handle.Y;
            }
            await TeleportTiming.Delay(15, ct);
        }
        // A swallowed selection can leave a fully open drawer. Close that
        // specific panel once and recover from measured terrain immediately.
        using (var stuck = CaptureMapFrame())
        {
            if (stuck != null && RegionDrawer(stuck, header) is { } close)
            {
                await CloseSidePanelAsync(close);
                return null;
            }
        }
        // Slow rendering: never drag from a predicted country centre until
        // the compass returns. Do not send a second selection or blind ESC.
        int actual = await WaitForMapAsync(MapRenderBudget, surface: new(null));
        _switches++;
        await WaitForRegionInputAsync(dragNext);
        return actual;
    }

    private static bool SameRegionHit(Point? previous, Point current) =>
        RegionList.Contains(current) && previous is { } prior && prior.DistanceTo(current) <= 4;

    private static bool HasRegionTitle(Mat frame, Mat header) =>
        GameVision.Match(frame, header, new Rect(1280, 0, 135, 80), .86) != null;

    private Point? RegionDrawer(Mat frame, Mat header) =>
        HasRegionTitle(frame, header) && vision.Slider(frame) != null ? PanelClose(frame) : null;

    private async Task<Point?> FindRegionAsync(string country, string name, Mat header)
    {
        var watch = Stopwatch.StartNew();
        long? opened = null;
        long nextOcr = 0;
        Point? previous = null;
        bool seenHeader = false, previousOcr = false;
        var normal = Path.Combine("switch", name + ".png");
        var selected = Path.Combine("switch", name + "b.png");
        while (watch.ElapsedMilliseconds < TeleportTiming.AreaDrawerPollTimeoutMs)
        {
            using var frame = CaptureMapFrame();
            if (frame != null && PanelClose(frame) is { } close && vision.Slider(frame) != null)
            {
                opened ??= watch.ElapsedMilliseconds;
                bool title = HasRegionTitle(frame, header);
                var hit = vision.Find(frame, normal, RegionList, green: true, minimum: .90)
                    ?? vision.Find(frame, selected, RegionList, green: true, minimum: .90);
                if (hit is { } icon)
                {
                    // The fixed drawer header and a strong region template
                    // suffice together. Otherwise require a stationary match.
                    if (title || !previousOcr && SameRegionHit(previous, icon)) return icon;
                    previous = icon;
                    previousOcr = false;
                }
                else if (title && watch.ElapsedMilliseconds - opened.Value >= TeleportTiming.AreaDrawerOcrFallbackDelayMs &&
                    watch.ElapsedMilliseconds >= nextOcr)
                {
                    var text = RegionText(game.ReadText(frame, RegionList), country);
                    if (text == null && name == "mengde")
                        text = RegionText(game.ReadText(frame, new Rect(1310, 96, 285, 91)), country);
                    if (previousOcr && text is { } label && SameRegionHit(previous, label))
                    {
                        Diagnostic?.Invoke("map-region-ocr");
                        return label;
                    }
                    // A missing option is actionable only on the known drawer,
                    // never on a detail pane which happens to mention a country.
                    if (text == null && seenHeader &&
                        watch.ElapsedMilliseconds >= TeleportTiming.AreaDrawerPollTimeoutMs * 3 / 4)
                    {
                        await CloseSidePanelAsync(close);
                        return null;
                    }
                    previous = text;
                    previousOcr = true;
                    nextOcr = watch.ElapsedMilliseconds + (text == null ? 150 : 15);
                }
                seenHeader = title;
            }
            else
            {
                opened = null;
                previous = null;
                seenHeader = false;
            }
            await TeleportTiming.Delay(15, ct);
        }
        if (seenHeader)
        {
            using var last = CaptureMapFrame();
            if (last != null && RegionDrawer(last, header) is { } close)
            {
                await CloseSidePanelAsync(close);
                return null;
            }
        }
        throw new NavigationFailure("未能确认大地图区域菜单或目标入口");
    }
}
