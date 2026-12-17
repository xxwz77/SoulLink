using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed record SeatTeleportPoint(string Type, string Country, WorldPoint Marker, WorldPoint Arrival,
    string Area = "", SeatMapLayer? Layer = null);

internal sealed class SeatTeleportCatalog
{
    // The guest JS explicitly tests distance to this Sumeru arrival after pathing.
    internal static readonly WorldPoint Statue = new(2297.3, -823.8);
    private readonly SeatTeleportPoint[] _points;

    public SeatTeleportCatalog(string bgiRoot) : this(ReadCatalog(bgiRoot)) { }

    private static byte[] ReadCatalog(string bgiRoot)
    {
        var relative = Path.Combine("GameTask", "AutoTrackPath", "Assets", "tp.json");
        var packaged = Path.Combine(AppContext.BaseDirectory, relative);
        var path = File.Exists(packaged) ? packaged : Path.Combine(bgiRoot, relative);
        return ExecutionData.MapBytes(path);
    }

    internal SeatTeleportCatalog(byte[] catalog)
    {
        using var json = SeatRoute.Document(catalog);
        var scene = json.RootElement.GetProperty("data").EnumerateArray()
            .Single(x => x.GetProperty("mapName").GetString() == "Teyvat");
        _points = scene.GetProperty("points").EnumerateArray().Select(x =>
        {
            string[] areas = x.TryGetProperty("areas", out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Select(area => area.GetString() ?? "").ToArray() : [];
            return new SeatTeleportPoint(x.GetProperty("type").GetString() ?? "", x.GetProperty("country").GetString() ?? "",
                Point(x.GetProperty("position")), Point(x.GetProperty("tranPosition")),
                areas.FirstOrDefault() ?? "", x.TryGetProperty("id", out var id) && id.TryGetInt32(out int number) &&
                    number == 549 && areas.Contains(SeatMapLayer.ScepterHall.Name, StringComparer.Ordinal)
                        ? SeatMapLayer.ScepterHall : null);
        }).ToArray();
        if (_points.Length == 0)
            throw new InvalidDataException("提瓦特传送点目录为空。");

        static WorldPoint Point(JsonElement values)
        {
            var p = new WorldPoint(values[2].GetDouble(), values[0].GetDouble());
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                throw new InvalidDataException("传送点坐标无效。");
            return p;
        }
    }

    internal IEnumerable<WorldPoint> Nearby(SeatTeleportPoint target) =>
        _points.Where(p => p != target && p.Type == "TeleportWaypoint" && p.Country == target.Country &&
            p.Layer == target.Layer && p.Marker.DistanceTo(target.Marker) <= 750).Select(p => p.Marker);

    public SeatTeleportPoint Resolve(WorldPoint request, bool force)
    {
        var nearest = _points.OrderBy(x => x.Marker.DistanceTo(request)).Take(2).ToArray();
        var tolerance = force ? 8 : 12;
        if (!double.IsFinite(request.X) || !double.IsFinite(request.Y) || nearest.Length < 2)
            throw new NotSupportedException($"传送点未匹配，允许偏差 {tolerance}。");
        if (nearest[0].Marker.DistanceTo(request) > tolerance)
        {
            // Some BGI recordings store tranPosition (where the player appears)
            // instead of position (the clickable icon). Never click the arrival
            // coordinates, widen the icon search, or infer a different facility.
            var arrivals = _points.Where(p => p.Arrival.DistanceTo(request) <= 4).Take(2).ToArray();
            if (arrivals.Length == 0)
                throw new NotSupportedException("未匹配地图图标或已记录的落点。");
            if (arrivals.Length != 1 || !ReferenceEquals(arrivals[0], nearest[0]) ||
                nearest[1].Marker.DistanceTo(request) <= nearest[0].Marker.DistanceTo(request))
                throw new NotSupportedException("传送落点不唯一或与图标冲突。");
        }
        if (nearest[1].Marker.DistanceTo(request) <= tolerance)
            throw new NotSupportedException("传送点不唯一。");
        if (nearest[0].Type is not ("Goddess" or "TeleportWaypoint"))
            throw new NotSupportedException($"不支持传送设施 {nearest[0].Type}。");
        return nearest[0];
    }
}

internal sealed partial class SeatTeleport(string bgiRoot, IGameWindow game, SeatVision vision, CancellationToken lifetime) : IDisposable
{
    private static readonly TimeSpan SelectionBudget = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan MapOpenBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MapRenderBudget = TimeSpan.FromSeconds(24);
    private static readonly TimeSpan PanelBudget = TimeSpan.FromSeconds(14);
    private static readonly TimeSpan InputResponseWindow = TimeSpan.FromMilliseconds(1400);
    private Task<IMapFeatures>? _features;
    private Task<IMapFeatures> MapIndex => _features ??= Task.Run(() =>
        ExecutionData.SharedMap(256) ?? SeatMapFeatures.PrepareGlobal(bgiRoot));
    private static int MapPoll(TimeSpan elapsed) => elapsed.TotalMilliseconds < 1200 ? 50 : PollInterval(elapsed);
    private readonly MapZoom _zoom = new();
    private int _pans, _zooms, _switches;
    private CancellationTokenSource? _selectionLimit;
    private CancellationToken ct => _selectionLimit?.Token ?? lifetime;
    internal Action<string>? Diagnostic { get; set; }
    internal DebugShots? Shots { get; set; }

    internal static int PollInterval(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds < 850 ? 100 : elapsed.TotalSeconds < 4 ? 190 : elapsed.TotalSeconds < 12 ? 400 : 650;

    public async Task SelectAsync(SeatTeleportPoint point, Action<string>? progress, WorldPoint? player = null)
    {
        if (_selectionLimit != null) throw new InvalidOperationException("大地图操作已在执行。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        limit.CancelAfter(SelectionBudget);
        _selectionLimit = limit;
        _pans = _zooms = _switches = 0;
        try { await SelectCoreAsync(point, progress, player); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw new NavigationFailure("大地图定位超时，未能确认目标锚点并传送");
        }
        finally
        {
            _selectionLimit = null;
            Diagnostic?.Invoke($"map-total-pan-{_pans}-zoom-{_zooms}-region-{_switches}");
        }
    }

    private async Task SelectCoreAsync(SeatTeleportPoint point, Action<string>? progress, WorldPoint? player)
    {
        // Build the immutable global index while the map is opening.
        _ = MapIndex;
        int slider = await PrepareMapAsync(progress);
        slider = await ReturnMapToSurfaceAsync(slider, progress);
        if (!SeatMapDrag.Regions.TryGetValue(point.Country, out var region))
            throw new NotSupportedException($"区域 {point.Country} 的大地图入口不受支持。");
        bool layered = point.Layer != null;
        var view = await TryReadMapAsync(2, slider);
        // The player is only a hint for skipping a redundant search zoom.
        // Never turn it into a measured canvas, drag origin or click location.
        if (view == null && Math.Abs(slider - 585) >= 8 &&
            !PreferRegion(player, point.Marker, region.Center, slider, layered))
        {
            slider = await SetZoomAsync(585);
            view = await TryReadMapAsync(2, slider);
        }
        var plan = Plan(view, point.Marker, region.Center, slider, layered: layered);
        bool triedRegion = plan.SwitchRegion;
        if (plan.SwitchRegion)
        {
            progress?.Invoke($"切换至{point.Country}");
            if (await SelectRegionAsync(point.Country, region.Template) is int actual)
            {
                slider = actual;
                view = await TryReadMapAsync(1, slider, point);
                plan = Plan(view, point.Marker, region.Center, slider, allowSwitch: view == null, layered: layered);
            }
            else
            {
                // Closing the menu can shift the map. Discard the pre-menu
                // transform and only drag from a newly measured canvas.
                (view, slider) = await RecoverRegionAsync(progress);
                plan = Plan(view, point.Marker, region.Center, slider, allowSwitch: false, layered: layered);
            }
        }
        var start = plan.SwitchRegion ? region.Center : SeatMapDrag.Position(view!.Value);
        progress?.Invoke($"估算距离 {start.DistanceTo(point.Marker):F0} · 滑块 {slider} → {plan.Travel} · 预计拖动 {plan.Pans} 次 · 缩放 {plan.Zooms} 次");
        Diagnostic?.Invoke($"map-plan-pan-{plan.Pans}-zoom-{plan.Zooms}-region-{_switches}");
        var drag = new SeatMapDrag(start);
        if (plan.Travel != slider)
        {
            slider = await SetZoomAsync(plan.Travel);
            view = null;
        }

        try
        {
            await SelectFromMapAsync(point, progress, drag, slider, view);
        }
        catch (NavigationFailure) when ((drag.Stalled || drag.LostProjection) && !triedRegion)
        {
            // A stalled gesture is detected before clicking. Never retry a confirmation
            // or reuse a projection from the old region.
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"地图移动未确认 · 切换至{point.Country}重新定位");
            await CloseSidePanelAsync();
            if (await SelectRegionAsync(point.Country, region.Template) is not int actual)
                throw new NavigationFailure("地图拖动未响应且未找到目标区域入口");
            view = await TryReadMapAsync(1, actual, point);
            var retry = Plan(view, point.Marker, region.Center, actual, allowSwitch: view == null, layered: layered);
            var center = view is { } observed ? SeatMapDrag.Position(observed) : region.Center;
            slider = retry.Travel == actual ? actual : await SetZoomAsync(retry.Travel);
            await SelectFromMapAsync(point, progress, new(center), slider, slider == actual ? view : null);
        }
    }

    private async Task SelectFromMapAsync(SeatTeleportPoint point, Action<string>? progress,
        SeatMapDrag drag, int slider, MapTransform? view)
    {
        // A travel zoom may hide waypoints. The projection only decides when to stop
        // dragging. Always reacquire a real transform after a zoom or drag.
        if (slider > 545)
        {
            await ApproachAsync(drag, point, slider, progress, view);
            view = null;
        }
        var tried = new List<int>();
        string? lastFailure = null;
        var zooms = SelectionZooms(slider, point.Layer != null);
        foreach (var requested in zooms)
        {
            if (requested > 545 || tried.Any(previous => Math.Abs(requested - previous) < 8)) continue;
            if (Math.Abs(requested - slider) >= 8)
            {
                progress?.Invoke($"目标区域定位 · 缩放滑块 {requested}");
                slider = await SetZoomAsync(requested);
                view = null;
            }
            var measured = await ApproachAsync(drag, point, slider, progress, view);
            view = null;
            if (measured is not { } map || !CanSelect(map, point.Marker, slider)) continue;
            var marker = map.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256));
            tried.Add(slider);
            if (point.Type == "TeleportWaypoint" && slider > 495 && Crowded(point, map, marker))
            {
                progress?.Invoke("邻近锚点过密，放大后重新定位");
                continue;
            }
            Diagnostic?.Invoke("map-target");
            var found = await MarkerReadyAsync(point, marker, slider, map);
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
            Diagnostic?.Invoke("map-detail");
            if (detected.Locked)
            {
                // A grey marker may be inspected, but never trigger tracking.
                var watch = Stopwatch.StartNew();
                int stableWithoutAction = 0;
                int stableWithAction = 0;
                while (watch.Elapsed < PanelBudget)
                {
                    await Task.Delay(PollInterval(watch.Elapsed), ct);
                    using var detail = GameVision.CaptureIfAvailable(game);
                    bool panel = detail != null && PanelClose(detail) != null;
                    bool ring = panel && SelectionRing(detail!, click);
                    bool canTeleport = (ring || panel) && vision.CanTeleport(game, detail!);
                    stableWithAction = canTeleport ? stableWithAction + 1 : 0;
                    if (stableWithAction >= 2)
                    {
                        // Never use the grey icon itself as proof. Recheck the complete
                        // target on fresh frames when its action is in fact available.
                        lastFailure = await TryConfirmAsync(point, map);
                        if (lastFailure == null) return;
                        break;
                    }
                    if (panel && watch.ElapsedMilliseconds >= 2800) break;
                    bool locked = ring && !canTeleport &&
                        TargetIssue(detail!, point, false, map) == null;
                    stableWithoutAction = locked ? stableWithoutAction + 1 : 0;
                    if (stableWithoutAction >= 2 && watch.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        await CloseSidePanelAsync();
                        throw new NavigationFailure("目标锚点显示为灰色，详情中没有传送选项，请检查是否已解锁");
                    }
                }
                await CloseSidePanelAsync();
                slider = await ReturnMapToSurfaceAsync(slider, progress);
                lastFailure = "灰色图标未能核对目标详情，未执行传送";
                continue;
            }
            lastFailure = await TryConfirmAsync(point, map);
            if (lastFailure == null)
            {
                progress?.Invoke("目标核验通过 · 已点击传送");
                return;
            }
            Diagnostic?.Invoke(lastFailure switch
            {
                "等待目标锚点的地下地图层级" => "map-reject-layer",
                "点选后无法复核地下地图位置" or "点选后无法复核地图位置" => "map-reject-projection",
                "点选后所显示的地图层级与目标不符" => "map-reject-badge",
                "目标点未检测到选中圆环" => "map-reject-ring",
                "已打开详情，未识别到传送操作" => "map-reject-action",
                "未能核实传送点类型" or "未能核实传送点所属区域" => "map-reject-header",
                _ => "map-reject-detail"
            });
            progress?.Invoke(lastFailure + " · 重新定位");
            slider = await ReturnMapToSurfaceAsync(slider, progress);
        }
        throw new NavigationFailure(lastFailure ?? "未能在目标区域确认地图位置");
    }

    internal readonly record struct Marker(Point Center, bool Locked);

    internal static Point? FindMarker(GameTemplates templates, Mat frame, Point projected, string type) =>
        ProbeMarker(templates, frame, projected, type) is { Locked: false } hit ? hit.Center : null;

    internal static Marker? ProbeMarker(GameTemplates templates, Mat frame, Point projected, string type, bool allowPartial = false)
    {
        var area = new Rect(projected.X - 40, projected.Y - 62, 80, 104);
        bool Near(Point p) => Math.Abs(p.X - projected.X) <= 16 && Math.Abs(p.Y - projected.Y) <= 23;
        bool statue = type == "Goddess";
        if (templates.MapMarker(frame, area, statue, false) is { } hit && Near(hit))
        {
            if (BlueCore(frame, hit)) return new Marker(hit, false);
        }
        if (allowPartial && type == "TeleportWaypoint" && templates is SeatVision seatVision &&
            seatVision.WaypointBesidePlayer(frame, projected) is { } besidePlayer)
            return new Marker(besidePlayer, false);
        return templates.MapMarker(frame, area, statue, true) is { } gray && Near(gray) ? new Marker(gray, true) : null;
    }

    private async Task<Marker?> MarkerReadyAsync(SeatTeleportPoint target, Point projected, int slider, MapTransform? measured = null)
    {
        Marker? previous = null;
        var watch = Stopwatch.StartNew();
        bool moved = false;
        int missing = 0;
        long? missingSince = null;
        while (watch.Elapsed < PanelBudget)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game);
            bool canvas = frame != null && CanvasSlider(frame) is { } actual && Math.Abs(actual.Y - slider) <= 2;
            var marker = canvas ? ProbeMarker(vision, frame!, projected, target.Type, allowPartial: true) : null;
            if (canvas && target.Type == "TeleportWaypoint" && measured is { } map)
            {
                marker = RefineMarker(frame!, target, map, projected, marker);
                // Repeated teleports can put the player directly over the
                // requested pin. Use an independent terrain fit and the
                // player silhouette only to OPEN details. Region, layer,
                // ring and action still need fresh positive confirmations.
                if (marker == null && moved && !Crowded(target, map, projected) &&
                    PlayerOccludesPin(frame!, projected) &&
                    ReadMap(frame!, slider, target) is { } fresh && SeatMapDrag.ScaleMatches(fresh, slider) &&
                    fresh.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256)).DistanceTo(projected) <= 4)
                    marker = new Marker(projected, false);
            }
            if (marker is { } now && previous is { } before &&
                now.Locked == before.Locked && now.Center.DistanceTo(before.Center) <= 2) return now;
            if (!moved && canvas && marker == null && ++missing >= 2)
            {
                // The pointer can mask the icon after a drag. Move it off the target once.
                ct.ThrowIfCancellationRequested();
                game.MoveTo(1510, 720);
                moved = true;
            }
            if (canvas && marker == null)
                missingSince ??= watch.ElapsedMilliseconds;
            else
                missingSince = null;
            if (moved && watch.ElapsedMilliseconds - missingSince >= 2500) break;
            previous = marker;
            await Task.Delay(PollInterval(watch.Elapsed), ct);
        }
        return null;
    }

    // Normalized game-client pixels. Allow the clear canvas below the task list,
    // but keep the complete selection ring clear of the details panel and HUD.
    private static bool Safe(double x, double y, double inset = 0) =>
        x >= 135 + inset && x <= 1370 - inset && y >= 150 + inset && y <= 935 - inset &&
        (x >= 430 + inset || y >= 475 + inset);

    // Underground waypoints need a visible floor badge and neighbours for
    // registration after the panel opens. Separate travel and selection zooms.
    internal static int[] SelectionZooms(int slider, bool layered) =>
        layered && slider > 518 ? [510, 490, 532, slider] :
        slider <= 545 ? [slider, 510, 490, 532] : [slider, 532, 510, 490];

    internal static bool WithinLayerFocus(Point marker) =>
        Math.Abs(marker.X - 960) <= 290 && Math.Abs(marker.Y - 540) <= 210;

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

    internal readonly record struct MapPlan(bool SwitchRegion, int Travel, int Pans = 0, int Zooms = 0);

    internal static bool PreferRegion(WorldPoint? player, WorldPoint target, WorldPoint region, int slider, bool layered)
    {
        if (player is not { } at || !double.IsFinite(at.X) || !double.IsFinite(at.Y)) return false;
        var point = SeatMapFeatures.ImagePoint(at, 256);
        double scale = .25 / SeatMapDrag.PixelsPerUnit(slider);
        var estimate = new MapTransform(scale, 0, point.X - 960*scale, point.Y - 540*scale);
        return Plan(estimate, target, region, slider, layered: layered).SwitchRegion;
    }

    internal static MapPlan Plan(MapTransform? view, WorldPoint target, WorldPoint region, int slider,
        bool allowSwitch = true, bool layered = false)
    {
        // Estimate input + settling time. Use the live map scale for the current
        // region. Only switch regions if even the extra menu time is worthwhile.
        MapPlan best = default;
        double bestCost = double.PositiveInfinity;
        void Consider(WorldPoint start, bool change, double calibration)
        {
            foreach (int zoom in new[] { slider, 510, 532, 540, 565, 575, 585, 596, 606 })
            {
                // A layer badge requires a closer selection view. Never pay
                // for an intermediate selection zoom that will be discarded.
                if (layered ? zoom is > 518 and <= 545 : zoom is 510 or 575 && zoom != slider) continue;
                if (zoom != slider && ZoomReached(slider, zoom)) continue;
                double scale = SeatMapDrag.PixelsPerUnit(zoom) * calibration;
                double x = (target.X - start.X) * scale, y = (target.Y - start.Y) * scale;
                double cost = (change ? 1050 : 0) + (zoom != slider ? ZoomCost(slider, zoom) : 0);
                int final = layered ? 510 : 532;
                int pans = 0, zooms = zoom == slider ? 0 : 1;
                if (zoom > 545) { cost += ZoomCost(zoom, final); zooms++; }
                double ratio = zoom > 545 ? SeatMapDrag.PixelsPerUnit(final) / SeatMapDrag.PixelsPerUnit(zoom) : 1;
                bool Fits() => layered ? Math.Abs(x * ratio) <= 290 && Math.Abs(y * ratio) <= 210
                    : Safe(960 - x * ratio, 540 - y * ratio, 35);
                if (!Fits())
                {
                    // Compare actual bounded strokes at each zoom before touching
                    // the map. Expected already includes friction. Reserve
                    // another 4% for input loss when comparing candidates.
                    var preview = new SeatMapDrag(start);
                    for (int step = 0; step < 8; step++)
                    {
                        var pan = layered ? SeatMapDrag.FocusMove(x, y) : SeatMapDrag.Estimate(x, y, zoom, measured: true);
                        var pointer = preview.Gesture(pan.X, pan.Y, zoom);
                        double factor = SeatMapDrag.InteriorScale(pointer.X, pointer.Y, false);
                        int dx = (int)Math.Round(pointer.X * factor), dy = (int)Math.Round(pointer.Y * factor);
                        var shift = preview.Expected(dx, dy, zoom);
                        pans++;
                        cost += 430 + 16 * PanSteps(dx, dy);
                        x -= shift.X * 0.96;
                        y -= shift.Y * 0.96;
                        if (Fits()) break;
                    }
                    if (!Fits()) continue;
                    // Prefer the better detailed map when the widest view saves no gesture.
                    if (zoom > 590 && zoom != slider) cost += 90;
                }
                if (cost >= bestCost) continue;
                bestCost = cost;
                best = new(change, zoom, pans, zooms);
            }
        }
        if (view is { } map && SeatMapDrag.ScaleMatches(map, slider))
        {
            if (CanSelect(map, target, slider) && (!layered || slider <= 518 &&
                WithinLayerFocus(map.ToScreen(SeatMapFeatures.ImagePoint(target, 256))))) return new(false, slider);
            if (!layered && !ZoomReached(slider, 532) && FitsAfterZoom(map, target, slider)) return new(false, 532, Zooms: 1);
            Consider(SeatMapDrag.Position(map), false, 0.25 / map.Scale / SeatMapDrag.PixelsPerUnit(slider));
        }
        if (allowSwitch) Consider(region, true, 1);
        if (!double.IsFinite(bestCost)) throw new NavigationFailure("没有可验证的地图起点或目标超出安全拖动范围");
        return best;
    }

    private static bool ZoomReached(int actual, int target) =>
        Math.Abs(actual - target) <= 3 && (actual <= 545) == (target <= 545);

    private static int ZoomSteps(int delta) => Math.Clamp((Math.Abs(delta) + 24) / 25, 3, 6);
    private static int ZoomCost(int from, int to)
    {
        int ticks = (int)Math.Round(Math.Abs(to - from) / MapZoom.InitialStep);
        return ticks <= 14 ? 285 : 460 + 12 * ZoomSteps(from - to);
    }
    private static int PanSteps(int dx, int dy) => Math.Clamp((int)Math.Ceiling(double.Hypot(dx, dy) / 145), 5, 8);

    private Point? PanelClose(Mat frame) =>
        vision.Find(frame, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: 0.85);

    private Point? CanvasSlider(Mat frame) =>
        PanelClose(frame) == null ? vision.Slider(frame, canvasOnly: true) : null;

    private async Task<int> PrepareMapAsync(Action<string>? progress)
    {
        Diagnostic?.Invoke("map-open");
        using var screens = new GameScreens();
        var recovery = new ScreenRecovery(game is GameWindow window ? window.Consult : null);
        var watch = Stopwatch.StartNew();
        long nextRecovery = 1_200;
        int worldFrames = 0;
        while (watch.Elapsed < MapOpenBudget)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game, fresh: worldFrames > 0);
            if (frame != null && vision.Slider(frame) != null)
            {
                if (PanelClose(frame) is { } close)
                    await CloseSidePanelAsync(close);
                return await ConfirmCanvasAsync();
            }
            if (frame != null && vision.IsMain(frame))
            {
                recovery.InterruptObservation();
                if (++worldFrames >= 2)
                {
                    ct.ThrowIfCancellationRequested();
                    game.Press("M");
                    return await ConfirmCanvasAsync();
                }
            }
            else
            {
                worldFrames = 0;
                // A blank or incomplete transition never justifies blind Escape/M input.
                if (frame == null)
                    recovery.InterruptObservation();
                else if (watch.ElapsedMilliseconds >= nextRecovery &&
                    recovery.ReturnIfStable(game, screens.Detect(game, frame, knownHud: false), ct, frame))
                    nextRecovery = watch.ElapsedMilliseconds + 1_300;
            }
            // The second HUD sample must be fresh, but an already visible
            // HUD need not wait for the slower recovery poll.
            await Task.Delay(worldFrames == 1 ? 25 : PollInterval(watch.Elapsed), ct);
        }
        throw new NavigationFailure("打开大地图前未确认主界面或地图");

        async Task<int> ConfirmCanvasAsync()
        {
            int y = await WaitForMapAsync(MapOpenBudget);
            progress?.Invoke($"核对当前地图位置 · 滑块 {y}");
            return y;
        }
    }

    private async Task CloseSidePanelAsync(Point? close = null)
    {
        bool clicked = false;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < PanelBudget)
        {
            ct.ThrowIfCancellationRequested();
            if (!clicked && close is { } button)
            {
                game.Click(button.X, button.Y);
                clicked = true;
                await Task.Delay(110, ct);
            }
            using var frame = GameVision.CaptureIfAvailable(game);
            if (frame != null)
            {
                if (CanvasSlider(frame) != null && vision.Find(frame, "GoTeleport.png", SeatVision.TeleportButton, minimum: 0.82) == null)
                    return;
                if (!clicked && vision.Slider(frame) != null && PanelClose(frame) is { } found)
                {
                    close = found;
                    continue;
                }
            }
            await Task.Delay(PollInterval(watch.Elapsed), ct);
        }
        throw new NavigationFailure("无法确认地图侧栏已经关闭");
    }

    private async Task<string?> TryConfirmAsync(SeatTeleportPoint target, MapTransform selectionMap)
    {
        int choiceClicks = 0;
        long retryChoiceAt = 0;
        long? ambiguousSince = null;
        Point? lastChoice = null, clickedChoice = null;
        using var verifiedHeader = new Mat();
        Point? verifiedAction = null;
        string reason = "点选后未出现传送详情";
        var interval = Stopwatch.StartNew();
        var watch = Stopwatch.StartNew();
        string? lastRejection = null;
        long rejectionSince = 0;
        while (watch.Elapsed < PanelBudget)
        {
            // Time already spent locating the map or reading the header counts towards
            // the frame interval. Do not sleep a second time on slower sessions.
            int gap = verifiedAction.HasValue ? 60 : MapPoll(watch.Elapsed);
            int delay = gap - (int)interval.ElapsedMilliseconds;
            if (delay > 0) await Task.Delay(delay, ct);
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
            interval.Restart();
            if (frame == null)
            {
                verifiedAction = null;
                lastChoice = null;
                lastRejection = null;
                continue;
            }
            if (PanelClose(frame) != null)
            {
                lastChoice = null;
                if (vision.FindTeleportAction(game, frame) is not { } action)
                {
                    verifiedAction = null;
                    if (PersistentRejection("已打开详情，未识别到传送操作")) break;
                    continue;
                }

                // Only reuse the text check for an unchanged title and location.
                // Each frame still needs a fresh projection, selection ring and action.
                using var header = new Mat(frame, new Rect(1430, 0, 435, 151));
                bool unchanged = verifiedAction is { } priorAction && priorAction.DistanceTo(action) <= 4 &&
                    SameHeader(verifiedHeader, header);
                var issue = TargetIssue(frame, target, unchanged, selectionMap);
                if (issue != null)
                {
                    verifiedAction = null;
                    if (PersistentRejection(issue)) break;
                    continue;
                }
                lastRejection = null;
                if (!unchanged)
                {
                    reason = "传送详情未连续两帧通过核验";
                    header.CopyTo(verifiedHeader);
                    verifiedAction = action;
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                game.Click(action.X, action.Y);
                return null;
            }
            verifiedAction = null;
            lastRejection = null;
            // This click only opens details. Recheck the original projection,
            // layer, selection ring, header and action before committing.
            var candidate = vision.TeleportChoice(frame, target.Type, target.Layer != null, out bool ambiguous);
            if (!ambiguous) ambiguousSince = null;
            else if (watch.ElapsedMilliseconds - (ambiguousSince ??= watch.ElapsedMilliseconds) >= 550)
            {
                reason = "同类传送候选无法区分，调整缩放重新定位";
                break;
            }
            if (candidate is not { } choice || clickedChoice is { } sent && sent.DistanceTo(choice) > 3)
            {
                lastChoice = null;
                continue;
            }
            if (watch.ElapsedMilliseconds < retryChoiceAt) continue;
            if (choiceClicks >= 2)
            {
                reason = "传送候选菜单未响应，重新核对地图";
                break;
            }
            if (lastChoice is not { } before || before.DistanceTo(choice) > 3)
            {
                ct.ThrowIfCancellationRequested();
                game.MoveTo(choice.X, choice.Y);
                lastChoice = choice;
                continue;
            }
            ct.ThrowIfCancellationRequested();
            Diagnostic?.Invoke("map-choice");
            game.Click(choice.X, choice.Y);
            clickedChoice = choice;
            choiceClicks++;
            lastChoice = null;
            retryChoiceAt = watch.ElapsedMilliseconds + 850;
        }
        await CloseSidePanelAsync();
        return reason;

        bool PersistentRejection(string issue)
        {
            reason = issue;
            if (issue != lastRejection)
            {
                lastRejection = issue;
                rejectionSince = watch.ElapsedMilliseconds;
            }
            return watch.ElapsedMilliseconds >= 2200 &&
                watch.ElapsedMilliseconds - rejectionSince >= 1000;
        }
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

    private string? TargetIssue(Mat frame, SeatTeleportPoint target, bool verifiedHeader, MapTransform selectionMap)
    {
        var read = vision.Slider(frame);
        bool partial = read == null;
        // The panel dims the slider over snow. A partial slider alone is
        // never evidence for a click. Require the action, full fresh map
        // transform, original projection and ring on both confirmation frames.
        if (partial && target.Layer == null && PanelClose(frame) != null &&
            vision.Find(frame, "MapScaleButton.png", GameTemplates.MapSlider, minimum: .64)
                is { X: >= 43 and <= 53, Y: >= 464 and <= 616 } candidate &&
            SeatMapDrag.ScaleMatches(selectionMap, candidate.Y) && vision.CanTeleport(game, frame))
            read = candidate;
        if (read is not { } slider) return "点选后未读到地图缩放";
        Point? projected = null;
        if (target.Layer != null)
        {
            if (!ReadLayerControls(vision, frame, details: true).Underground)
                return "等待目标锚点的地下地图层级";
            projected = LocateHall(vision, frame, target, slider.Y, details: true)?
                .ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
            if (projected is not { } onLayer) return "点选后无法复核地下地图位置";
            var original = selectionMap.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
            if (original.DistanceTo(onLayer) > 80) return "点选后地下地图的位置变化超出复核范围";
            if (!HallLayerBadge(frame, onLayer)) return "点选后所显示的地图层级与目标不符";
        }
        if (projected == null && ReadMap(frame, slider.Y) is { } map && SeatMapDrag.ScaleMatches(map, slider.Y))
        {
            var iconPoint = SeatMapFeatures.ImagePoint(target.Marker, 256);
            if (partial && !SamePanelView(selectionMap, map, iconPoint))
                return "传送详情中的缩放或选中位置发生变化";
            projected = map.ToScreen(iconPoint);
        }
        if (projected is not { } marker) return "点选后无法复核地图位置";
        if (!SelectionRing(frame, marker, target.Type == "TeleportWaypoint"))
            return "目标点未检测到选中圆环";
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
            target.Area.Length > 0 && location.Contains(target.Area, StringComparison.Ordinal) ||
            target.Layer is { } layer && location.Contains(layer.Name, StringComparison.Ordinal) ? null : "未能核实传送点所属区域";
    }

    internal static bool SamePanelView(MapTransform before, MapTransform after, Point2f icon) =>
        Math.Abs(before.Scale / after.Scale - 1) < .008 &&
        before.ToScreen(icon).DistanceTo(after.ToScreen(icon)) <= 5;

    internal static bool SelectionRing(Mat frame, Point marker, bool soloWaypoint = false)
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
        return soloWaypoint && SeatVision.WaypointSelectionRing(frame, marker);
    }

    private async Task<(MapTransform, int)> RecoverRegionAsync(Action<string>? progress)
    {
        Diagnostic?.Invoke("map-region-pan");
        progress?.Invoke("未找到区域入口 · 从当前地图重新定位");
        int slider = await WaitForMapAsync(MapRenderBudget);
        var measured = await TryReadMapAsync(2, slider);
        if (measured == null && !ZoomReached(slider, 585))
        {
            slider = await SetZoomAsync(585);
            measured = await TryReadMapAsync(2, slider);
        }
        if (measured == null) throw new NavigationFailure("缺少区域入口且无法确认当前地图位置");
        return (measured.Value, slider);
    }

    // Windows OCR can emit one word per Chinese character. Only assemble
    // adjacent glyphs in a single menu cell, rejecting ambiguous duplicates.
    internal static Point? RegionText(IReadOnlyList<OcrWord> words, string country)
    {
        if (string.IsNullOrWhiteSpace(country)) return null;
        Point? match = null;
        foreach (var column in words.GroupBy(w => w.X < 1600))
        {
            var cells = column.OrderBy(w => w.X).ToArray();
            foreach (var first in cells)
            {
                if (first.Width < 1 || first.Height < 1) continue;
                int mid = first.Y + first.Height / 2;
                if (cells.Any(w => w.X < first.X && Math.Abs(w.Y + w.Height / 2 - mid) <= 8 &&
                    first.X - w.X - w.Width <= 16)) continue;
                int right = first.X;
                string text = "";
                foreach (var word in cells)
                {
                    if (word.X < first.X || Math.Abs(word.Y + word.Height / 2 - mid) > 8) continue;
                    if (word.X - right > 16 || word.X < right - 6) break;
                    text += word.Text.Replace(" ", "").Trim();
                    right = word.X + word.Width;
                }
                if (text != country) continue;
                if (match != null) return null;
                match = new Point((first.X + right) / 2, mid);
            }
        }
        return match;
    }

    private async Task<int?> SelectRegionAsync(string country, string name)
    {
        // The same anchor opens the region menu in the 1920x1080 layout.
        Diagnostic?.Invoke("map-region");
        // The caller has already verified a stable map. Require a fresh
        // unobstructed canvas here instead of waiting for three more samples.
        using (await ReadCanvasFrameAsync()) { }
        ct.ThrowIfCancellationRequested();
        game.Click(1840, 1018);
        var menu = new Rect(1280, 75, 620, 930);
        var watch = Stopwatch.StartNew();
        long nextRead = 400;
        Point? previous = null, previousMenu = null;
        while (watch.Elapsed < PanelBudget)
        {
            await Task.Delay(MapPoll(watch.Elapsed), ct);
            using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
            if (frame == null || vision.Slider(frame) == null ||
                vision.Find(frame, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: 0.78) is not { } close)
            {
                previousMenu = null;
                previous = null;
                continue;
            }
            var region = vision.Find(frame, Path.Combine("switch", name + ".png"), menu, green: true, minimum: 0.90)
                ?? vision.Find(frame, Path.Combine("switch", name + "b.png"), menu, green: true, minimum: 0.90);
            bool read = false;
            if (region == null && watch.ElapsedMilliseconds >= nextRead)
            {
                read = true;
                nextRead = watch.ElapsedMilliseconds + 240;
                region = RegionText(game.ReadText(frame, menu), country);
                // The full list sometimes segments the first label into
                // radicals. Re-read the cell alone, never click a fixed point.
                if (region == null && name == "mengde")
                    region = RegionText(game.ReadText(frame, new Rect(1310, 96, 285, 91)), country);
            }
            if (region is { } select && previous is { } prior && prior.DistanceTo(select) <= 4)
            {
                ct.ThrowIfCancellationRequested();
                game.Click(select.X, select.Y);
                _switches++;
                return await WaitForMapAsync(MapRenderBudget);
            }
            if (region != null) previousMenu = null;
            else if (read)
            {
                // Only leave a positively identified, stationary region list.
                // An animating/obstructed panel is not proof of a missing entry.
                var known = vision.Find(frame, "switch/xumi.png", menu, green: true, minimum: 0.90)
                    ?? vision.Find(frame, "switch/liyue.png", menu, green: true, minimum: 0.90);
                if (known is { } here && previousMenu is { } last && last.DistanceTo(here) <= 4 &&
                    watch.ElapsedMilliseconds >= 850 && PanelClose(frame) != null)
                {
                    await CloseSidePanelAsync(close);
                    return null;
                }
                previousMenu = known;
            }
            if (read || region != null) previous = region;
        }
        throw new NavigationFailure("未能确认大地图区域菜单或目标入口");
    }

    private async Task<MapTransform?> ApproachAsync(SeatMapDrag drag, SeatTeleportPoint point, int slider,
        Action<string>? progress, MapTransform? initial)
    {
        var target = point.Marker;
        for (int attempt = 0; attempt <= 12; attempt++)
        {
            // Only a measured transform can leave this method as a click candidate.
            var map = attempt == 0 && initial != null ? initial :
                await TryReadMapAsync(drag.Next(target, slider) is null ? 3 : 1, slider, point);
            var matched = map is { } fit && drag.Observe(fit, slider, target);
            Shots?.Map(drag.Center, slider, matched);
            if (!matched && map is { } unexpected && drag.BlindSteps > 0)
            {
                // The observed centre can be beyond the intended target after a long drag.
                // Stabilize and remeasure before trusting it or sending another gesture.
                await Task.Delay(160, ct);
                if (await TryReadMapAsync(1, slider, point) is { } confirmed &&
                    drag.ConfirmReacquisition(unexpected, confirmed, slider))
                {
                    map = confirmed;
                    matched = true;
                    progress?.Invoke("按实测地图中心修正拖动偏差");
                }
            }
            // A single missing measurement after a zoom or pan must not turn
            // a visible map into a full-length blind gesture.
            if (!matched && map == null && drag.Next(target, slider) != null)
            {
                using var check = await ReadCanvasFrameAsync(slider);
                using var patch = MapStability.Snapshot(check);
                if (!MapStability.IsBlackTerrain(patch))
                {
                    map = ReadMap(check, slider, point) ?? await TryReadMapAsync(1, slider, point);
                    matched = map is { } retry && drag.Observe(retry, slider, target);
                }
            }
            bool centerTarget = point.Layer != null;
            if (matched && map is { } measured &&
                (slider > 545 ? FitsAfterZoom(measured, target, slider) : CanSelect(measured, target, slider)) &&
                (!centerTarget || WithinLayerFocus(measured.ToScreen(SeatMapFeatures.ImagePoint(target, 256)))))
                return measured;
            if (drag.Next(target, slider, matched, centerTarget) is not { } move)
            {
                if (matched) return null;
                progress?.Invoke("目标区特征不足 · 尝试其他缩放");
                return null;
            }
            if (attempt == 12 || drag.BlindSteps >= 8)
                throw new TimeoutException("大地图拖动超出定位上限。");
            using var canvas = await ReadCanvasFrameAsync(slider);
            if (!matched)
            {
                using var area = MapStability.Snapshot(canvas);
                if (map != null || !MapStability.IsBlackTerrain(area)) throw drag.Lost();
                if (drag.LimitBlind(move, target, slider) is not { } limited)
                {
                    if (slider > 545) return null;
                    throw drag.Lost();
                }
                move = limited;
            }
            move = drag.Gesture(move.X, move.Y, slider);
            // Keep both ends clear of the floor selector and the offscreen player button.
            // A missed gesture must not replay the same edge-to-edge sweep.
            var start = vision.InteriorPan(canvas, ref move, drag.RetryGesture);
            if (start == null)
            {
                move = (move.X * 3 / 4, move.Y * 3 / 4);
                start = vision.PanStart(canvas, move.X, move.Y, drag.RetryGesture);
            }
            if (start == null) throw new NavigationFailure("未找到避开图标的地图拖动位置");
            if (double.Hypot(move.X, move.Y) <= SeatMapDrag.Lead) return null;
            ++_pans;
            Diagnostic?.Invoke("map-pan");
            Shots?.Pan(start.Value, move.X, move.Y, drag.RetryGesture);
            var gesture = drag.RetryGesture ? "地图未移动，换起点重拖" : matched ? "实测拖动" : "推算拖动";
            progress?.Invoke($"{gesture} · 滑块 {slider} · 位移 ({move.X},{move.Y}) · 第 {_pans} 拖 · 已缩放 {_zooms} 次");
            using var terrain = MapStability.Snapshot(canvas);
            await DragAsync(start.Value.X, start.Value.Y, move.X, move.Y, drag.RetryGesture);
            var expected = drag.Expected(move.X, move.Y, slider);
            drag.Advance(expected.X, expected.Y, slider);
            // A black area may have no distinguishable terrain. The prediction can
            // advance another drag there, but still needs a real map fix to select.
            var responseWindow = !matched && MapStability.IsBlackTerrain(terrain)
                ? TimeSpan.FromMilliseconds(700) : InputResponseWindow;
            await WaitForMapAsync(MapRenderBudget, slider, beforePan: terrain, responseWindow: responseWindow);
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
            using var frame = await ReadCanvasFrameAsync();
            var slider = CanvasSlider(frame)!.Value;
            if (ZoomReached(slider.Y, y)) return slider.Y;
            ++_zooms;
            Diagnostic?.Invoke("map-zoom");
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
            int actual = await WaitForMapAsync(MapRenderBudget, beforeZoom: slider.Y,
                responseWindow: InputResponseWindow);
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
        bool brisk = !retry && !zoom;
        await Task.Delay(retry ? 90 : zoom ? 24 : brisk ? 20 : 55, ct);
        game.MouseDown("left");
        try
        {
            await Task.Delay(retry ? 120 : zoom ? 32 : brisk ? 30 : 40, ct);
            double length = double.Hypot(dx, dy);
            double lead = zoom ? 0 : SeatMapDrag.Lead / Math.Max(length, SeatMapDrag.Lead);
            if (!zoom)
            {
                Move(x + (int)Math.Round(dx * lead), y + (int)Math.Round(dy * lead));
                await Task.Delay(brisk ? 36 : 80, ct);
            }
            int steps = retry ? Math.Clamp((int)Math.Ceiling(double.Hypot(dx, dy) / 42), 6, 30)
                : zoom ? ZoomSteps(dy) : PanSteps(dx, dy);
            for (int step = 1; step <= steps; step++)
            {
                ct.ThrowIfCancellationRequested();
                var t = step / (double)steps;
                var eased = lead + (1 - lead) * t * t * (3 - 2 * t);
                Move(x + (int)Math.Round(dx * eased), y + (int)Math.Round(dy * eased));
                if (brisk)
                    await Task.Delay(16, ct);
                else
                    await Task.Delay(retry ? 22 : zoom ? 12 : 1, ct);
            }
            // Hold the endpoint to let map velocity settle before releasing.
            await Task.Delay(zoom ? (retry ? 65 : 40) : brisk ? 65 : length > 750 ? 145 : 100, ct);
        }
        finally
        {
            game.MouseUp("left");
        }
    }

    internal static bool MapInputSettled(TimeSpan elapsed, TimeSpan responseWindow, int slider,
        int? beforeZoom, bool beforePan, bool terrainChanged) =>
        elapsed >= responseWindow ||
        (beforeZoom is not { } initial || Math.Abs(slider - initial) > 1) && (!beforePan || terrainChanged);

    private async Task<int> WaitForMapAsync(TimeSpan timeout, int? expected = null, int? beforeZoom = null,
        Mat? beforePan = null, TimeSpan responseWindow = default)
    {
        using var stable = new MapStability();
        var watch = Stopwatch.StartNew();
        bool seen = false;
        MapTransform? previous = null;
        long checkAt = expected == null && beforeZoom == null && beforePan == null ? 320 : 550;
        int previousSlider = 0;
        while (watch.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
            long sampleAt = watch.ElapsedMilliseconds;
            if (frame != null && CanvasSlider(frame) is { } slider &&
                (expected == null || Math.Abs(slider.Y - expected.Value) <= 2))
            {
                seen = true;
                bool settled = stable.Observe(frame, slider.Y);
                // Snow can animate more than 1% of a still map indefinitely. Confirm
                // the same real terrain at two scales/centres before accepting it.
                if (!settled && watch.ElapsedMilliseconds >= checkAt)
                {
                    var current = ReadMap(frame, slider.Y);
                    settled = slider.Y == previousSlider && previous is { } a && current is { } b &&
                        SeatMapDrag.ScaleMatches(b, slider.Y) && Math.Abs(a.Scale / b.Scale - 1) < 0.008 &&
                        SeatMapDrag.Position(a).DistanceTo(SeatMapDrag.Position(b)) * 0.25 / b.Scale < 1.5;
                    previous = current;
                    previousSlider = slider.Y;
                    checkAt = watch.ElapsedMilliseconds + (current == null ? 1100 : 160);
                }
                if (settled && MapInputSettled(watch.Elapsed, responseWindow, slider.Y,
                        beforeZoom, beforePan != null, beforePan != null && stable.TerrainChangedSince(beforePan)))
                    return slider.Y;
            }
            else { stable.Reset(); previous = null; }
            int wait = Math.Max(12, MapPoll(watch.Elapsed) - (int)(watch.ElapsedMilliseconds - sampleAt));
            await Task.Delay(wait, ct);
        }
        ct.ThrowIfCancellationRequested();
        throw new NavigationFailure(seen ? "地图缩放或地形持续变化，未能确认稳定画面" :
            "未识别到无遮挡且缩放正确的大地图");
    }

    private async Task<MapTransform?> TryReadMapAsync(int attempts, int slider, SeatTeleportPoint? point = null)
    {
        for (int retry = 0; retry < attempts; retry++)
        {
            if (retry > 0) await Task.Delay(145, ct);
            using var frame = await ReadCanvasFrameAsync(slider);
            if (ReadMap(frame, slider, point) is { } transform && SeatMapDrag.ScaleMatches(transform, slider))
                return transform;
        }
        return null;
    }

    private async Task<Mat> ReadCanvasFrameAsync(int? expected = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < MapRenderBudget)
        {
            ct.ThrowIfCancellationRequested();
            var frame = GameVision.CaptureIfAvailable(game);
            if (frame != null)
            {
                bool usable = false;
                try
                {
                    usable = CanvasSlider(frame) is { } slider &&
                        (expected == null || Math.Abs(slider.Y - expected.Value) <= 2);
                    if (usable) return frame;
                }
                finally
                {
                    if (!usable) frame.Dispose();
                }
            }
            await Task.Delay(PollInterval(watch.Elapsed), ct);
        }
        throw new NavigationFailure("大地图被遮挡，或无法确认当前缩放");
    }

    private MapTransform? ReadMap(Mat frame, int slider, SeatTeleportPoint? point = null)
    {
        if (point?.Layer != null && ReadLayerControls(vision, frame).Underground)
        {
            if (LocateHall(vision, frame, point, slider) is { } hall &&
                HallLayerBadge(frame, hall.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256)))) return hall;
            return null;
        }
        return MapLandmarks.Locate(frame, slider) ?? LocateMap(MapIndex.GetAwaiter().GetResult(), frame);
    }

    internal static MapTransform? LocateMap(IMapFeatures features, Mat frame)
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
        var index = _features;
        _features = null;
        if (index != null) index.GetAwaiter().GetResult().Dispose();
    }
}
