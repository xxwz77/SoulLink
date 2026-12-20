using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed record SeatTeleportPoint(string Type, string Country, WorldPoint Marker, WorldPoint Arrival,
    string Area = "", SeatMapLayer? Layer = null, string SubArea = "");

internal sealed class SeatTeleportCatalog
{
    // The guest JS explicitly tests distance to this Sumeru arrival after pathing.
    internal static readonly WorldPoint Statue = new(2297.3, -823.8);
    private readonly SeatTeleportPoint[] _points;
    internal IReadOnlyList<SeatTeleportPoint> Points => _points;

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
                        ? SeatMapLayer.ScepterHall : null, areas.ElementAtOrDefault(1) ?? "");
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

    // Query the entire scene, including other floors, domains, statues and
    // border regions. A missing or duplicated catalog entry is not isolation.
    internal bool Isolated(SeatTeleportPoint target, MapTransform map, SeatTeleport.Marker hit)
    {
        if (hit.Locked || hit.Inferred || !double.IsFinite(map.Scale) || map.Scale <= 0) return false;
        var projected = map.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
        if (hit.Center.DistanceTo(projected) > 9) return false;
        bool identified = false;
        foreach (var other in _points)
        {
            if (!identified && other == target) { identified = true; continue; }
            // 38 px chooser separation plus 10 px for registration and rounding.
            if (other.Marker.DistanceTo(target.Marker) * .25 / map.Scale > 60) continue;
            var pin = map.ToScreen(SeatMapFeatures.ImagePoint(other.Marker, 256));
            if (pin.DistanceTo(hit.Center) <= 48 || pin.DistanceTo(projected) <= 48) return false;
        }
        return identified;
    }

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

internal sealed partial class SeatTeleport(string bgiRoot, IGameWindow game, SeatVision vision,
    CancellationToken lifetime, Func<SeatTeleportCatalog>? catalog = null) : IDisposable
{
    private static readonly TimeSpan SelectionBudget = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan MapOpenBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MapRenderBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PanelBudget = TimeSpan.FromSeconds(4);
    private TeleportSettings? _settings;
    private Task<IMapFeatures>? _features;
    private Task<IMapFeatures> MapIndex => _features ??= Task.Run(() =>
        ExecutionData.SharedMap(256) ?? new SeatMapFeatures(bgiRoot, 256));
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
        using var timing = TeleportTiming.Enter(_settings ??= TeleportSettings.Load(bgiRoot));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var selectionWatch = Stopwatch.StartNew();
        limit.CancelAfter(SelectionBudget);
        _selectionLimit = limit;
        _pans = _zooms = _switches = 0;
        _regionClickTick = 0;
        _confirmationStarted = false;
        TransitionObserved = false;

        BeginLocate(player, point);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await SelectCoreAsync(point, progress, player, attempt - 1);
                    break;
                }
                catch (NavigationFailure error) when (CanRetrySelection(error, attempt, _confirmationStarted))
                {
                    ct.ThrowIfCancellationRequested();
                    var remaining = SelectionBudget - selectionWatch.Elapsed;
                    if (remaining <= TimeSpan.Zero) throw;
                    limit.CancelAfter(remaining);
                    Diagnostic?.Invoke($"map-recover-{attempt + 1}");
                    progress?.Invoke($"地图定位未完成，重新识别 · 第 {attempt + 1} 次");
                    await FinishMiniLocateAsync();
                    ct.ThrowIfCancellationRequested();
                    // Only toggle a confirmed canvas. PrepareMapAsync handles the HUD, side
                    // panels and transient overlays on fresh frames, including swallowed M.
                    using (var frame = CaptureMapFrame())
                    {
                        if (frame != null && CanvasSlider(frame) != null && !HasTeleportPanel(frame))
                        {
                            game.Press("M");
                            await TeleportTiming.Delay(TeleportTiming.FadeFirstDelayMs, ct);
                        }
                    }
                    BeginLocate(player, point);
                    _regionClickTick = 0;
                }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw new NavigationFailure(_confirmationStarted
                ? "已提交传送，等待画面切换超时，停止重复输入"
                : "大地图定位超时，未能确认目标锚点并传送");
        }
        finally
        {
            try { await FinishMiniLocateAsync(); }
            finally { _selectionLimit = null; }
            Diagnostic?.Invoke($"map-total-pan-{_pans}-zoom-{_zooms}-region-{_switches}");
        }
    }

    private static bool CanRetrySelection(NavigationFailure error, int attempt, bool submitted) =>
        !submitted && attempt is 1 or 2 && error.ReasonCode is
            "zoom-missed" or "zoom-unseen" or "map-unseen" or "map-unstable" or "map-reacquire" or "map-exited";

    internal readonly record struct Marker(Point Center, bool Locked, bool Inferred = false);

    internal static Point? FindMarker(GameTemplates templates, Mat frame, Point projected, string type) =>
        ProbeMarker(templates, frame, projected, type) is { Locked: false } hit ? hit.Center : null;

    internal static Marker? ProbeMarker(GameTemplates templates, Mat frame, Point projected, string type, bool allowPartial = false)
    {
        if (projected.X < 40 || projected.Y < 62 || projected.X > frame.Width - 40 ||
            projected.Y > frame.Height - 42) return null;
        var area = new Rect(projected.X - 40, projected.Y - 62, 80, 104);
        bool Near(Point p) => Math.Abs(p.X - projected.X) <= 16 && Math.Abs(p.Y - projected.Y) <= 23;
        bool statue = type == "Goddess";
        if (templates.MapMarker(frame, area, statue, false) is { } hit && Near(hit))
        {
            if (BlueCore(frame, hit)) return new Marker(hit, false);
        }
        if (allowPartial && type == "TeleportWaypoint" && templates is SeatVision seatVision &&
            seatVision.WaypointBesidePlayer(frame, projected) is { } besidePlayer)
            return new Marker(besidePlayer, false, Inferred: true);
        return templates.MapMarker(frame, area, statue, true) is { } gray && Near(gray) ? new Marker(gray, true) : null;
    }

    private async Task<Marker?> MarkerReadyAsync(SeatTeleportPoint target, Point projected, int slider, MapTransform? measured = null, bool wide = false)
    {
        Marker? previous = null;
        var watch = Stopwatch.StartNew();
        bool moved = false;
        int missing = 0;
        long? missingSince = null;
        while (watch.ElapsedMilliseconds < TeleportTiming.ExtendedPopupTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = CaptureMapFrame();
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
                    marker = new Marker(projected, false, Inferred: true);
            }
            if (marker is { } visible && !SafeClick(frame!, visible.Center, target.Country, wide)) return null;
            if (marker is { Locked: false, Inferred: false } clear && measured is { } seen &&
                target.Layer == null && Destinations.Isolated(target, seen, clear)) return clear;
            if (marker is { } now && previous is { } before &&
                now.Locked == before.Locked && now.Center.DistanceTo(before.Center) <= 2)
                return now with { Inferred = now.Inferred || before.Inferred };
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
            if (moved && watch.ElapsedMilliseconds - missingSince >= TeleportTiming.NonTpDetectDelayMs) break;
            previous = marker;
            await TeleportTiming.Delay(TeleportTiming.OperationStepDelayMs, ct);
        }
        return null;
    }

    private static bool ZoomReached(int actual, int target) => MapZoom.Reached(actual, target);

    private Point? PanelClose(Mat frame) =>
        vision.Find(frame, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: 0.85);

    private Point? CanvasSlider(Mat frame) =>
        PanelClose(frame) == null ? vision.Slider(frame, canvasOnly: true) : null;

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
        if (projected == null && !partial && ReadLayerControls(vision, frame, details: true).Underground)
            projected = RegisterPanel(frame, target, selectionMap, slider.Y);
        if (projected == null && ReadMap(frame, slider.Y, details: true) is { } map && SeatMapDrag.ScaleMatches(map, slider.Y))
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
            if (SeatVision.ChoiceName(title, target.Type) == null) return "未能核实传送点类型";
        }
        var location = Read(new(1445, 86, 420, 65));
        return location.Contains(target.Country, StringComparison.Ordinal) ||
            target.Area.Length > 0 && location.Contains(target.Area, StringComparison.Ordinal) ||
            target.SubArea.Length > 0 && location.Contains(target.SubArea, StringComparison.Ordinal) ||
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

    internal static bool MapInputSettled(TimeSpan elapsed, TimeSpan responseWindow, int slider,
        int? beforeZoom, bool beforePan, bool terrainChanged) =>
        elapsed >= responseWindow ||
        (beforeZoom is not { } initial || Math.Abs(slider - initial) > 1) && (!beforePan || terrainChanged);

    private async Task<int> WaitForMapAsync(TimeSpan timeout, int? expected = null, int? beforeZoom = null,
        Mat? beforePan = null, TimeSpan responseWindow = default, SurfaceTransition? surface = null)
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
            using var frame = CaptureMapFrame();
            long sampleAt = watch.ElapsedMilliseconds;
            var handle = frame == null ? null : CanvasSlider(frame);
            // An animated underground floor may never match the surface index.
            // Only the fixed layer control can be used before the terrain settles.
            if (surface != null && !await CheckSurfaceAsync(surface, frame, handle)) handle = null;
            if (frame != null && handle is { } slider &&
                (expected == null || Math.Abs(slider.Y - expected.Value) <= 2))
            {
                seen = true;
                bool settled = stable.Observe(frame, slider.Y);
                // Snow can animate more than 1% of a still map indefinitely. Confirm
                // the same real terrain at two scales/centres before accepting it.
                if (!settled && watch.ElapsedMilliseconds >= checkAt)
                {
                    var current = ReadMap(frame, slider.Y, allowGlobal: false);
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
        if (surface is { Pending: true }) throw new NavigationFailure("未能确认已返回地表地图") { ReasonCode = "map-surface" };
        throw new NavigationFailure(seen ? "地图缩放或地形持续变化，未能确认稳定画面" :
            "未识别到无遮挡且缩放正确的大地图") { ReasonCode = seen ? "map-unstable" : "map-unseen" };
    }

    private async Task<Mat> ReadCanvasFrameAsync(int? expected = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < MapRenderBudget)
        {
            ct.ThrowIfCancellationRequested();
            var frame = CaptureMapFrame();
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
            await TeleportTiming.Delay(TeleportTiming.OperationStepDelayMs, ct);
        }
        throw new NavigationFailure("大地图被遮挡，或无法确认当前缩放") { ReasonCode = "map-unseen" };
    }

    public void Dispose() => ReleaseMap();

    internal void ReleaseMap()
    {
        var index = _features;
        _features = null;
        if (index != null) index.GetAwaiter().GetResult().Dispose();
    }
}
