using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Offline replay of normalized map frames, without a game window or input.
    internal static bool VerifyMapFrames(int seat, string[] frames)
    {
        string root = AppContext.BaseDirectory;
        var script = new GuestScriptAssets(root);
        var first = SeatRoute.Read(script.SoloRoutes(seat).First().Path, "万叶").First(n => n.Type == "teleport");
        var target = new SeatTeleportCatalog(root).Resolve(first.Point, first.Action == "force_tp");
        using var vision = new GameTemplates(root);
        using var features = new SeatMapFeatures(root, 256);
        bool direct = true;
        foreach (string path in frames)
        {
            using var frame = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (frame.Width != 1920 || frame.Height != 1080 || vision.Slider(frame) is not { } slider ||
                (MapLandmarks.Locate(frame, slider.Y) ?? SeatTeleport.LocateMap(features, frame)) is not { } view)
            {
                Console.WriteLine("No measured map or slider");
                direct = false;
                continue;
            }
            var marker = view.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
            var region = SeatMapDrag.Regions[target.Country].Center;
            var plan = SeatTeleport.Plan(view, target.Marker, region, slider.Y);
            bool canClick = SeatTeleport.CanSelect(view, target.Marker, slider.Y);
            var previous = new SeatMapDrag(SeatMapDrag.Position(view));
            bool measured = previous.Observe(view, slider.Y, target.Marker);
            var visible = canClick && vision.Slider(frame, canvasOnly: true) != null &&
                SeatTeleport.FindMarker(vision, frame, marker, target.Type) != null;
            Console.WriteLine($"visible={visible} slider={slider.Y} marker=({marker.X},{marker.Y}) previousDrag={previous.Next(target.Marker, slider.Y)} direct={canClick} switch={plan.SwitchRegion} travel={plan.Travel} ring={SeatTeleport.SelectionRing(frame, marker)}");
            direct &= measured && canClick && !plan.SwitchRegion && plan.Travel == slider.Y;
        }
        return direct;
    }

    public static void Verify(string? referenceRoot)
    {
        var bundled = new GuestScriptAssets(AppContext.BaseDirectory);
        var potFolder = Path.Combine(AppContext.BaseDirectory, "Assets", "routes");
        var seats = Enumerable.Range(2, 3).SelectMany(n => bundled.TestRoutes(n)).Select(item => item.Path).ToArray();
        var pots = PotRoutes.Hashes.Keys.Select(id => PotRoutes.Resolve(potFolder, id)).ToArray();
        if (seats.Length != 7 || pots.Length != 5)
            throw new InvalidDataException("离线验证应覆盖 7 份占位路线与 5 份罐子路线。");
        foreach (int seat in new[] { 2, 3, 4 })
        {
            var original = bundled.TestRoutes(seat);
            var solo = bundled.SoloRoutes(seat);
            if (!solo.SequenceEqual(seat == 2 ? original : original[1..]) ||
                solo[^1] != original[^1] || bundled.RouteCount(seat) != original.Length)
                throw new InvalidDataException("单人调试只能略过 3P、4P 同锚点的联机准备段。");
        }
        var sync = new HashSet<string>();
        foreach (var file in pots)
        {
            var prefix = Path.GetFileName(file)[..2] + "/";
            foreach (var node in SeatRoute.Read(file, "万叶"))
            {
                string id = node.Type == "teleport" ? $"tp_{node.Id}" : node.SyncPoint;
                if (id.Length > 0 && !sync.Add(prefix + id)) throw new InvalidDataException("集合点重复。");
            }
        }
        if (sync.Count != 37) throw new InvalidDataException("联机集合点数量不符。");

        var catalog = new SeatTeleportCatalog(AppContext.BaseDirectory);
        using var mini = new SeatMapFeatures(AppContext.BaseDirectory, 2048);
        using var overview = new SeatMapFeatures(AppContext.BaseDirectory, 256);
        var all = new List<SeatWaypoint>();
        var hints = 0;
        foreach (var file in seats.Concat(pots))
        {
            var route = SeatRoute.Read(file, "万叶");
            for (int i = 1; i < route.Length; i++)
            {
                if (!IsApproachHint(route[i - 1], route[i])) continue;
                if (file != seats[0] && file != seats[3] && file != seats[5])
                    throw new InvalidDataException("错误合并了非占位首段的朝向节点。");
                hints++;
            }
            if (file == seats[0])
            {
                if (route is not [{ Id: 2, Type: "teleport" }, { Id: 3, Type: "orientation" }, { Id: 4, Type: "path" }] ||
                    catalog.Resolve(route[0].Point, false) is not { Type: "TeleportWaypoint", Country: "纳塔", Area: "悠悠度假村" })
                    throw new InvalidDataException("2P 度假村第一段应跳过希汐岛，直接从度假村锚点开始。");
            }
            else if (route[0].Id != 1)
                throw new InvalidDataException("其他路线必须保留首个传送点。");
            foreach (var node in route)
            {
                var position = node.Type == "teleport" ? catalog.Resolve(node.Point, node.Action == "force_tp").Arrival : node.Point;
                if (!mini.ContainsFeatures(position))
                    throw new InvalidDataException($"缺少 {Path.GetFileName(file)} 节点 {node.Id} 的局部定位特征。");
            }
            all.AddRange(route);
        }
        var loot = pots.Select(path => SeatRoute.Read(path, "行秋"))
            .Sum(nodes => Enumerable.Range(0, nodes.Length).Count(i => LootPoint(nodes, i)));
        if (loot != 15) throw new InvalidDataException("盗罐拾取同步点不完整。");
        if (hints != 3 || all.Count != 102 || all.Count(node => node.Type == "teleport") != 15 || all.Count(node => node.SyncPoint.Length > 0) != 29 ||
            !all.Any(node => node.Commands.Any(command => command.Name == "attack")))
            throw new InvalidDataException("离线验证的路线节点、传送点、同步点或万叶动作覆盖不完整。");
        var statue = catalog.Resolve(SeatTeleportCatalog.Statue, false);
        if (statue.Type != "Goddess" || statue.Country != "须弥" || !mini.ContainsFeatures(statue.Arrival))
            throw new InvalidDataException("占位脚本的须弥神像或定位特征缺失。");
        var companion = SeatRoute.Read(pots.Single(path => Path.GetFileName(path).StartsWith("07", StringComparison.Ordinal)), "琴");
        if (companion.Length != 11 || companion.Count(node => node.SyncPoint.Length > 0) != 4 ||
            companion.Any(node => node.Commands.Any(command => command.Name == "attack")) ||
            companion.Single(node => node.SyncPoint == "fight_1").Commands is not [{ Name: "wait", A: 500 }])
            throw new InvalidDataException("琴未能沿 07 路线保留通用动作与联机同步点。");

        VerifyDrags(all.Where(n => n.Type == "teleport").Select(n => catalog.Resolve(n.Point, n.Action == "force_tp")));
        VerifyCommands();
        VerifyHeading();
        if (referenceRoot is not null)
        {
            VerifyMinimap(referenceRoot, mini);
            VerifyMapProjection(referenceRoot);
        }
    }

    private static void VerifyDrags(IEnumerable<SeatTeleportPoint> destinations)
    {
        static MapTransform Fit(WorldPoint center, int y)
        {
            var image = SeatMapFeatures.ImagePoint(center, 256);
            double scale = 0.25 / (2.361 / (1 + 5 * (y - 468) / 144.0));
            return new(scale, 0, image.X - scale * 960, image.Y - scale * 540);
        }

        // Normalized locked statue centres from a dark view. Missing references
        // must leave the existing dead-reckoning path available, never fabricate a fix.
        Point[] visible = [new(599, 364), new(1263, 480), new(1211, 688), new(235, 964), new(1275, 996)];
        if (MapLandmarks.Fit(visible.AsSpan(0, 2), 533) != null ||
            MapLandmarks.Fit(visible, 490) != null ||
            MapLandmarks.Fit(visible, 533) is not { } dark ||
            dark.ToScreen(SeatMapFeatures.ImagePoint(new(9230.613, -1734.098), 256)).DistanceTo(new Point(807, 335)) > 4 ||
            dark.ToScreen(SeatMapFeatures.ImagePoint(new(9281.525, -2157.513), 256)).DistanceTo(new Point(770, 639)) > 4)
            throw new InvalidDataException("黑图参照定位偏差或错误缩放。");

        int count = 0, longest = 0;
        int pans = 0, pansWithLoss = 0;
        foreach (var destination in destinations)
        {
            count++;
            var center = SeatMapDrag.Regions[destination.Country].Center;
            foreach (int initial in new[] { 490, 533, 585 })
            foreach (double gain in new[] { 1.0, 0.92 })
            {
                var dest = destination.Marker;
                var plan = SeatTeleport.Plan(Fit(center, initial), dest, center, initial);
                if (plan.SwitchRegion) throw new InvalidDataException("不应重复切换到当前区域中心。");
                var estimate = new SeatMapDrag(center);
                var position = center;
                int slider = plan.Travel;
                int steps = 0;
                while (true)
                {
                    var measured = Fit(position, slider);
                    if (!estimate.Observe(measured, slider, dest))
                        throw new InvalidDataException("快速拖图后无法恢复实测位置。");
                    if (SeatTeleport.CanSelect(measured, dest, slider)) break;
                    if (slider > 545 && SeatTeleport.FitsAfterZoom(measured, dest, slider))
                    {
                        slider = 532;
                        continue;
                    }
                    if (++steps > 6 || estimate.Next(dest, slider, measured: true) is not { } move ||
                        Math.Abs(move.X) > SeatMapDrag.MaxX || Math.Abs(move.Y) > SeatMapDrag.MaxY)
                        throw new InvalidDataException("快速拖图未能安全到达目标。");
                    var gesture = estimate.Gesture(move.X, move.Y, slider);
                    move = estimate.Expected(gesture.X, gesture.Y, slider);
                    estimate.Advance(move.X, move.Y, slider);
                    double unit = gain / SeatMapDrag.PixelsPerUnit(slider);
                    position = new(position.X + move.X * unit, position.Y + move.Y * unit);
                }
                if (initial == 533)
                {
                    if (gain == 1) pans += steps;
                    else pansWithLoss += steps;
                    if (destination.Area == "悠悠度假村" && steps > 2)
                        throw new InvalidDataException("纳塔远距离传送多余拖动。");
                }
            }
            foreach (var y in new[] { 579, 585, 590 })
            {
                var target = destination.Marker;
                var start = SeatMapDrag.Regions[destination.Country].Center;
                var drag = new SeatMapDrag(start);
                var actual = start;
                // The entire path except the destination is unrevealed. Simulate 8% lost motion.
                while (drag.Next(target, y) is { } move)
                {
                    if (Math.Abs(move.X) > SeatMapDrag.MaxX || Math.Abs(move.Y) > SeatMapDrag.MaxY)
                        throw new InvalidDataException("拖动超出地图操作区域。");
                    double unit = (1 + 5 * (y - 468) / 144.0) / 2.361;
                    var gesture = drag.Gesture(move.X, move.Y, y);
                    move = drag.Expected(gesture.X, gesture.Y, y);
                    actual = new(actual.X + move.X * unit * 0.92, actual.Y + move.Y * unit * 0.92);
                    drag.Advance(move.X, move.Y, y);
                }
                longest = Math.Max(longest, drag.BlindSteps);
                if (actual.DistanceTo(target) > 600 || !drag.Observe(Fit(actual, y), y, target) || drag.BlindSteps != 0)
                    throw new InvalidDataException("目标区未能恢复定位。");
                if (drag.Next(target, 528) is { } fine)
                {
                    drag.Advance(fine.X, fine.Y, 528);
                    if (drag.Center.DistanceTo(target) > 2) throw new InvalidDataException("缩放后未能修正偏差。");
                }
            }
        }
        if (pans >= 40 || pansWithLoss >= 40) throw new InvalidDataException("快速拖图次数回退。");
        Console.WriteLine($"Regional start, slider 533: {pans} pans, {pansWithLoss} with 8% lost motion.");
        var origin = new WorldPoint(0, 0);
        var offCenter = new WorldPoint(110, 300);
        if (new SeatMapDrag(origin).Next(offCenter, 532) == null ||
            !SeatTeleport.CanSelect(Fit(origin, 532), offCenter, 532) ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(-700, 0), 532) ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(0, 550), 532) ||
            SeatTeleport.CanSelect(Fit(origin, 585), origin, 585) ||
            SeatTeleport.CanSelect(Fit(origin, 585), origin, 532))
            throw new InvalidDataException("大地图直点范围或缩放校验错误。");
        var distant = new WorldPoint(9000, 9000);
        if (SeatTeleport.Plan(Fit(origin, 532), offCenter, distant, 532) != new SeatTeleport.MapPlan(false, 532) ||
            SeatTeleport.Plan(Fit(origin, 490), new(-440, 0), distant, 490) != new SeatTeleport.MapPlan(false, 532) ||
            SeatTeleport.Plan(Fit(origin, 585), origin, distant, 585) != new SeatTeleport.MapPlan(false, 532) ||
            !SeatTeleport.Plan(Fit(origin, 532), distant, distant, 532).SwitchRegion ||
            !SeatTeleport.Plan(null, origin, distant, 532).SwitchRegion ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(930, 240), 532) ||
            !SeatTeleport.CanSelect(Fit(origin, 532), new(930, -240), 532))
            throw new InvalidDataException("直点、缩放、遮挡或切区策略错误。");
        // A 540 slider reading and a four-gesture approach from the east.
        var travel = new SeatMapDrag(origin);
        if (travel.Expected(370, 0, 533) != (306, 0) || travel.Expected(370, 0, 585) != (336, 0))
            throw new InvalidDataException("地图缩放与实际位移关系错误。");
        // No visible icons or terrain for multiple gestures. Recover solely
        // from a measurement near the destination, with no landmark requirement.
        var hidden = new WorldPoint(7200, -3600);
        for (int step = 0; travel.Next(hidden, 585) is { } delta; step++)
        {
            if (step >= 6) throw new InvalidDataException("黑图未能连续推进。");
            var pointer = travel.Gesture(delta.X, delta.Y, 585);
            var displacement = travel.Expected(pointer.X, pointer.Y, 585);
            travel.Advance(displacement.X, displacement.Y, 585);
        }
        if (travel.BlindSteps < 3 || travel.Center.DistanceTo(hidden) > 150 ||
            !travel.Observe(Fit(hidden, 585), 585, hidden))
            throw new InvalidDataException("黑图连续拖动后未能恢复落点。");
        var recovery = new SeatMapDrag(origin);
        var scale540 = SeatMapDrag.PixelsPerUnit(540);
        var remote = new WorldPoint(3768 / scale540, -2064 / scale540);
        if (recovery.Next(remote, 540) != (942, -516) || recovery.RetryGesture)
            throw new InvalidDataException("长距离拖动规划错误。");
        recovery.Advance(942, -516, 540);
        if (!recovery.Observe(Fit(origin, 540), 540, remote) || !recovery.RetryGesture ||
            recovery.Stalled || recovery.Next(remote, 540) != (942, -516))
            throw new InvalidDataException("空拖后未按实测位置重试。");
        recovery.Advance(942, -516, 540);
        if (!recovery.Observe(Fit(recovery.Center, 540), 540, remote) || recovery.RetryGesture || recovery.Stalled)
            throw new InvalidDataException("有效拖动后未复位。");
        foreach (int width in new[] { 1280, 1920, 2560, 3840, 5760 })
            foreach (int x in new[] { 0, 1, width / 2, width - 1 })
                if (GameWindow.AbsoluteCoordinate(x - 1920, -1920, width) * width / 65536 != x)
                    throw new InvalidDataException("多屏拖动坐标错误。");
        var stalled = new SeatMapDrag(origin);
        if (count < 12 || longest < 3 || stalled.Observe(Fit(distant, 585), 585, origin) ||
            stalled.Observe(Fit(origin, 490), 585, origin)) throw new InvalidDataException("拖动验证未拒绝跳点或错误缩放。");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            stalled.Advance(500, 0, 585);
            try { stalled.Observe(Fit(origin, 585), 585, distant); }
            catch (NavigationFailure error) when (attempt == 1 && stalled.Stalled)
            {
                var stage = "3P · 第 1/1 段 · 节点 1/7 · 地图未移动，换起点重拖 · 滑块 540 · 位移 (942,-516) · ";
                var diagnostic = Program.Diagnostic(stage, new InvalidOperationException("private", error));
                if (diagnostic.Length > 80 || !diagnostic.EndsWith(error.Message, StringComparison.Ordinal) ||
                    Program.Diagnostic(stage, new InvalidOperationException("private")).Contains("private"))
                    throw new InvalidDataException("导航错误摘要不正确。");
                Console.WriteLine($"Map predictions passed for {count} teleport nodes at 3 zoom readings, up to {longest} consecutive hidden segments.");
                return;
            }
        }
        throw new InvalidDataException("未拦截连续空拖。");
    }

    private static void VerifyCommands()
    {
        var commands = SeatRoute.Compile(";万叶 keydown(E),wait(0.47),keyup(E),attack(0.2);琴 click(middle);wait(0.5)", "万叶");
        if (commands is not [{ Name: "keydown", Key: "E" }, { Name: "wait", A: 470 }, { Name: "keyup", Key: "E" },
            { Name: "attack", A: 200 }, { Name: "wait", A: 500 }])
            throw new InvalidDataException("角色动作脚本的分支选择或顺序错误。");

        const string mixed = "万叶 keydown(E);当前角色 wait(0.1);枫原万叶 keyup(E);通用角色 wait(0.2);琴 click(middle)";
        if (SeatRoute.Compile(mixed, "枫原万叶") is not [{ Name: "keydown" }, { A: 100 }, { Name: "keyup" }, { A: 200 }] ||
            SeatRoute.Compile(mixed, "行秋") is not [{ A: 100 }, { A: 200 }])
            throw new InvalidDataException("未按当前出战角色保留通用策略。");
        try { SeatRoute.Compile("keypress(F12)", "万叶"); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("路线动作解析器未拒绝未知的操作。");
    }

    private static void VerifyHeading()
    {
        var start = new WorldPoint(-3393.31, -3555.81);
        var end = new WorldPoint(-3391.99, -3550.19);
        var diff = SeatVision.AngleDifference(TargetHeading(start, end), 173);
        if (DirectionKeys(diff) != ("D", null) || DirectionKeys(-90) != ("A", null) ||
            DirectionKeys(-180) != ("S", null) || DirectionKeys(-45) != ("W", "A"))
            throw new InvalidDataException("镜头固定时的相对移动方向错误。");
        var frozen = new CameraTurn();
        double initial = 2.4;
        for (int i = 1; i <= 6; ++i)
        {
            frozen.Plan(173, diff, initial);
            frozen.Observe(173, ref initial);
            if (frozen.Stalled != (i == 6)) throw new InvalidDataException("镜头不响应判定错误。");
        }
        const int size = 212;
        var pixels = new Vec3b[size * size];
        Array.Fill(pixels, new Vec3b(110, 110, 110));
        if (SeatVision.ConeDirection(pixels, size, size) is not null)
            throw new InvalidDataException("朝向识别接收了与摄像机无关的纯色图像。");
        foreach (var heading in new[] { 0, 65, 80, 85, 125, 173, 179, 195, 210, 257, 278, 355 })
        {
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    var angle = Math.Atan2(y - size / 2, x - size / 2) * 180 / Math.PI;
                    var radius = double.Hypot(x - size / 2, y - size / 2);
                    var light = Math.Abs(SeatVision.AngleDifference(angle, heading)) <= 45
                        ? Math.Max(0, (118 - 1.43 * radius) / 255) : 0;
                    byte Shade(int value) => (byte)(value + light * (255 - value));
                    pixels[y * size + x] = x > size / 2 + 14
                        ? new Vec3b(Shade(132), Shade(117), Shade(51))
                        : new Vec3b(Shade(91), Shade(165), Shade(180));
                }
            if (SeatVision.ConeDirection(pixels, size, size) is not { } result || Math.Abs(SeatVision.AngleDifference(heading, result)) > 3)
                throw new InvalidDataException($"离线朝向识别未定位到 {heading}°。");
        }
        foreach (var sensitivity in new[] { 1.2, 2.4, 5, 10 })
        {
            var turn = new CameraTurn();
            double units = 2.4, current = 173;
            for (int attempt = 0; attempt < 16; ++attempt)
            {
                double difference = SeatVision.AngleDifference(-103, current);
                if (Math.Abs(difference) < 7) break;
                current = Math.IEEERemainder(current + turn.Plan(current, difference, units) / sensitivity, 360);
                turn.Observe(current, ref units);
            }
            if (Math.Abs(SeatVision.AngleDifference(-103, current)) >= 7)
                throw new InvalidDataException("踏鞴砂传送后未能根据实际转角对准下一节点。");
        }
    }

    private static void VerifyMapProjection(string bgiRoot)
    {
        var path = Path.Combine(bgiRoot, "Assets", "Map", "Teyvat", "Teyvat_0_256.png");
        using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        using var big = new SeatMapFeatures(bgiRoot, 256);
        foreach (var position in new[] { SeatTeleportCatalog.Statue, new WorldPoint(2763.7588, 9453.8516) })
        {
            var expected = SeatMapFeatures.ImagePoint(position, 256);
            var center = new Point((int)Math.Round(expected.X), (int)Math.Round(expected.Y));
            using var crop = new Mat(image, new Rect(center.X - 240, center.Y - 135, 480, 270));
            using var enlarged = new Mat();
            using var frame = new Mat();
            Cv2.Resize(crop, enlarged, new Size(1920, 1080), interpolation: InterpolationFlags.Nearest);
            Cv2.CvtColor(enlarged, frame, ColorConversionCodes.GRAY2BGR);
            if (SeatTeleport.LocateMap(big, frame) is not { } fit)
                throw new InvalidDataException($"无法识别地图基准图 ({position.X:F1}, {position.Y:F1})。");
            var mapped = fit.ToMap(960, 540);
            var screen = fit.ToScreen(new Point2f(center.X, center.Y));
            if (double.Hypot(mapped.X - center.X, mapped.Y - center.Y) > 2 || Math.Abs(screen.X - 960) > 8 || Math.Abs(screen.Y - 540) > 8)
                throw new InvalidDataException("地图坐标到屏幕坐标的往返验证失败。");
        }
    }

    private static void VerifyMinimap(string bgiRoot, SeatMapFeatures features)
    {
        var folder = Path.Combine(bgiRoot, "Assets", "Map", "Teyvat");
        var sources = new (string Asset, int Left, int Top, WorldPoint World)[]
        {
            ("MapBack_4", 15684, 2144, new WorldPoint(13977, 468)),
            ("MapBack_1", 7168, 6144, new WorldPoint(5384, -2456)),
            ("MapBack_3", 8, -1016, new WorldPoint(-3394, -3555)),
            ("MapBack_07", 9216, 11264, new WorldPoint(2764, 9454)),
            ("MapBack_2", 2318, 5120, new WorldPoint(-256, 629)),
        };
        using var vision = new SeatVision(bgiRoot);
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var minimapView = new Mat(frame, SeatVision.MiniMap);
        if (vision.LocateMinimap(features, frame, sources[0].World) is not null)
            throw new InvalidDataException("局部定位接收了纯色小地图。");

        foreach (var source in sources)
        {
            using var map = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(folder, source.Asset + "_gray.webp")), ImreadModes.Grayscale);
            var (width, height) = (SeatVision.MiniMap.Width, SeatVision.MiniMap.Height);
            using var crop = new Mat(map, new Rect(source.Left - (int)source.World.X - width / 2,
                source.Top - (int)source.World.Y - height / 2, width, height));
            Cv2.CvtColor(crop, minimapView, ColorConversionCodes.GRAY2BGR);
            if (vision.LocateMinimap(features, frame, source.World) is not { } fit ||
                SeatMapFeatures.WorldPosition(fit.ToMap(width / 2.0, height / 2.0), 2048).DistanceTo(source.World) > 1.5)
                throw new InvalidDataException($"未能定位离线小地图基准图 {source.Asset}。");
            var differentRegion = source.World == sources[0].World ? sources[1].World : sources[0].World;
            if (vision.LocateMinimap(features, frame, differentRegion) is not null)
                throw new InvalidDataException($"离线小地图基准图 {source.Asset} 错误接受了其他地区的先验。");
        }
    }
}
