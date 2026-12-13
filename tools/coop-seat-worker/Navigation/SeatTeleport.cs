using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed record SeatTeleportPoint(string Type, string Country, WorldPoint Marker, WorldPoint Arrival, string Area = "");

internal sealed class SeatTeleportCatalog
{
    // The guest JS explicitly tests distance to this Sumeru arrival after pathing.
    // The Mingyun statue is selected by the separate 99 pot route.
    internal static readonly WorldPoint Statue = new(2297.3, -823.8);
    private readonly SeatTeleportPoint[] _points;

    public SeatTeleportCatalog(string bgiRoot)
    {
        var relative = Path.Combine("GameTask", "AutoTrackPath", "Assets", "tp.json");
        var packaged = Path.Combine(AppContext.BaseDirectory, relative);
        var path = File.Exists(packaged) ? packaged : Path.Combine(bgiRoot, relative);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var scene = json.RootElement.GetProperty("data").EnumerateArray()
            .Single(x => x.GetProperty("mapName").GetString() == "Teyvat");
        _points = scene.GetProperty("points").EnumerateArray().Select(x =>
            new SeatTeleportPoint(x.GetProperty("type").GetString() ?? "", x.GetProperty("country").GetString() ?? "",
                Point(x.GetProperty("position")), Point(x.GetProperty("tranPosition")),
                x.TryGetProperty("areas", out var areas) && areas.ValueKind == JsonValueKind.Array && areas.GetArrayLength() > 0
                    ? areas[0].GetString() ?? "" : "")).ToArray();
        if (_points.Length == 0)
            throw new InvalidDataException("提瓦特传送点目录为空。");

        static WorldPoint Point(JsonElement values) => new(values[2].GetDouble(), values[0].GetDouble());
    }

    public SeatTeleportPoint Resolve(WorldPoint request, bool force)
    {
        var nearest = _points.OrderBy(x => x.Marker.DistanceTo(request)).Take(2).ToArray();
        var tolerance = force ? 8 : 12;
        if (nearest.Length < 2 || nearest[0].Marker.DistanceTo(request) > tolerance || nearest[1].Marker.DistanceTo(request) < tolerance ||
            nearest[0].Type is not ("Goddess" or "TeleportWaypoint"))
            throw new NotSupportedException($"无法唯一确认路线传送点 ({request.X:F1}, {request.Y:F1})。");
        return nearest[0];
    }
}

internal sealed class SeatTeleport(string bgiRoot, IGameWindow game, SeatVision vision, CancellationToken ct) : IDisposable
{
    private SeatMapFeatures? _features;
    private readonly MapZoom _zoom = new();

    public async Task SelectAsync(SeatTeleportPoint point, Action<string>? progress)
    {
        int slider = await PrepareMapAsync(progress);
        var view = await TryReadMapAsync(2, slider);
        if (view == null && Math.Abs(slider - 585) >= 8)
        {
            slider = await SetZoomAsync(585);
            view = await TryReadMapAsync(2, slider);
        }
        if (!SeatMapDrag.Regions.TryGetValue(point.Country, out var region))
            throw new NotSupportedException($"区域 {point.Country} 的大地图入口不受支持。");

        var plan = Plan(view, point.Marker, region.Center, slider);
        var start = plan.SwitchRegion ? region.Center : SeatMapDrag.Position(view!.Value);
        progress?.Invoke($"估算距离 {start.DistanceTo(point.Marker):F0} · 滑块 {slider} → {plan.Travel}");
        SeatMapDrag drag;
        if (plan.SwitchRegion)
        {
            progress?.Invoke($"切换至{point.Country}");
            await SelectRegionAsync(point.Country, region.Template);
            slider = await SetZoomAsync(plan.Travel);
            view = null;
            drag = new(region.Center);
        }
        else
        {
            drag = new(start);
            if (plan.Travel != slider)
            {
                progress?.Invoke($"先调整地图缩放 · 滑块 {plan.Travel}");
                slider = await SetZoomAsync(plan.Travel);
                view = null;
            }
        }

        try
        {
            await SelectFromMapAsync(point, progress, drag, slider, view);
        }
        catch (NavigationFailure) when (drag.Stalled && !plan.SwitchRegion)
        {
            // A stalled gesture is detected before clicking. Never retry a confirmation
            // or reuse a projection from the old region.
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"地图连续两次未移动 · 切换至{point.Country}重新定位");
            await CloseSidePanelAsync();
            await SelectRegionAsync(point.Country, region.Template);
            var zoom = Plan(null, point.Marker, region.Center, slider).Travel;
            slider = await SetZoomAsync(zoom);
            await SelectFromMapAsync(point, progress, new(region.Center), slider, null);
        }
    }

    private async Task SelectFromMapAsync(SeatTeleportPoint point, Action<string>? progress,
        SeatMapDrag drag, int slider, MapTransform? view)
    {
        // A travel zoom may hide waypoints. The projection only decides when to stop
        // dragging. Always reacquire a real transform after a zoom or drag.
        if (slider > 545)
        {
            await ApproachAsync(drag, point.Marker, slider, progress, view);
            view = null;
        }
        var tried = new List<int>();
        string? lastFailure = null;
        foreach (var requested in new[] { slider, 532, 510, 490 })
        {
            if (requested > 545 || tried.Any(previous => Math.Abs(requested - previous) < 8)) continue;
            if (Math.Abs(requested - slider) >= 8)
            {
                progress?.Invoke($"目标区域定位 · 缩放滑块 {requested}");
                slider = await SetZoomAsync(requested);
                view = null;
            }
            var measured = await ApproachAsync(drag, point.Marker, slider, progress, view);
            view = null;
            if (measured is not { } map || !CanSelect(map, point.Marker, slider)) continue;
            var marker = map.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256));
            tried.Add(slider);
            var found = await MarkerReadyAsync(point, marker, slider);
            if (found is not { } detected)
            {
                var name = point.Type == "Goddess" ? "神像" : "传送锚点";
                lastFailure = $"目标位置未稳定显示{name}，请检查解锁状态和地图层级";
                progress?.Invoke(lastFailure);
                continue;
            }
            var click = detected.Center;
            progress?.Invoke($"模板定位 · 核对传送目标 ({click.X},{click.Y})");
            ct.ThrowIfCancellationRequested();
            game.Click(click.X, click.Y);
            if (detected.Locked)
            {
                // A grey marker may be inspected, but never trigger tracking.
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(110, ct);
                    using var detail = game.Capture();
                    if (PanelClose(detail) == null || !SelectionRing(detail, click)) continue;
                    if (!vision.CanTeleport(game, detail) &&
                        TargetIssue(detail, point, false) == null)
                    {
                        await CloseSidePanelAsync();
                        throw new NavigationFailure("目标锚点显示为灰色，详情中没有传送选项，请检查是否已解锁");
                    }
                }
                await CloseSidePanelAsync();
                lastFailure = "灰色图标未能核对目标详情，未执行传送";
                continue;
            }
            lastFailure = await TryConfirmAsync(point);
            if (lastFailure == null)
            {
                progress?.Invoke("目标核验通过 · 已按 F 传送");
                return;
            }
            progress?.Invoke(lastFailure + " · 重新定位");
        }
        throw new NavigationFailure(lastFailure ?? "未能在目标区域确认地图位置");
    }

    internal readonly record struct Marker(Point Center, bool Locked);

    internal static Point? FindMarker(GameTemplates templates, Mat frame, Point projected, string type) =>
        ProbeMarker(templates, frame, projected, type) is { Locked: false } hit ? hit.Center : null;

    internal static Marker? ProbeMarker(GameTemplates templates, Mat frame, Point projected, string type)
    {
        var area = new Rect(projected.X - 40, projected.Y - 62, 80, 104);
        bool Near(Point p) => Math.Abs(p.X - projected.X) <= 16 && Math.Abs(p.Y - projected.Y) <= 23;
        bool statue = type == "Goddess";
        if (templates.MapMarker(frame, area, statue, false) is { } hit && Near(hit))
        {
            using var core = new Mat(frame, new Rect(hit.X - 7, hit.Y - 14, 16, 20));
            using var blue = new Mat();
            Cv2.CvtColor(core, blue, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(blue, new Scalar(85, 60, 70), new Scalar(122, 255, 255), blue);
            if (Cv2.CountNonZero(blue) >= 32) return new Marker(hit, false);
        }
        return templates.MapMarker(frame, area, statue, true) is { } gray && Near(gray) ? new Marker(gray, true) : null;
    }

    private async Task<Marker?> MarkerReadyAsync(SeatTeleportPoint target, Point projected, int slider)
    {
        Marker? previous = null;
        for (int i = 0; i < 7; i++)
        {
            if (i > 0) await Task.Delay(75, ct);
            ct.ThrowIfCancellationRequested();
            using var frame = game.Capture();
            if (PanelClose(frame) != null || vision.Slider(frame, canvasOnly: true) is not { } actual || Math.Abs(actual.Y - slider) > 2)
                throw new NavigationFailure("点选前地图面板或缩放发生变化");
            var marker = ProbeMarker(vision, frame, projected, target.Type);
            if (marker is { } now && previous is { } before &&
                now.Locked == before.Locked && now.Center.DistanceTo(before.Center) <= 2) return now;
            if (i == 1 && marker == null)
            {
                // The pointer can mask the icon after a drag. Move it off the target once.
                ct.ThrowIfCancellationRequested();
                game.MoveTo(1510, 720);
            }
            previous = marker;
        }
        return null;
    }

    // Normalized game-client pixels. Allow the clear canvas below the task list,
    // but keep the complete selection ring clear of the details panel and HUD.
    private static bool Safe(double x, double y, double inset = 0) =>
        x >= 135 + inset && x <= 1370 - inset && y >= 150 + inset && y <= 935 - inset &&
        (x >= 430 + inset || y >= 475 + inset);

    internal static bool CanSelect(MapTransform map, WorldPoint target, int slider)
    {
        if (slider is < 464 or > 545 || !SeatMapDrag.ScaleMatches(map, slider)) return false;
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        return Safe(marker.X, marker.Y);
    }

    internal static bool FitsAfterZoom(MapTransform map, WorldPoint target, int slider)
    {
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        double ratio = SeatMapDrag.PixelsPerUnit(532) / SeatMapDrag.PixelsPerUnit(slider);
        return Safe(960 + (marker.X - 960) * ratio, 540 + (marker.Y - 540) * ratio, 35);
    }

    internal readonly record struct MapPlan(bool SwitchRegion, int Travel);

    internal static MapPlan Plan(MapTransform? view, WorldPoint target, WorldPoint region, int slider)
    {
        // Estimate input + settling time. Use the live map scale for the current
        // region. Only switch regions if even the extra menu time is worthwhile.
        MapPlan best = default;
        double bestCost = double.PositiveInfinity;
        void Consider(WorldPoint start, bool change, double calibration)
        {
            foreach (int zoom in new[] { slider, 532, 540, 565, 585, 596, 606 })
            {
                if (zoom != slider && ZoomReached(slider, zoom)) continue;
                double scale = SeatMapDrag.PixelsPerUnit(zoom) * calibration;
                double x = (target.X - start.X) * scale, y = (target.Y - start.Y) * scale;
                double cost = (change ? 700 : 0) + (zoom != slider ? ZoomCost(slider, zoom) : 0);
                if (zoom > 545) cost += ZoomCost(zoom, 532);
                double ratio = zoom > 545 ? SeatMapDrag.PixelsPerUnit(532) / SeatMapDrag.PixelsPerUnit(zoom) : 1;
                if (!Safe(960 - x * ratio, 540 - y * ratio, 35))
                {
                    var pan = SeatMapDrag.Estimate(x, y, zoom, measured: true);
                    cost += pan.Count * (475 + 5 * PanSteps(pan.X, pan.Y) +
                        (double.Hypot(pan.X, pan.Y) > 750 ? 45 : 0));
                    // A plan right at a viewport edge often needs another gesture.
                    if (!Safe(960 - (x - pan.Count * pan.X * 0.92) * ratio,
                        540 - (y - pan.Count * pan.Y * 0.92) * ratio, 40))
                        cost += 450;
                    // Prefer the better detailed map when the widest view saves no gesture.
                    if (zoom > 590 && zoom != slider) cost += 90;
                }
                if (cost >= bestCost) continue;
                bestCost = cost;
                best = new(change, zoom);
            }
        }
        if (view is { } map && SeatMapDrag.ScaleMatches(map, slider))
        {
            if (CanSelect(map, target, slider)) return new(false, slider);
            if (!ZoomReached(slider, 532) && FitsAfterZoom(map, target, slider)) return new(false, 532);
            Consider(SeatMapDrag.Position(map), false, 0.25 / map.Scale / SeatMapDrag.PixelsPerUnit(slider));
        }
        Consider(region, true, 1);
        return best;
    }

    private static bool ZoomReached(int actual, int target) =>
        Math.Abs(actual - target) <= 3 && (actual <= 545) == (target <= 545);

    private static int ZoomSteps(int delta) => Math.Clamp((Math.Abs(delta) + 24) / 25, 3, 6);
    private static int ZoomCost(int from, int to)
    {
        int ticks = (int)Math.Round(Math.Abs(to - from) / MapZoom.InitialStep);
        return ticks <= 14 ? 375 : 480 + 12 * ZoomSteps(from - to);
    }
    private static int PanSteps(int dx, int dy) => Math.Clamp((int)Math.Ceiling(double.Hypot(dx, dy) / 58), 6, 21);

    private Point? PanelClose(Mat frame) =>
        vision.Find(frame, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: 0.85);

    private async Task<int> PrepareMapAsync(Action<string>? progress)
    {
        using var initial = game.Capture();
        if (vision.Slider(initial) == null)
        {
            await game.ReturnMainAsync(ct);
            ct.ThrowIfCancellationRequested();
            game.Press("M");
        }
        else await CloseSidePanelAsync();
        int y = await WaitForMapAsync(TimeSpan.FromSeconds(4));
        progress?.Invoke($"核对当前地图位置 · 滑块 {y}");
        return y;
    }

    private async Task CloseSidePanelAsync()
    {
        using var frame = game.Capture();
        if (vision.Slider(frame) == null) throw new InvalidOperationException("未确认地图界面。");
        if (PanelClose(frame) is not { } close) return;
        ct.ThrowIfCancellationRequested();
        game.Click(close.X, close.Y);
        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(120, ct);
            using var next = game.Capture();
            if (vision.Slider(next, canvasOnly: true) != null && PanelClose(next) == null &&
                vision.Find(next, "GoTeleport.png", SeatVision.TeleportButton, minimum: 0.82) == null) return;
        }
        throw new NavigationFailure("无法确认地图侧栏已经关闭");
    }

    private async Task<string?> TryConfirmAsync(SeatTeleportPoint target)
    {
        bool selected = false;
        using var verifiedHeader = new Mat();
        bool verified = false;
        string reason = "点选后未出现传送详情";
        var interval = Stopwatch.StartNew();
        for (int retry = 0; retry < 13; retry++)
        {
            // Time already spent locating the map or reading the header counts towards
            // the frame interval. Do not sleep a second time on slower sessions.
            int gap = verified ? 75 : retry < 4 ? 95 : 120;
            int delay = gap - (int)interval.ElapsedMilliseconds;
            if (delay > 0) await Task.Delay(delay, ct);
            ct.ThrowIfCancellationRequested();
            using var frame = game.Capture();
            interval.Restart();
            if (PanelClose(frame) != null)
            {
                if (!vision.CanTeleport(game, frame))
                {
                    reason = "已打开详情，未识别到传送操作";
                    verified = false;
                    continue;
                }

                // Only reuse the text check for an unchanged title and location.
                // Each frame still needs a fresh projection, selection ring and action.
                using var header = new Mat(frame, new Rect(1430, 0, 435, 151));
                bool unchanged = verified && SameHeader(verifiedHeader, header);
                var issue = TargetIssue(frame, target, unchanged);
                if (issue != null)
                {
                    reason = issue;
                    verified = false;
                    continue;
                }
                if (!unchanged)
                {
                    reason = "传送详情未连续两帧通过核验";
                    header.CopyTo(verifiedHeader);
                    verified = true;
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                game.Press("F");
                return null;
            }
            verified = false;
            var iconName = target.Type == "Goddess" ? "StatueOfTheSeven.png" : "TeleportWaypoint.png";
            if (!selected && vision.Find(frame, iconName, SeatVision.MapPointList, minimum: 0.83) is { } choice)
            {
                ct.ThrowIfCancellationRequested();
                game.Click(choice.X + 30, choice.Y);
                selected = true;
            }
        }
        await CloseSidePanelAsync();
        return reason;
    }

    internal static bool SameHeader(Mat previous, Mat current)
    {
        using var diff = new Mat();
        Cv2.Absdiff(previous, current, diff);
        using var gray = new Mat();
        Cv2.CvtColor(diff, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, gray, 18, 255, ThresholdTypes.Binary);
        return Cv2.CountNonZero(gray) < 40;
    }

    private string? TargetIssue(Mat frame, SeatTeleportPoint target, bool verifiedHeader)
    {
        if (vision.Slider(frame) is not { } slider) return "点选后未读到地图缩放";
        if (ReadMap(frame, slider.Y) is not { } map || !SeatMapDrag.ScaleMatches(map, slider.Y))
            return "点选后无法复核地图位置";
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
        if (!SelectionRing(frame, marker)) return "目标点未检测到选中圆环";
        if (verifiedHeader) return null;

        string Read(Rect rect) => string.Concat(game.ReadText(frame, rect).Select(w => w.Text)).Replace(" ", "");
        var icon = target.Type == "Goddess" ? "StatueOfTheSeven.png" : "TeleportWaypoint.png";
        if (vision.Find(frame, icon, new Rect(1430, 0, 64, 78), minimum: 0.84) == null)
        {
            var title = Read(new(1480, 0, 355, 78));
            if (!(target.Type == "Goddess" ? title.Contains("七天神像") || title.Contains("新月神像") : title.Contains("传送锚点"))) return "未能核实传送点类型";
        }
        var location = Read(new(1445, 86, 420, 65));
        return location.Contains(target.Country, StringComparison.Ordinal) ||
            target.Area.Length > 0 && location.Contains(target.Area, StringComparison.Ordinal) ? null : "未能核实传送点所属区域";
    }

    internal static bool SelectionRing(Mat frame, Point marker)
    {
        if (marker.X is < 80 or > 1370 || marker.Y is < 100 or > 985) return false;
        // A2 normalized client captures show an annulus at radius 30–32. Allow for marker
        // elevation and small projection errors. Reject bright patches without a darker surround.
        for (int dy = -16; dy <= 6; dy += 2)
        for (int dx = -6; dx <= 6; dx += 2)
        {
            int hits = 0;
            for (int i = 0; i < 36; i++)
            {
                var (sin, cos) = Math.SinCos(i * Math.PI / 18);
                bool Light(int radius)
                {
                    var px = frame.At<Vec3b>(marker.Y + dy + (int)Math.Round(radius * sin),
                        marker.X + dx + (int)Math.Round(radius * cos));
                    return px.Item0 > 154 && px.Item1 > 173 && px.Item2 > 182 && Math.Abs(px.Item0 - px.Item2) < 65;
                }
                if (!Light(40) && (Light(29) || Light(31) || Light(33) || Light(35))) hits++;
            }
            if (hits >= 26) return true;
        }
        return false;
    }

    private async Task SelectRegionAsync(string country, string name)
    {
        // The same anchor opens the region menu in the 1920x1080 layout.
        ct.ThrowIfCancellationRequested();
        game.Click(1840, 1018);
        var menu = new Rect(1280, 75, 620, 930);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(160, ct);
            using var frame = game.Capture();
            if (vision.Find(frame, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: 0.78) is null)
                continue;
            var region = vision.Find(frame, Path.Combine("switch", name + ".png"), menu, green: true, minimum: 0.90)
                ?? vision.Find(frame, Path.Combine("switch", name + "b.png"), menu, green: true, minimum: 0.90);
            if (region is null && attempt >= 4)
            {
                var word = game.ReadText(frame, menu).FirstOrDefault(x => x.Text.Trim() == country);
                if (word is not null)
                    region = new Point(word.X + word.Width / 2, word.Y + word.Height / 2);
            }
            if (region is { } select)
            {
                ct.ThrowIfCancellationRequested();
                game.Click(select.X, select.Y);
                await Task.Delay(180, ct);
                await WaitForMapAsync(TimeSpan.FromSeconds(3));
                return;
            }
        }
        throw new NavigationFailure($"无法确认大地图的{country}区域入口");
    }

    private async Task<MapTransform?> ApproachAsync(SeatMapDrag drag, WorldPoint target, int slider,
        Action<string>? progress, MapTransform? initial)
    {
        for (int attempt = 0; attempt <= 12; attempt++)
        {
            // Only a measured transform can leave this method as a click candidate.
            var map = attempt == 0 && initial != null ? initial :
                await TryReadMapAsync(drag.Next(target, slider) is null ? 3 : 1, slider);
            var matched = map is { } fit && drag.Observe(fit, slider, target);
            if (matched && map is { } measured &&
                (slider > 545 ? FitsAfterZoom(measured, target, slider) : CanSelect(measured, target, slider)))
                return measured;
            if (drag.Next(target, slider, matched) is not { } move)
            {
                if (matched) return map;
                progress?.Invoke("目标区特征不足 · 尝试其他缩放");
                return null;
            }
            if (attempt == 12 || drag.BlindSteps >= 8)
                throw new TimeoutException("大地图拖动超出定位上限。");
            using var canvas = game.Capture();
            if (PanelClose(canvas) != null || vision.Slider(canvas, canvasOnly: true) is not { } actual ||
                Math.Abs(actual.Y - slider) > 2) throw new NavigationFailure("拖图前地图被遮挡或缩放改变");
            move = drag.Gesture(move.X, move.Y, slider);
            var start = vision.PanStart(canvas, move.X, move.Y, drag.RetryGesture);
            if (start == null)
            {
                move = (move.X * 3 / 4, move.Y * 3 / 4);
                start = vision.PanStart(canvas, move.X, move.Y, drag.RetryGesture);
            }
            if (start == null) throw new NavigationFailure("未找到避开图标的地图拖动位置");
            var gesture = drag.RetryGesture ? "地图未移动，换起点重拖" : matched ? "实测拖动" : "推算拖动";
            progress?.Invoke($"{gesture} · 滑块 {slider} · 位移 ({move.X},{move.Y})");
            await DragAsync(start.Value.X, start.Value.Y, move.X, move.Y, drag.RetryGesture);
            var expected = drag.Expected(move.X, move.Y, slider);
            drag.Advance(expected.X, expected.Y, slider);
            await WaitForMapAsync(TimeSpan.FromSeconds(3), slider);
        }
        throw new TimeoutException("大地图拖动后仍无法定位目标区域。");
    }

    private async Task<int> SetZoomAsync(int y)
    {
        bool wheelTried = false;
        int drags = 0;
        while (drags < 2)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = game.Capture();
            if (PanelClose(frame) != null || vision.Slider(frame, canvasOnly: true) is not { } slider)
                throw new NavigationFailure("缩放前未确认无遮挡的大地图");
            if (ZoomReached(slider.Y, y)) return slider.Y;
            int ticks = wheelTried ? 0 : _zoom.WheelNotches(slider.Y, y);
            if (ticks != 0)
            {
                wheelTried = true;
                game.MoveTo(960, 540);
                await Task.Delay(16, ct);
                for (int i = 0; i < Math.Abs(ticks); i++)
                {
                    if (i > 0 && _zoom.Interval > 0) await Task.Delay(_zoom.Interval, ct);
                    ct.ThrowIfCancellationRequested();
                    game.Wheel(Math.Sign(ticks) * 120);
                }
                await Task.Delay(70, ct);
            }
            else
            {
                await DragAsync(slider.X, slider.Y, 0, y - slider.Y, retry: drags > 0, zoom: true);
                drags++;
            }
            int actual = await WaitForMapAsync(TimeSpan.FromSeconds(3));
            if (ticks != 0) _zoom.Observe(slider.Y, actual, ticks);
            if (ZoomReached(actual, y)) return actual;
        }
        throw new NavigationFailure($"未能稳定调整到地图缩放 {y}");
    }

    private async Task DragAsync(int x, int y, int dx, int dy, bool retry = false, bool zoom = false)
    {
        void Move(int px, int py)
        {
            if (retry) game.MoveDragTo(px, py);
            else game.MoveTo(px, py);
        }
        ct.ThrowIfCancellationRequested();
        Move(x, y);
        await Task.Delay(retry ? 90 : zoom ? 24 : 55, ct);
        game.MouseDown("left");
        try
        {
            await Task.Delay(retry ? 120 : zoom ? 32 : 40, ct);
            double length = double.Hypot(dx, dy);
            double lead = zoom ? 0 : SeatMapDrag.Lead / Math.Max(length, SeatMapDrag.Lead);
            if (!zoom)
            {
                Move(x + (int)Math.Round(dx * lead), y + (int)Math.Round(dy * lead));
                await Task.Delay(80, ct);
            }
            int steps = retry ? Math.Clamp((int)Math.Ceiling(double.Hypot(dx, dy) / 42), 6, 30)
                : zoom ? ZoomSteps(dy) : PanSteps(dx, dy);
            for (int step = 1; step <= steps; step++)
            {
                ct.ThrowIfCancellationRequested();
                var t = step / (double)steps;
                var eased = lead + (1 - lead) * t * t * (3 - 2 * t);
                Move(x + (int)Math.Round(dx * eased), y + (int)Math.Round(dy * eased));
                if (retry || zoom || step % 3 == 0 || step == steps)
                    await Task.Delay(retry ? 22 : zoom ? 12 : 1, ct);
            }
            // Hold the endpoint to let map velocity settle before releasing.
            await Task.Delay(zoom ? (retry ? 65 : 40) : length > 750 ? 145 : 100, ct);
        }
        finally
        {
            game.MouseUp("left");
        }
    }

    private async Task<int> WaitForMapAsync(TimeSpan timeout, int? expected = null)
    {
        using var stable = new MapStability();
        var watch = Stopwatch.StartNew();
        bool seen = false;
        while (watch.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = game.Capture();
            if (vision.Slider(frame, canvasOnly: true) is { } slider && PanelClose(frame) == null &&
                (expected == null || Math.Abs(slider.Y - expected.Value) <= 2))
            {
                seen = true;
                if (stable.Observe(frame, slider.Y)) return slider.Y;
            }
            else stable.Reset();
            await Task.Delay(85, ct);
        }
        throw new NavigationFailure(seen ? "地图缩放或地形持续变化，未能确认稳定画面" :
            "未识别到无遮挡且缩放正确的大地图");
    }

    private async Task<MapTransform?> TryReadMapAsync(int attempts, int slider)
    {
        for (int retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = game.Capture();
            if (PanelClose(frame) != null || vision.Slider(frame, canvasOnly: true) is not { } actual || Math.Abs(actual.Y - slider) > 2)
            {
                if (retry >= 2) throw new NavigationFailure("拖动时大地图被遮挡或缩放发生变化");
            }
            else
            {
                if (ReadMap(frame, slider) is { } transform && SeatMapDrag.ScaleMatches(transform, slider))
                    return transform;
                if (retry + 1 >= attempts) return null;
            }
            await Task.Delay(145, ct);
        }
    }

    private MapTransform? ReadMap(Mat frame, int slider) =>
        MapLandmarks.Locate(frame, slider) ?? LocateMap(_features ??= new SeatMapFeatures(bgiRoot, 256), frame);

    internal static MapTransform? LocateMap(SeatMapFeatures features, Mat frame)
    {
        using var gray = new Mat();
        using var small = new Mat();
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, small, new Size(480, 270), interpolation: InterpolationFlags.Area);
        using var mask = new Mat(small.Height, small.Width, MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(mask, new Rect(29, 25, 423, 217), Scalar.White, -1);
        if (features.Locate(small, mask, null) is not { } match)
            return null;
        return match with { A = match.A / 4, B = match.B / 4 };
    }

    public void Dispose() => ReleaseMap();

    internal void ReleaseMap()
    {
        _features?.Dispose();
        _features = null;
    }
}
