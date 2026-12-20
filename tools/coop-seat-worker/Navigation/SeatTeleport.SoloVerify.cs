using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    // Reuse the two-frame marker check with a window that never submits
    // input to the game. Capture paths are supplied only by the local auditor.
    internal static async Task VerifyOverlapsAsync(string folder)
    {
        var root = AppContext.BaseDirectory;
        using var vision = new SeatVision(root);
        var catalog = new SeatTeleportCatalog(root);
        var originals = new GuestScriptAssets(root);
        var frames = Directory.EnumerateFiles(folder, "*map-*.jpg", SearchOption.AllDirectories);
        foreach (var path in frames.Where(p => Path.GetFileName(p).Contains("guest-route-3P_node-1_map-")).Order())
        {
            string name = Path.GetFileName(path);
            bool details = name.Contains("map-detail");
            if (!details && !name.Contains("map-target")) continue;
            using var canvas = Cv2.ImRead(path);
            var spec = SeatRoute.Read(originals.TestRoutes(3)[^1].Path, "")[0];
            var target = catalog.Resolve(spec.Point, false);
            var slider = vision.Slider(canvas);
            var layer = ReadLayerControls(vision, canvas, details).Underground;
            var mark = slider != null ? LocateHall(vision, canvas, target, slider.Value.Y, details)?
                .ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256)) : null;
            if (mark is not { } pin || slider is not { } scale) continue;
            bool allowed = WithinLayerFocus(pin) && SelectionZooms(scale.Y, true)[0] == scale.Y;
            Console.WriteLine($"{name[..10]} details={details} zoom={scale.Y} layer={layer} marker={pin} badge={HallLayerBadge(canvas,pin)} ring={SelectionRing(canvas,pin,true)} focus={allowed}");
        }
        foreach (var group in frames.GroupBy(p => Path.GetFileNameWithoutExtension(p).Split('_')[3]))
        {
            int tested = 0;
            var rows = new List<Point>();
            foreach (var path in group)
            {
                using var canvas = Cv2.ImRead(path);
                tested++;
                if (vision.TeleportChoice(canvas, "TeleportWaypoint") is not { } row) continue;
                if (vision.Find(canvas, "MapCloseButtonWhite.png", SeatVision.MapClose, minimum: .85) != null ||
                    vision.TeleportChoice(canvas, "Goddess") != null)
                    throw new InvalidDataException("传送候选与详情或神像混淆。");
                rows.Add(row);
            }
            Console.WriteLine($"{group.Key}: {rows.Count}/{tested} chooser hits {string.Join(",", rows.Distinct())}");
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*map-target_failed.png", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            int seat = Enumerable.Range(2,3).FirstOrDefault(n => name.Contains($"guest-route-{n}P_"));
            if (seat == 0) continue;
            var spec = SeatRoute.Read(originals.TestRoutes(seat)[^1].Path, "")[0];
            var target = catalog.Resolve(spec.Point,false);
            using var frame = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Color);
            var replay = new SoloMapReplay(frame,frame,frame,frame);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var worker = new SeatTeleport(root,replay,vision,timeout.Token);
            int slider = vision.Slider(frame)?.Y ?? throw new InvalidDataException("无缩放标记");
            if (worker.ReadMap(frame,slider,target) is not { } map)
            {
                Console.WriteLine($"{seat}P {name[..10]} missing projection: no input");
                continue;
            }
            var at = map.ToScreen(SeatMapFeatures.ImagePoint(target.Marker,256));
            var player = ReadPlayerMapFix(frame,map,slider,target.Marker,20);
            var found = await worker.MarkerReadyAsync(target,at,slider,map);
            Console.WriteLine($"{seat}P slider={slider} at={at} occluded={PlayerOccludesPin(frame,at)} crowded={worker.Crowded(target,map,at)} player={player?.Point} detected={found} frames={replay.CanvasFrames}");
            if (replay.Clicks != 0 || found is not { Locked:false } hit || hit.Center.DistanceTo(at) > 9)
                throw new InvalidDataException("遮挡锚点未被可靠识别");
        }
        foreach (var group in Directory.EnumerateFiles(folder,"*_x*.jpg",SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p).Contains("guest-route-2P_"))
            .GroupBy(p => Path.GetFileName(p).Split('_')[2]))
        {
            var modes = group.Select(p =>
            {
                using var image = Cv2.ImDecode(File.ReadAllBytes(p), ImreadModes.Color);
                var mode = vision.Motion(image);
                if (mode != SeatMotion.Normal && group.Key is "node-6" or "node-8") Console.WriteLine(Path.GetFileName(p));
                return mode;
            }).ToArray();
            Console.WriteLine($"{group.Key}: {string.Join(", ", modes.GroupBy(m => m).Select(g => $"{g.Key}={g.Count()}"))}");
        }
    }

    // Replays the recorded Route 07 and 09 captures with a fake game window.
    internal static async Task VerifySoloWaypointAsync(string route07, string route09)
    {
        string root = AppContext.BaseDirectory;
        var target = new SeatTeleportCatalog(root).Resolve(new(2763.7588, 9453.8516), force: true);
        var mapPoint = SeatMapFeatures.ImagePoint(target.Marker, 256);
        using var vision = new SeatVision(root);
        using var features = new SeatMapFeatures(root, 256);
        using var obscured = Read(route07, 7, "213425-386");
        using var nextObscured = Read(route07, 7, "213426-123");
        using var canvas = Read(route07, 7, "213439-892");
        using var panel = Read(route07, 7, "213440-587");
        using var nextPanel = Read(route07, 7, "213441-346");
        using var furtherZoomPanel = Read(route07, 7, "213502-017");

        var obscuredView = Measure(obscured, out int obscuredSlider);
        var obscuredMarker = obscuredView.ToScreen(mapPoint);
        if (ProbeMarker(vision, obscured, obscuredMarker, target.Type) is not { Locked: true } ||
            vision.WaypointBesidePlayer(obscured, obscuredMarker + new Point(22, 0)) != null)
            throw new InvalidDataException("07 线回放未重现被角色箭头覆盖并误判为灰色的锚点。");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var markerReplay = new SoloMapReplay(obscured, nextObscured, panel, nextPanel);
        using var markerWorker = new SeatTeleport(root, markerReplay, vision, limit.Token);
        var markerWatch = Stopwatch.StartNew();
        var detected = await markerWorker.MarkerReadyAsync(target, obscuredMarker, obscuredSlider, obscuredView);
        if (detected is not { Locked: false } unlocked || unlocked.Center.DistanceTo(obscuredMarker) > 3 ||
            markerReplay.CanvasFrames != 2 || markerReplay.Clicks != 0)
            throw new InvalidDataException("07 线未能连续两帧识别与角色箭头重叠的解锁锚点。");
        Console.WriteLine($"07 地图缩放 {obscuredSlider} · 识别 {unlocked.Center} · {markerReplay.CanvasFrames} 帧 · {markerWatch.ElapsedMilliseconds} 毫秒");

        var view = Measure(canvas, out int slider);
        var marker = view.ToScreen(mapPoint);
        if (SelectionRing(panel, marker) || !SelectionRing(panel, marker, soloWaypoint: true) ||
            SelectionRing(canvas, marker, soloWaypoint: true) ||
            SelectionRing(panel, marker + new Point(22, 0), soloWaypoint: true) ||
            !SelectionRing(furtherZoomPanel, Measure(furtherZoomPanel, out _).ToScreen(mapPoint), soloWaypoint: true))
            throw new InvalidDataException("07 线未能区分浅色地图上的目标圆环、未选中的锚点及相邻位置。");

        await VerifySelectionAsync(7, target, canvas, panel, nextPanel, view, slider);

        var other = new SeatTeleportCatalog(root).Resolve(new(2593.1621, 9385.2441), force: true);
        var otherMapPoint = SeatMapFeatures.ImagePoint(other.Marker, 256);
        using var otherCanvas = Read(route09, 9, "214154-387");
        using var otherPanel = Read(route09, 9, "214155-885");
        using var nextOtherPanel = Read(route09, 9, "214157-536");
        var otherView = Measure(otherCanvas, out int otherSlider);
        if (SelectionRing(otherPanel, otherView.ToScreen(otherMapPoint)))
            throw new InvalidDataException("09 线回放未重现浅色地图上选中圆环的漏检。");
        await VerifySelectionAsync(9, other, otherCanvas, otherPanel, nextOtherPanel, otherView, otherSlider);

        using var wideCanvas = Read(route09, 9, "214210-544");
        using var neighborPanel = Read(route09, 9, "214211-211");
        using var nextNeighborPanel = Read(route09, 9, "214212-864");
        var wideView = Measure(wideCanvas, out _);
        var at = wideView.ToScreen(otherMapPoint);
        var inferred = markerWorker.FromNeighbors(wideCanvas, other, wideView, at);
        if (inferred == null || inferred.Value.DistanceTo(at) > 6 || !markerWorker.Crowded(other, wideView, at) ||
            markerWorker.Crowded(other, otherView, otherView.ToScreen(otherMapPoint)))
            throw new InvalidDataException($"邻点定位异常 {inferred} / {at}");
        Console.WriteLine($"09 通过附近锚点复核 {inferred}，近邻密集缩放已拦截。");
        using var covered = wideCanvas.Clone();
        Cv2.Rectangle(covered, new Rect(at.X - 17, at.Y - 22, 34, 45), new Scalar(245, 222, 5), -1);
        if (markerWorker.RefineMarker(covered, other, wideView, at, null) is not { } inferredHit ||
            inferredHit.Center.DistanceTo(at) > 6)
            throw new InvalidDataException("角色覆盖完整锚点时未定位到邻点推算的目标。");
        using var empty = new Mat(covered.Size(), covered.Type(), new Scalar(245, 222, 5));
        if (markerWorker.RefineMarker(empty, other, wideView, at, null) != null)
            throw new InvalidDataException("不能只凭角色颜色点选。");
        var wrong = new SoloMapReplay(wideCanvas, wideCanvas, neighborPanel, nextNeighborPanel);
        using var wrongWorker = new SeatTeleport(root, wrong, vision, limit.Token);
        var wanted = wideView.ToScreen(otherMapPoint);
        wrong.Click(wanted.X, wanted.Y);
        var rejection = Stopwatch.StartNew();
        var issue = await wrongWorker.TryConfirmAsync(other, wideView);
        if (issue != "目标点未检测到选中圆环" || wrong.Confirmations != 0 || !wrong.Closed ||
            rejection.Elapsed >= TimeSpan.FromSeconds(5))
            throw new InvalidDataException("09 线未能及时拒绝邻近锚点的传送选项。");
        Console.WriteLine($"09 邻近锚点已拒绝 · 确认 {wrong.Confirmations} 次 · {rejection.ElapsedMilliseconds} 毫秒");

        using var obscuredCanvas = otherCanvas.Clone();
        var hidden = otherView.ToScreen(otherMapPoint);
        Cv2.Rectangle(obscuredCanvas, new Rect(hidden.X - 64, hidden.Y - 64, 128, 128),
            new Scalar(137, 116, 88), -1);
        var unavailable = new SoloMapReplay(obscuredCanvas, obscuredCanvas, otherPanel, nextOtherPanel);
        using var unavailableWorker = new SeatTeleport(root, unavailable, vision, limit.Token);
        var absence = Stopwatch.StartNew();
        if (await unavailableWorker.MarkerReadyAsync(other, hidden, otherSlider, otherView) != null ||
            unavailable.Clicks != 0 || unavailable.PointerMoves != 1 || absence.Elapsed >= TimeSpan.FromSeconds(5))
            throw new InvalidDataException("09 线未能及时跳过没有可点选锚点的地图。");
        Console.WriteLine($"09 未显示锚点已拒绝 · 点选 {unavailable.Clicks} 次 · {absence.ElapsedMilliseconds} 毫秒");

        async Task VerifySelectionAsync(int route, SeatTeleportPoint point, Mat mapCanvas, Mat details,
            Mat nextDetails, MapTransform measured, int measuredSlider)
        {
            var replay = new SoloMapReplay(mapCanvas, mapCanvas, details, nextDetails);
            using var worker = new SeatTeleport(root, replay, vision, limit.Token);
            bool direct = false;
            worker.Diagnostic = stage => direct |= stage == "map-confirm-isolated";
            var watch = Stopwatch.StartNew();
            await worker.SelectFromMapAsync(point, null, new(SeatMapDrag.Position(measured)), measuredSlider, measured);
            var expected = measured.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256));
            if (replay.Clicks != 1 || replay.Confirmations != 1 || replay.PanelFrames > 4 ||
                replay.PanelFrames < (direct ? 1 : 2) ||
                direct && !worker.Destinations.Isolated(point, measured, new Marker(replay.Clicked, false)) ||
                replay.Clicked.DistanceTo(expected) > 3)
                throw new InvalidDataException($"{route:00} 线 {replay.Clicks}/{replay.Confirmations}/{replay.PanelFrames} {replay.Clicked} 对 {expected} 未能在同一缩放确认传送。");
            Console.WriteLine($"{route:00} 地图缩放 {measuredSlider} · 详情通过 {replay.PanelFrames} 帧 · 点选 {replay.Clicks} 次 · 点击传送 {replay.Confirmations} 次 · {watch.ElapsedMilliseconds} 毫秒");
        }

        static Mat Read(string directory, int route, string time) => Cv2.ImDecode(
            File.ReadAllBytes(Path.Combine(directory, $"{time}_route-{route:00}_node-1_map-target.jpg")), ImreadModes.Color);

        MapTransform Measure(Mat frame, out int slider)
        {
            if (frame.Size() != new Size(1920, 1080) || vision.Slider(frame) is not { } actual ||
                (MapLandmarks.Locate(frame, actual.Y) ?? LocateMap(features, frame)) is not { } map ||
                !SeatMapDrag.ScaleMatches(map, actual.Y))
                throw new InvalidDataException("07 线回放缺少可复核的地图。");
            slider = actual.Y;
            return map;
        }
    }

    private sealed class SoloMapReplay(Mat canvas, Mat nextCanvas, Mat panel, Mat nextPanel) : IGameWindow
    {
        public int CanvasFrames { get; private set; }
        public int PanelFrames { get; private set; }
        public int Clicks { get; private set; }
        public int Confirmations { get; private set; }
        public int PointerMoves { get; private set; }
        public Point Clicked { get; private set; }
        public bool Closed { get; private set; }

        public Mat Capture() => Confirmations > 0 ? new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(33)) :
            Clicks == 0 || Closed
            ? (++CanvasFrames == 1 ? canvas : nextCanvas).Clone()
            : (++PanelFrames == 1 ? panel : nextPanel).Clone();

        public IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area) => area switch
        {
            { X: 1480, Y: 0, Width: 355, Height: 78 } => [new("传送锚点", 1491, 22, 116, 27)],
            { X: 1445, Y: 86, Width: 420, Height: 65 } => [new("至冬 旧基捷城", 1491, 109, 132, 20)],
            _ => []
        };

        public void Click(int x, int y)
        {
            if (Clicks != 0 && x > 1840 && y < 75)
            {
                Closed = true;
                return;
            }
            if (Clicks != 0)
            {
                if (Closed || Confirmations != 0 || PanelFrames < 1 || x is < 1650 or > 1720 || y is < 988 or > 1024)
                    throw UnexpectedInput();
                Confirmations++;
                return;
            }
            Clicks++;
            Clicked = new(x, y);
        }

        public void Press(string key)
        {
            if (key != "F" || Closed || Confirmations != 0 || PanelFrames < 1 || Clicks != 1) throw UnexpectedInput();
            Confirmations++;
        }

        public void KeyDown(string key) => throw UnexpectedInput();
        public void KeyUp(string key) => throw UnexpectedInput();
        public void Move(int dx, int dy) => throw UnexpectedInput();
        public void MoveTo(int x, int y)
        {
            if (Clicks != 0 || x != 1510 || y != 720) throw UnexpectedInput();
            PointerMoves++;
        }
        public void MouseDown(string button) => throw UnexpectedInput();
        public void MouseUp(string button) => throw UnexpectedInput();
        public void Wheel(int delta) => throw UnexpectedInput();
        public void ReleaseAll() => throw UnexpectedInput();
        public void InputText(string value) => throw UnexpectedInput();
        public Task ReturnMainAsync(CancellationToken ct, TimeSpan? limit = null) => throw UnexpectedInput();
        private static InvalidOperationException UnexpectedInput() => new("07 线回放收到额外的地图操作。");
    }
}
