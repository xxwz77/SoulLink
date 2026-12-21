using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Offline replay of normalized map frames, without a game window or input.
    internal static bool VerifyMapFrames(int seat, string[] frames)
    {
        string root = AppContext.BaseDirectory;
        var script = new GuestScriptAssets(root);
        var first = SeatRoute.Read(script.TestRoutes(seat)[^1].Path, "万叶")[0];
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
        VerifyBgiActions();
        VerifyCollectionImport();
        VerifyLocalPaths();
        VerifyTransform();
        VerifyScene();
        VerifyWeakTerrain();
        VerifyCourseCorrection();
        VerifyRouteCourse();
        RouteCorridor.Verify();
        VerifyForwardControl();
        VerifyGroundDecisions();
        VerifyCameraHeading();
        if (RouteProjection.Project(new(100,100),new(95,100),.5,0) != new Point(178,125) ||
            RouteProjection.Project(new(100,100),new(95,100),.5,90) != new Point(168,115) ||
            RouteProjection.Foot(new(4,2),new(0,0),new(10,0)) != new WorldPoint(4,0) ||
            RouteProjection.Foot(new(4,2),new(5,5),new(5,5)) != new WorldPoint(5,5) ||
            RouteProjection.Aim(new(2700,9481.3),new(2703,9483.1),30,[GateGround,DoorFoot]) != null ||
            RouteProjection.Aim(new(2700,9484),new(2703,9485.8),30,[GateGround,DoorFoot]) == null ||
            RouteProjection.Aim(new(2700,9484),new(2703,9485.8),140,[GateGround,DoorFoot]) != null)
            throw new InvalidDataException("导航线缩放、旋转或偏航校验失败");
        if (!RouteProjection.Turn(new(0,0),new(10,0),new(10,10)) ||
            RouteProjection.Turn(new(0,0),new(10,0),new(20,1)))
            throw new InvalidDataException("直线和转向点未分开");
        VerifyLayeredMaps(AppContext.BaseDirectory);
        var bundled = new GuestScriptAssets(AppContext.BaseDirectory);
        var potFolder = Path.Combine(AppContext.BaseDirectory, "Assets", "routes");
        var seats = Enumerable.Range(2, 3).SelectMany(n => bundled.TestRoutes(n)).Select(item => item.Path).ToArray();
        var pots = PotRoutes.Hashes.Keys.Select(id => PotRoutes.Resolve(potFolder, id)).ToArray();
        if (seats.Length != 3 || pots.Length != 4)
            throw new InvalidDataException("离线验证应覆盖 3 份占位路线与 4 份罐子路线。");
        foreach (int seat in new[] { 2, 3, 4 })
        {
            var original = bundled.TestRoutes(seat);
            var solo = bundled.SoloRoutes(seat);
            if (original.Length != 1 || !original[0].Path.EndsWith("踩点2.json", StringComparison.Ordinal) ||
                bundled.List(GuestScriptAssets.RouteFolders[seat - 2]).Length != 1 || !solo.SequenceEqual(original) ||
                bundled.RouteCount(seat) != original.Length)
                throw new InvalidDataException($"{seat}P 单人调试与联机占位均应只使用终点原文件。");
            foreach (var segment in solo)
            {
                var nodes = SeatRoute.Read(segment.Path, "万叶");
                using var raw = SeatRoute.Document(File.ReadAllBytes(segment.Path));
                var positions = raw.RootElement.GetProperty("positions").EnumerateArray();
                if (!nodes.Select(node => (node.Id, node.Point, node.Type, node.Mode, node.Action, node.SyncPoint))
                    .SequenceEqual(positions.Select(point => (point.GetProperty("id").GetInt32(),
                        new WorldPoint(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble()),
                        Text(point, "type"), Text(point, "move_mode"), Text(point, "action"), Text(point, "sync_point_id")))))
                    throw new InvalidDataException($"{seat}P 路线的原版节点、坐标、动作或同步标识被改变。");
            }
            var lastSegment = original[^1];
            var route = SeatRoute.Read(lastSegment.Path, "万叶");
            if (seat == 3 && (!route[2].DirectGlide || route[2].Action != "stop_flying" ||
                !ExecutionCommands(route[1].Commands).SequenceEqual(new SeatCommand[] { new("wait", A: 1000) }) ||
                route[1].Point != route[2].Point || route[2].Point != new WorldPoint(5347.8359375, -2418.6884765625) ||
                route[3].Point != new WorldPoint(5346.1669921875, -2400.4140625) || route[3].Mode != "dash"))
                throw new InvalidDataException("权杖厅必须按原路线对准第 3 点并落地，再走向第 4 点。");
            if (seat == 2 && (CrossedLaunch(route[4].Point, new(14027.5, 472.9), 185) ||
                !CrossedLaunch(route[4].Point, new(14033.8, 473.3), 185) ||
                DirectionKeys(TravelDirection(SeatVision.AngleDifference(
                    TargetHeading(new(14033.8, 473.3), route[4].Point), 185), 13.8, 3, null)).First != "A"))
                throw new InvalidDataException("度假村越崖前后按键衔接异常。");
            if (seat == 2 && (!IsTransform(route[2], route[3]) || !TransfersForward(route[3], route[4]) ||
                !ExecutionCommands(route[3].Commands).SequenceEqual(new SeatCommand[] {
                    new("keydown", "SPACE"), new("wait", A: 900), new("keyup", "SPACE"),
                    new("keydown", "W"), new("wait", A: 200), new("keypress", "E"), new("wait", A: 1700),
                    new("keypress", "E"), new("wait", A: 1200) }) ||
                !ExecutionCommands(route[3].Commands, true).SequenceEqual(
                    route[3].Commands.Append(new SeatCommand("wait", A: 900))) ||
                TransfersForward(route[3], route[4] with { SyncPoint = "wait" }) ||
                TransfersForward(route[3] with { Commands = [new("keydown", "W"), new("keydown", "E")] }, route[4]) ||
                !route[6].Commands.Contains(new SeatCommand("mousehold", "right", 200)) ||
                route.Any(n => n.Commands.Any(c => c.Name == "attack" || c.Key == "left"))))
                throw new InvalidDataException("度假村附身、起跳衔接或末段冲刺动作异常。");
            if (route[0].Type != "teleport" || route.Count(node => node.Type == "teleport") != 1 ||
                route[^1].Point != new WorldPoint(lastSegment.X, lastSegment.Y))
                throw new InvalidDataException($"{seat}P 末段应从原传送点出发并保留原占位终点。");
        }
        static string Text(System.Text.Json.JsonElement point, string field) =>
            point.TryGetProperty(field, out var value) ? value.GetString()?.Trim() ?? "" : "";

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
        if (sync.Count != 36) throw new InvalidDataException("联机集合点数量不符。");

        var catalog = new SeatTeleportCatalog(AppContext.BaseDirectory);
        using var mini = new SeatMapFeatures(AppContext.BaseDirectory, 2048);
        using var overview = new SeatMapFeatures(AppContext.BaseDirectory, 256);
        var all = new List<SeatWaypoint>();
        var hints = 0;
        foreach (var file in seats.Concat(pots))
        {
            var route = SeatRoute.Read(file, "万叶");
            var bytes = File.ReadAllBytes(file);
            var submitted = SeatRoute.WithPotMeetings(SeatRoute.ReadFileRoute(bytes, "万叶", out _), bytes);
            if (System.Text.Json.JsonSerializer.Serialize(route) != System.Text.Json.JsonSerializer.Serialize(submitted) ||
                !route.Zip(submitted).All(pair => ExecutionCommands(pair.First.Commands).SequenceEqual(ExecutionCommands(pair.Second.Commands))))
                throw new InvalidDataException("同一文件经不同入口编译得到不同节点或动作。");
            for (int i = 1; i < route.Length; i++)
            {
                if (!IsApproachHint(route[i - 1], route[i])) continue;
                hints++;
            }
            if (file == seats[0] && (Path.GetFileName(file) != "纳塔-度假村多人狗粮踩点2.json" ||
                route.Length != 8 || route[0].Type != "teleport"))
                throw new InvalidDataException("度假村仅执行最后一份原文件，包括起始传送点。");
            if (route[0].Id != 1)
                throw new InvalidDataException("所有路线必须保留首个传送点。");
            foreach (var node in route)
            {
                var position = node.Type == "teleport" ? catalog.Resolve(node.Point, node.Action == "force_tp").Arrival : node.Point;
                if (!mini.ContainsFeatures(position))
                    throw new InvalidDataException($"缺少 {Path.GetFileName(file)} 节点 {node.Id} 的局部定位特征。");
            }
            all.AddRange(route);
        }
        if (all.Count(n => n.DirectGlide) != 1)
            throw new InvalidDataException("仅权杖厅第二段执行直飞。");
        var loot = pots.Select(path => SeatRoute.Read(path, "行秋"))
            .Sum(nodes => Enumerable.Range(0, nodes.Length).Count(i => LootPoint(nodes, i)));
        var lifts = pots.SelectMany(path => SeatRoute.Read(path, "万叶"))
            .Where(n => UsesPotLift("枫原万叶", n, n.Commands)).ToArray();
        if (lifts.Length != 14 || lifts.Any(n => UsesPotLift("荒泷一斗", n, n.Commands)))
            throw new InvalidDataException("万叶精准靠近与落地保护点错误。");
        var soloNodes = pots.SelectMany(path => SeatRoute.Read(path, "尼可")).ToArray();
        var soloLifts = soloNodes.Where(n => UsesPotLift("万叶", n, SoloGatherCommands(n))).ToArray();
        if (!soloLifts.Select(n => n.Point).SequenceEqual(lifts.Select(n => n.Point)) ||
            soloNodes.Where(n => !soloLifts.Contains(n)).SelectMany(SoloGatherCommands)
                .Any(c => c.Key is "E" or "F" || c.Name == "attack"))
            throw new InvalidDataException("尼可单人跑图与万叶策略未隔离");
        var missedShield = new ShieldWindow(20000,16000);
        missedShield.Attempt(100);
        if (missedShield.Needed(1650,9000) || !missedShield.Needed(1700,9000) || missedShield.ProtectedUntil != 0)
            throw new InvalidDataException("未生效的 E 不应记作有效护盾");
        var firstShield = new ShieldWindow(20000, 16000);
        var otherShield = new ShieldWindow(15000, 18000);
        firstShield.Attempt(100);
        firstShield.Observe(100, 600, 15500);
        otherShield.Observe(100, 600, 17500);
        if (firstShield.Needed(16000, 9000) || firstShield.Needed(16300, 3000) ||
            !firstShield.Needed(16300, 9000) || otherShield.Needed(16300, 9000) ||
            !otherShield.Needed(18300, 9000) || Enumerable.Range(15,21).Any(id => RiskAhead(id) != 0) || SafeShieldSite(15,new(2664.83,9456.67)) || RiskAhead(6) == 0 || !SafeShieldSite(8,new(2666,9441)) ||
            CooldownMs("15.3") != 15300 || CooldownMs("15") != 0 || CooldownMs("18.9") != 0 ||
            lifts.Any(n => !ReferenceEquals(n.Commands, ReserveShield(n.Commands))))
            throw new InvalidDataException("护盾覆盖窗口、角色隔离或万叶 E 保护失败。");
        firstShield.Boundary(17000, true);
        firstShield.Observe(21500, 22000, 15500);
        firstShield.Boundary(23000, false);
        if (firstShield.ExposureMs != 6000 || firstShield.CoveredMs != 4600 || otherShield.ExposureMs != 0)
            throw new InvalidDataException("盾间空档或角色覆盖率计算错误。");
        foreach (string shieldActor in new[] { "茜特菈莉", "尼可" })
        {
            var shieldNodes = SeatRoute.Read(PotRoutes.Resolve(potFolder, "08"), shieldActor);
            foreach (int id in new[] { 6, 12, 30 })
                if (shieldNodes[id-1].Commands is not [{ Name:"bgi-attack" }, { Name:"keypress", Key:"E" },
                    { Name:"wait" }, { Name:"keypress", Key:"E" }, ..])
                    throw new InvalidDataException("开盾训练点未匹配原攻击和双 E。");
        }
        var landingTest = new LiftLanding();
        foreach (long ms in new long[] { 200, 300, 750, 960 })
            if (landingTest.Observe(ms, default, ms == 960 ? SeatMotion.Flying : SeatMotion.Normal))
                throw new InvalidDataException("空中误判已落地。");
        if (landingTest.Observe(1200, default, SeatMotion.Normal) ||
            landingTest.Observe(1400, default, SeatMotion.Normal) ||
            landingTest.Observe(2899, default, SeatMotion.Normal) ||
            !landingTest.Observe(2900, default, SeatMotion.Normal))
            throw new InvalidDataException("万叶落地未停留满 1.5 秒。");
        if (!BrakeForHeading(115,176) || !BrakeForHeading(130,176) ||
            BrakeForHeading(355,4) || BrakeForHeading(141,176) || !BrakeForHeading(140,176) ||
            CanAccelerate(130,176) || CanAccelerate(null,176) || !CanAccelerate(355,4))
            throw new InvalidDataException("长街偏航制动或转向确认错误");
        byte[] LegacyBytes(string id)
        {
            var bytes = File.ReadAllBytes(Path.Combine(potFolder, "Legacy", id + ".json"));
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) != PotRoutes.LegacyHashes[id])
                throw new InvalidDataException("旧版罐子路线来源不一致");
            return bytes;
        }
        int nativePickups = 0;
        foreach (var input in pots)
        {
            var route = SoulRoute.Parse(SoulRoute.FromBgi(File.ReadAllBytes(input)));
            var embedded = SoulRoute.Bundled(input);
            if (System.Text.Json.JsonSerializer.Serialize(embedded) != System.Text.Json.JsonSerializer.Serialize(route))
                throw new InvalidDataException("内置文件与当前转换结果不一致");
            var line = route.Legs.SelectMany(leg=>leg.Line).ToArray();
            var id = Path.GetFileName(input)[..2];
            int[] expected = id switch
            {
                "07" => [4,9], "08" => [3,8,13,19,23,30,31,34],
                "09" => [2,8], "10" => [3,10,14], _ => []
            };
            if (!line.Where(x=>x.Marker=="pickup").Select(x=>x.StepId).SequenceEqual(expected))
                throw new InvalidDataException("组合路线拾取顺序不符");
            if (!line.Select(v => (v.StepId, v.At)).SequenceEqual(route.Steps
                .Where(s => s.Kind is "path" or "target").Select(s => (s.Id, s.At))))
                throw new InvalidDataException("SL 回放必须保留原节点位置、顺序及所有异点等待");
            if (route.Version!=2 || line.Any(x=>x.Pace=="sprint" && x.SprintMode!="tap") ||
                route.Legs.Any(l=>l.Corridors.Length != 0))
                throw new InvalidDataException("SL 回放不应使用旧版引导点或纠偏走廊");
            if (id == "10")
                foreach (var actor in new[]{"万叶","那维莱特","茜特菈莉","尼可","未指定角色"})
                {
                    var scripted = route.Compile(actor);
                    if (!scripted.Where(n => n.Action == "stop_flying").Select(n => n.Id).SequenceEqual([9, 12]) ||
                        !scripted.Where(n => n.RetryMapOnMiss).Select(n => n.Id).SequenceEqual([8]))
                        throw new InvalidDataException("落地动作和地图重识别不得因角色而改变");
                }

            // Keep testing the previous export independently of SL playback.
            line = BuildLegs(id == "08" ? route.Compile("万叶") : ExportFixture(id), reviewed:true)
                .SelectMany(leg => leg.Line).ToArray();
            if (id == "07" && (line.Length != 5 || line[3].At != WestAisle || line[1].At != WestApproach ||
                line[1].Pace != "sprint" || line[2].At != WestFace ||
                RouteProjection.Foot(new(2766.5,9432.5),new(2787,9452),WestApproach)
                    .DistanceTo(new(2766.5,9432.5)) < 4))
                throw new InvalidDataException("城西第二段直行距黑石过近或转向点重复");
            if (expected.Length == 8 && (line.Single(x=>x.At==GateGround).Pace!="sprint" || line.Single(x=>x.At==DoorFoot).RunAt!=6 ||
                line.Single(x=>x.At==DoorFoot).Pace!="sprint" || line.Count(x=>x.StepId==34)!=2 ||
                line.Any(x=>x.StepId==34 && x.Pace=="sprint")))
                throw new InvalidDataException("道路、门框或绕柱节奏不符");
            if (expected.Length == 3 && (line.Count(x=>x.SprintMode == "tap" && x.StepId is 2 or 3 &&
                x.MotionAt(19)=="sprint" && x.AtDistance(19)=="sprint" && x.MotionAt(17)=="run")!=2 || !line.Any(x=>x.At==SnowGlideAim)))
                throw new InvalidDataException("雪地起步或滑翔落点不符");
            if (expected.Length==3)
            {
                var window = line.Single(x=>x.StepId==15).Plunge;
                if (window==null || !window.Stable(new(3028.5,9386.5),new(3029,9386)) ||
                    window.Stable(new(3030.5,9388.5),new(3029,9386)) ||
                    window.Stable(new(3028.5,9386.5),new(3028.5,9384.5)))
                    throw new InvalidDataException("落地复核窗口异常");
            }
            nativePickups += expected.Length;
        }
        if (nativePickups != 15) throw new InvalidDataException("转换丢失拾取位置");
        foreach (var (id, fullCount, localCount) in new[] { ("07",9,5), ("08",25,17), ("09",9,5), ("10",12,7) })
        {
            var route = SeatRoute.Read(PotRoutes.Resolve(potFolder, id), "万叶");
            if (id == "07") VerifyPotCorrection(SeatRoute.Parse(LegacyBytes(id), "万叶"));
            foreach (bool full in new[] { true, false })
            {
                var trace = new List<string>();
                for (int i = 0; i < route.Length; i++)
                {
                    var point = PotMeeting(route, i, full, 0);
                    if (point != null) trace.Add(point);
                    if (PotMeeting(route, i, full, i + 1) != null || PotMeeting(route, i, full, i) != point)
                        throw new InvalidDataException($"{id} 卡住回退重复或遗漏同步点");
                    if (LootPoint(route, i)) trace.Add("loot_" + route[i].SyncPoint[6..]);
                }
                trace.Add("end");
                if (trace.Count != (full ? fullCount : localCount) || trace.Distinct().Count() != trace.Count ||
                    trace[0] != (full ? "tp_1" : "fight_1") || trace[1] != (full ? "fight_1" : "loot_2"))
                    throw new InvalidDataException($"{id} 联机罐子会合顺序错误");
            }
        }
        foreach (string actor in new[] { "万叶", "那维莱特", "尼可", "茜特菈莉" })
        {
            int arrivals = 0;
            foreach (var path in pots)
            {
                var route = SeatRoute.Read(path, actor);
                var starts = route.Where((_, i) => LootArrival(route, i)).Select(n => n.Point).ToArray();
                bool scanning = false;
                for (int i = 0; i < route.Length; i++)
                {
                    if (LootArrival(route, i))
                    {
                        if (scanning) throw new InvalidDataException("重复开始拾取");
                        scanning = true;
                    }
                    if (LootPoint(route, i))
                    {
                        if (!scanning) throw new InvalidDataException("未开始拾取就结束");
                        scanning = false;
                    }
                }
                if (scanning) throw new InvalidDataException("罐点到达与拾取结束不匹配");
                var rendered = route.SelectMany((node, j) => node.Type == "teleport"
                    ? new RouteProjection(route,j+1,false,reviewed:false).Pickups : Array.Empty<WorldPoint>());
                if (!rendered.SequenceEqual(starts)) throw new InvalidDataException("绿色点与实际拾取触发位置不符");
                arrivals += starts.Length;
            }
            if (arrivals != 15) throw new InvalidDataException("到点拾取不应依赖角色技能");
        }
        if (loot != 15) throw new InvalidDataException("盗罐拾取同步点不完整。");
        if (hints != 0 || all.Count != 87 || all.Count(node => node.Type == "teleport") != 10 || all.Count(node => node.SyncPoint.Length > 0) != 29 ||
            !all.Any(node => node.Commands.Any(command => command.Name is "attack" or "bgi-attack")))
            throw new InvalidDataException("离线验证的路线节点、传送点、同步点或万叶动作覆盖不完整。");
        var cityRoute = SeatRoute.Read(pots.Single(path => Path.GetFileName(path).StartsWith("08", StringComparison.Ordinal)), "万叶");
        foreach (int id in new[] { 4, 14 })
        {
            var first = cityRoute.Single(n => n.Id == id - 1);
            var second = cityRoute.Single(n => n.Id == id);
            if (!WaitAtSamePot(first, second) || WaitAtSamePot(second, first) ||
                WaitAtSamePot(first, second with { Point = new(0, 0) }) ||
                WaitAtSamePot(first, second with { SyncPoint = "" }) ||
                !LootPoint(cityRoute, id - 1) || LootPoint(cityRoute, id - 2))
                throw new InvalidDataException("08 同点等待被错误移动、跳过同步或触发重复拾取。");
        }
        // The historical exporter uses its original command encoding.
        // It never supplies movement data to the live executor.
        SeatWaypoint[] ExportFixture(string id)
        {
            var bytes = LegacyBytes(id);
            using var raw = SeatRoute.Document(bytes);
            return SeatRoute.ReadBgi(raw.RootElement, "万叶", bytes);
        }
        var west = ExportFixture("07");
        if (!WestLedge(west[3], west[4]) || WestLedge(west[3], west[5]) ||
            WestLedge(cityRoute[3], cityRoute[4]) ||
            !WestBoulder(west[6], west[7], new(2786.5, 9451.5)) ||
            WestBoulder(west[6], west[7], new(2766.5, 9432.5)) ||
            WestBoulder(west[6], west[7] with { Point = WestPass }, new(2786.5, 9451.5)) ||
            WestBoulder(cityRoute[6], cityRoute[7], new(2786.5, 9451.5)))
            throw new InvalidDataException("07 坡顶复核或黑石绕行条件错误。");
        ApplyStreetGuides(west);
        if (west[8].Point != WestRail || west[8].Mode != "jump" || west[7].Point != WestRunUp || west[2].Commands.Any(c => c.Name == "click") || west[4].Mode != "walk" ||
            west[5].Mode != "walk" || !west[4].Commands.Any(c => c.Name == "keydown" && c.Key == "E"))
            throw new InvalidDataException("07 平台精准靠近或万叶技能出错。");
        var northeast = ExportFixture("09");
        var southwest = ExportFixture("10");
        var direct = SimplifySnowApproach(southwest);
        var changed = southwest.ToArray();
        changed[12] = changed[12] with { Commands = [new("wait", A: 1)] };
        if (direct.Length != southwest.Length - 1 || direct[11].Point != SnowLaunch ||
            direct[11].Mode != "dash" || !direct.Skip(12).SequenceEqual(southwest.Skip(13)) ||
            SimplifySnowApproach(changed) != changed || SimplifySnowApproach(northeast) != northeast)
            throw new InvalidDataException("城西南直跑起飞点、开翼或自定义路线保护异常。");
        var snow = southwest.ToArray();
        ApplyStreetGuides(snow);
        if (snow[14] != (southwest[14] with { Point = SnowGlideAim }) ||
            snow[15] != southwest[15] || PotLane.Find(9,snow[7].Point,snow[8].Point) is not { } lane ||
            lane.Aim(new(3002,9369),out bool deviated).Y < 9373 || !deviated ||
            !ReadyGlyph(41,241,0) || ReadyGlyph(35,105,0) || ReadyGlyph(251,375,45))
            throw new InvalidDataException("城西南岩壁、落点或万叶技能就绪判据错误。");
        var adjusted = cityRoute.ToArray();
        ApplyStreetGuides(adjusted);
        if (adjusted[6].Point.DistanceTo(new(2666.6, 9454.2)) > 0.01 ||
            adjusted[9] != cityRoute[9] ||
            adjusted[15].Point.DistanceTo(new(2682.7, 9452.2)) > 0.01 ||
            adjusted[16].Point.DistanceTo(new(2682.5, 9440.7)) > 0.01 ||
            adjusted[27] != (cityRoute[27] with { Point = new(2692.3, 9324.6) }) ||
            adjusted[28] != (cityRoute[28] with { Point = RackTop }) ||
            adjusted[10] != (cityRoute[10] with { Point = new(2649.2, 9440.04) }) ||
            adjusted[20] != (cityRoute[20] with { Point = IceBend }) ||
            IcePassAim(new(2687.8,9396.4),adjusted[21].Point).X >= 2687.8 ||
            IcePassAim(IceBend,adjusted[21].Point).X <= IceBend.X ||
            adjusted.Where((node, i) => i is not (6 or 9 or 10 or 15 or 16 or 20 or 27 or 28) && node != cityRoute[i]).Any())
            throw new InvalidDataException("08 街口引导点或同步点异常。");
        if (DirectionKeys(SeatVision.AngleDifference(TargetHeading(new(2665.6,9440.5), RailExit),135)) != ("S","D") ||
            DirectionKeys(SeatVision.AngleDifference(TargetHeading(new(2665.6,9440.5), RailExit),90)) != ("S",null))
            throw new InvalidDataException("08 护栏回程方向错误。");
        if (EscapeHeading(adjusted[29], new(2688.5,9320.5), 315, 1) != 0 ||
            EscapeHeading(adjusted[10], new(2654,9450), 90, 1) != 0 ||
            EscapeHeading(adjusted[11], new(2656,9444), 180, 1) != 90 ||
            adjusted[28].Mode != "jump" ||
            EscapeHeading(adjusted[20], new(2662,9405), 160, 1) == EscapeHeading(adjusted[20], new(2662,9405), 160, 2))
            throw new InvalidDataException("误攀落地后的避让方向错误。");
        if (StairBearingPoint(adjusted[11], new(2654.5, 9442.5)).Y >= 9442 ||
            StairBearingPoint(adjusted[12], new(2660.5, 9441.5)).X <= 2659 ||
            StairBearingPoint(adjusted[12], new(2660,9450)) != adjusted[12].Point)
            throw new InvalidDataException("城东楼梯未绕开上层栏杆。");
        VerifyInspectionGuides(west, adjusted, northeast, southwest);
        var protectedRack = cityRoute.ToArray();
        protectedRack[28] = protectedRack[28] with { SyncPoint = "keep" };
        ApplyStreetGuides(protectedRack);
        if (protectedRack[27] != cityRoute[27] || protectedRack[28].Mode != "jump")
            throw new InvalidDataException("木架引导覆盖了同步路线。");
        if (!IsIceGate(cityRoute[4], cityRoute[5]) || IsIceGate(null, cityRoute[5]) ||
            IsIceGate(cityRoute[4], cityRoute[5] with { Point = default }) ||
            !IsPillarExit(northeast[5], northeast[6]) || IsPillarExit(southwest[5], southwest[6]) ||
            !IsNarrowDoor(southwest[5], southwest[6]) || IsNarrowDoor(northeast[5], northeast[6]) ||
            IsNarrowDoor(southwest[5], southwest[6] with { Point = default }) ||
            DirectionKeys(SeatVision.AngleDifference(TargetHeading(new(2929, 9409), southwest[1].Point), 345)) != ("S", null))
            throw new InvalidDataException("09 墙沿出口、10 门框或反向起步条件错误。");
        var obstacle = cityRoute.Single(n => n.Id == 8);
        if (!CanStepAroundPot(obstacle, SeatMotion.Normal, 15) ||
            CanStepAroundPot(obstacle, SeatMotion.Normal, 2) ||
            CanStepAroundPot(obstacle, SeatMotion.Climbing, 15) ||
            CanStepAroundPot(obstacle, SeatMotion.Flying, 15) ||
            !NeedsCourseAdjustment(-10, 25) || NeedsCourseAdjustment(5, 30) ||
            NeedsCourseAdjustment(9, 10) || NeedsCourseAdjustment(125, 30))
            throw new InvalidDataException("地面目标绕障或起步后的方向复核未按距离和动作限制。");
        var recovery = catalog.Resolve(Mingyun, false);
        if (recovery is not { Type: "Goddess", Country: "璃月" } || !mini.ContainsFeatures(recovery.Arrival))
            throw new InvalidDataException("99 明蕴镇神像复苏数据不完整。");
        var statue = catalog.Resolve(SeatTeleportCatalog.Statue, false);
        if (statue.Type != "Goddess" || statue.Country != "须弥" || !mini.ContainsFeatures(statue.Arrival))
            throw new InvalidDataException("占位脚本的须弥神像或定位特征缺失。");
        var companion = SeatRoute.Read(pots.Single(path => Path.GetFileName(path).StartsWith("07", StringComparison.Ordinal)), "琴");
        if (companion.Length != 10 || companion.Count(node => node.SyncPoint.Length > 0) != 4 ||
            companion.Single(node => node.SyncPoint == "fight_1").Commands is not [{ Name: "wait", A: 200 }, { Name:"keydown", Key:"E" }, .., { Name:"wait", A:500 }] ||
            companion.Single(node => node.SyncPoint == "fight_2").Commands is not [{ Name: "wait", A: 500 }])
            throw new InvalidDataException("琴未能沿 07 路线保留通用动作与联机同步点。");

        VerifyDrags(all.Where(n => n.Type == "teleport").Select(n => catalog.Resolve(n.Point, n.Action == "force_tp")));
        VerifyTransitionWaits();
        VerifySoloMovementProgress();
        VerifyWeatherMinimap(bundled: AppContext.BaseDirectory);
        VerifyCommands();
        VerifyHeading();
        if (referenceRoot is not null)
        {
            VerifyMinimap(referenceRoot, mini);
            VerifyMapProjection(referenceRoot);
        }
    }

    private static void VerifyRoofProgress(RouteSegment line)
    {
        var atLip = new WorldPoint(2681.5,9439.5);
        var roof = new RoofProgress(line);
        if (line.Offset(atLip) is < .8 or > .9 ||
            roof.Observe(atLip,SeatMotion.Normal,0) != RoofStep.Ground ||
            roof.Observe(atLip,SeatMotion.Climbing,636) != RoofStep.Contact ||
            roof.Observe(atLip,SeatMotion.Climbing,2466) != RoofStep.Up ||
            roof.Observe(atLip,SeatMotion.Normal,2520) != RoofStep.Lip ||
            roof.Observe(atLip,SeatMotion.Climbing,2650) != RoofStep.Up ||
            roof.Observe(atLip,SeatMotion.Climbing,9300) != RoofStep.Up ||
            roof.Observe(atLip,SeatMotion.Normal,9500) != RoofStep.Lip ||
            roof.Observe(atLip,SeatMotion.Normal,9820) != RoofStep.Landed ||
            roof.Observe(atLip,SeatMotion.Normal,12330) != RoofStep.Ground ||
            roof.Observe(atLip,SeatMotion.Normal,15820) != RoofStep.Blocked)
            throw new InvalidDataException("攀爬或翻上屋面沿用了地面时间");
        roof = new RoofProgress(line);
        if (roof.Observe(atLip,SeatMotion.Climbing,0) != RoofStep.Contact ||
            roof.Observe(atLip,SeatMotion.Climbing,9000) != RoofStep.Blocked ||
            roof.Observe(new(2681,9445),SeatMotion.Normal,9100) != RoofStep.Unsafe)
            throw new InvalidDataException("屋脊脱困或安全边界错误");
        var off = new WorldPoint(2680,9440.9);
        var watch = new LineReturnWatch();
        if (watch.Expired(line,off,0) || watch.Expired(line,off,1000) ||
            watch.Expired(line,atLip,2000) || watch.Expired(line,off,3000) ||
            watch.Expired(line,off,4000) || watch.Expired(line,off,5000) ||
            watch.Expired(line,off,6000) || watch.Expired(line,off,7000) ||
            watch.Expired(line,off,7999) || !watch.Expired(line,off,8000) ||
            watch.Expired(line,off,9900) || watch.Expired(line,atLip,10000))
            throw new InvalidDataException("连续偏离计时未按导航线重置");
        roof = new RoofProgress(line);
        for (int k=0;k<=5;k++)
            if (roof.Observe(off,SeatMotion.Normal,k*1000) != (k == 5 ? RoofStep.Rejoin : RoofStep.Ground))
                throw new InvalidDataException("屋脊未按连续偏离 5 秒重试");
    }

    private static void VerifyInspectionGuides(SeatWaypoint[] west, SeatWaypoint[] east,
        SeatWaypoint[] northeast, SeatWaypoint[] southwest)
    {
        if (!InsideIcePlatform(new(2693.3,9388.5)) || InsideIcePlatform(new(2693.5,9391.5)) ||
            InsideIcePlatform(new(2686.3,9395.5)))
            throw new InvalidDataException("冰台内外判定错误");
        if (RoofEntryHeading(new(2683.1,9442.4)) != 40 ||
            RoofEntryHeading(new(2683.5,9442.5)) != 40 ||
            RoofEntryHeading(new(2686.5,9442.5)) is < 18 or > 22)
            throw new InvalidDataException("屋面起跳方向未跟随入场位置");
        if (!RailCourseClear(new(2661.3,9419),new(2662.1,9417.4),130) ||
            !RailCourseClear(new(2662,9418),new(2662.4,9416.3),110) ||
            !RailCourseClear(new(2663.5,9419.5), new(2666,9416.6),115) ||
            RailCourseClear(new(2663.6,9418.2), new(2666,9415.1),170) ||
            RailCourseClear(new(2663.5,9420.5), new(2665.5,9419.5),155) ||
            RailCourseClear(new(2663.5,9419.5), new(2666,9416.6),null))
            throw new InvalidDataException("冰坡箭头与位移预判错误");
        if (!InsideRailOpening(new(2661.3,9415.9), new(2660.5,9419), 110) ||
            InsideRailOpening(new(2663.6,9419.8), new(2662.5,9420.5), 145) ||
            InsideRailOpening(new(2661.3,9415.9), new(2660.5,9419), null) ||
            InsideRailOpening(new(2661.3,9415.9), new(2660.5,9419), 145))
            throw new InvalidDataException("冰坡内侧开口与外侧木箱混淆");
        if (RailEntryTrim(new(2662.5,9419.5),110) < 15 ||
            RailEntryTrim(new(2663,9420),150) > -18 ||
            RailEntryTrim(new(2662.5,9421.5),150) > -18 ||
            RailEntryTrim(new(2662.5,9419.5),115) != 0 ||
            RailEntryTrim(new(2662.5,9419.5),125) != 0 ||
            RailEntryTrim(new(2663.5,9418.5),140) != 0)
            throw new InvalidDataException("冰坡起跳前两侧偏航未区分");
        var inspectedWest = west.ToArray();
        var inspectedEast = east.ToArray();
        ApplyInspectionGuides(inspectedWest);
        ApplyInspectionGuides(inspectedEast);
        if (inspectedWest[9] != (west[9] with { Mode = "walk" }) ||
            StairApproachAim(new(2653.5,9451.5)).Y < 9452 ||
            StairApproachAim(new(2653.9,9453)).Y > 9452.3 ||
            StairApproachAim(new(2650.7,9452.2)) != EastStairEntry ||
            inspectedEast[9] != (east[9] with { Point = EastStairEntry, Mode = "walk" }) ||
            inspectedEast[10] != (east[10] with { Point = EastStairTurn }) ||
            Math.Abs(EastStairEntry.X - EastStairTurn.X) > 1 ||
            inspectedEast[17] != (east[17] with { Point = RoofInside, Mode = "walk" }) ||
            RoofInside.X >= east[17].Point.X ||
            inspectedEast[21] != (east[21] with { Point = IceLanding }) ||
            inspectedEast[27] != (east[27] with { Point = RackRunUp }) ||
            inspectedEast[28] != (east[28] with { Point = RackPlatform }))
            throw new InvalidDataException("单人验点的内侧走位、原跳点或木架助跑点错误。");

        for (int i = 0; i < east.Length; i++)
        {
            var before = east[i];
            var after = inspectedEast[i];
            if (before.Id != after.Id || before.Type != after.Type || before.Action != after.Action ||
                before.SyncPoint != after.SyncPoint || before.Commands != after.Commands ||
                before.Point != after.Point && !Transit(before))
                throw new InvalidDataException("单人验点覆盖了原动作、发车同步点或盗罐目标。");
        }

        using (var surface = new Mat(1080,1920,MatType.CV_8UC3, new Scalar(170,140,110)))
        {
            if (!SnowUnderRack(surface)) throw new InvalidDataException("未识别架下积雪");
            using var patch = new Mat(surface, new Rect(610,751,235,191));
            patch.SetTo(new Scalar(54,46,62));
            if (SnowUnderRack(surface)) throw new InvalidDataException("单侧积雪误判为掉层");
        }
        var preview = new RouteProjection(inspectedEast,1,false);
        preview.Advance(18);
        if (preview.ActiveSegment is not { } roofLine || roofLine.Start != RoofDeck || roofLine.End != RoofInside)
            throw new InvalidDataException("屋面执行与导航线不一致");
        VerifyRoofProgress(roofLine);
        if (!preview.Has(GameWindow.NavigationOverlay.Mark.Turn) ||
            !preview.Has(GameWindow.NavigationOverlay.Mark.Strategy) ||
            !preview.Has(GameWindow.NavigationOverlay.Mark.Pickup))
            throw new InvalidDataException("08 线缺少转向、策略或终点标记");
        if (!RackStageArrived(new(2690.2,9326.8), RackCrate, 1.23, true) ||
            !RackStageArrived(new(2690.2,9325.3), RackCrate, 1.13, true) ||
            RackStageArrived(new(2690.2,9327.5), RackCrate, 1.9, true) ||
            RackStageArrived(new(2688.5,9326.5), RackCrate, .65, true))
            throw new InvalidDataException("第一跳收步时机错误");
        // A3 20:32:55–57. The middle sample used to brake; the last
        // sample models a missed frame and must still allow the board jump.
        if (PlanRackEntry(new(2692.5,9325.5),25) != RackEntry.Approach ||
            PlanRackEntry(new(2691.7,9325.2),25) != RackEntry.Jump ||
            PlanRackEntry(new(2690.5,9324.5),25) != RackEntry.Jump ||
            PlanRackEntry(new(2691.7,9326.8),345) != RackEntry.Realign ||
            PlanRackEntry(new(2690.5,9327.5),340) != RackEntry.Stop ||
            PlanRackEntry(new(2690.2,9323.7),0) != RackEntry.Stop ||
            PlanRackEntry(new(2691.7,9325.2),null) != RackEntry.Realign ||
            PlanRackEntry(new(2691.7,9325.8),40) != RackEntry.Realign ||
            PlanRackEntry(new(2689.4,9325.5),0) != RackEntry.Stop ||
            !RackStageArrived(new(2690.2,9324.5),RackCrate,1.5,true) ||
            RackStageArrived(new(2690.2,9324.5),RackCrate,1.5,false) ||
            RackStageArrived(new(2690.2,9323.7),RackCrate,2.1,true) ||
            !RackJumpDue(new(2689.4,9324.5),RackPlatform,0))
            throw new InvalidDataException("08 木架右侧木板与左侧缝隙判定错误");
        var ownRack = east.ToArray();
        ownRack[28] = ownRack[28] with { Commands = [new("wait", A: 500)] };
        ApplyInspectionGuides(ownRack);
        if (ownRack[27] != east[27] || ownRack[28].Point != east[28].Point ||
            !InsideRackDoor(new(2681.6,9329.1)) || !InsideRackDoor(new(2682.5,9328.5)) ||
            InsideRackDoor(new(2684,9329.1)) || InsideRackDoor(new(2682.5,9326.5)) ||
            RackJumpDue(new(2691.7,9326.8),RackCrate,345) ||
            !RackJumpDue(new(2691.7,9326.0),RackCrate,5) ||
            !RackJumpDue(new(2692.1, 9326.1), RackCrate, 0) ||
            RackJumpDue(new(2693.7, 9326.2), RackCrate, 0) ||
            RackJumpDue(new(2692.1, 9326.1), RackCrate, 90) ||
            RackJumpDue(new(2692.1, 9324.5), RackCrate, 0) ||
            RackJumpDue(new(2689.5, 9326.5), RackPlatform, 355) ||
            RackJumpDue(new(2689.5, 9326.5), RackPlatform, 0) ||
            !RackJumpDue(new(2689.5, 9326.5), RackPlatform, 20) ||
            !RackJumpDue(new(2689.5, 9326.5), RackPlatform, 35) ||
            !RackJumpDue(new(2689.4, 9326.0), RackPlatform, 10) ||
            RackSafe(new(2685.9, 9326.1)) || RackSafe(new(2687.5, 9324.5)) ||
            !RackSafe(new(2685.3,9324.5)) ||
            RackStageArrived(new(2689.5, 9324.5), RackPlatform, 3.1, true) ||
            RackStageArrived(new(2686.5, 9325.8), RackPlatform, .2, false) ||
            !RackStageArrived(new(2686.5, 9325.8), RackPlatform, .2, true) ||
            InspectionIceAim(new(2687.8, 9396.4)).X >= 2687.8 ||
            InspectionIceAim(IceBend).X <= IceBend.X)
            throw new InvalidDataException("单人验点误用了夹缝位置、未起跳或冰崖外侧走位。");

        var input = SeatRoute.Compile("keydown(w),j,wait(0.5),keyup(w),attack(0.2),click(left),e(hold),keypress(q),keypress(f),keypress(2),moveby(1200,0),dash", "万叶");
        if (SafeShieldSite(30, RackPlatform) ||
            !SafeShieldSite(10, EastStairTurn) || !SafeShieldSite(11, EastStairTurn) || !SafeShieldSite(10, new(2665,9453)) || !SafeShieldSite(6, GateGround) || SafeShieldSite(6, new(2721,9485)) || inspectedEast[6].Point != DoorCenter ||
            PotLane.Find(11, new WorldPoint(2648.26,9458), new WorldPoint(2649.2, 9440.04)) == null ||
            EastStairTurn.Y is < 9449 or > 9450 || EastStairEntry.Y > 9450 || EastStairEntry.DistanceTo(EastStairTurn) >= 1 || RoofDeck.X is < 2683 or > 2687 ||
            !SnowDropClear(SnowGlideAim) || !SnowDropClear(new(3029, 9386)) || SnowDropClear(new(3028, 9384)) ||
            SnowDropClear(new(3028.2, 9377.1)) || SnowDropClear(new(3032, 9386)) ||
            CooldownGlyphs.Read(new byte[616]) != null || !WestDescent(inspectedWest) || WestDescent(inspectedEast) ||
            inspectedWest[7].Point != WestApproach || inspectedWest[8].Point != WestFace ||
            inspectedEast[15].Point != RoofFlight || inspectedEast[16].Point != RoofDeck ||
            !InspectionCommands(input).SequenceEqual(input.Take(4).Append(input[^1])) ||
            !InspectionCommands(input, roleStrategy: true).SequenceEqual(input.Where(command => command.Name == "wait")) ||
            InspectionCommands(SeatRoute.Compile(west[4].Strategy!, "万叶"), roleStrategy: true)
                .Any(command => command.Name != "wait") ||
            !UsesPotLift("万叶", west[4], west[4].Commands) ||
            !northeast.Any(n => n.Action == "stop_flying") || !southwest.Any(n => n.Action == "stop_flying"))
            throw new InvalidDataException("保罐验点未保留移动且隔离攻击、技能、换人和拾取。");
        Console.WriteLine("Solo pot corridors, two-stage rack jump and noncombat inspection filters passed.");
    }

    private static void VerifyDrags(IEnumerable<SeatTeleportPoint> destinations)
    {
        OcrWord left = new("蒙", 1332, 127, 25, 26), right = new("德", 1362, 128, 25, 26);
        if (SeatTeleport.RegionText([right, left], "蒙德") != new Point(1359, 140) ||
            SeatTeleport.RegionText([left, right with { X = 1630 }], "蒙德") != null ||
            SeatTeleport.RegionText([left, right with { Y = 240 }], "蒙德") != null ||
            SeatTeleport.RegionText([left, right, new("蒙德", 1630, 230, 54, 26)], "蒙德") != null ||
            SeatTeleport.RegionText([left, right, new("城", 1391, 126, 25, 26)], "蒙德") != null)
            throw new InvalidDataException("区域菜单拆字、跨格或歧义检测错误。");

        static MapTransform Fit(WorldPoint center, int y)
        {
            var image = SeatMapFeatures.ImagePoint(center, 256);
            double scale = 0.25 / SeatMapDrag.PixelsPerUnit(y);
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
            foreach (double gain in new[] { 1.0, 0.92, 1.25 })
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
                    double pixels = SeatMapDrag.PixelsPerUnit(slider);
                    if (Math.Abs(move.X * gain) > Math.Abs(dest.X - position.X) * pixels + 2 ||
                        Math.Abs(move.Y * gain) > Math.Abs(dest.Y - position.Y) * pixels + 2)
                        throw new InvalidDataException("实测拖动超出目标剩余距离。");
                    estimate.Advance(move.X, move.Y, slider);
                    double unit = gain / SeatMapDrag.PixelsPerUnit(slider);
                    position = new(position.X + move.X * unit, position.Y + move.Y * unit);
                }
                if (initial == 533)
                {
                    if (gain == 1) pans += steps;
                    else if (gain == 0.92) pansWithLoss += steps;
                    if (destination.Area == "悠悠度假村" && steps > 2)
                        throw new InvalidDataException($"纳塔远距离传送多余拖动。{plan.Travel} {gain} {steps} {dest}");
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
                    double unit = 1 / SeatMapDrag.PixelsPerUnit(y);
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
        if (SeatTeleport.SelectionZooms(538, true)[0] != 510 ||
            SeatTeleport.SelectionZooms(538, false)[0] != 538 ||
            SeatTeleport.SelectionZooms(488, true)[0] != 488 ||
            SeatTeleport.WithinLayerFocus(new(534,819)) || SeatTeleport.WithinLayerFocus(new(358,934)) ||
            !SeatTeleport.WithinLayerFocus(new(979,528)) || !SeatTeleport.WithinLayerFocus(new(826,628)))
            throw new InvalidDataException("地下图层锚点没有在选中前放大或移离边缘。");
        foreach (int zoom in new[] { 490, 510, 538 })
        foreach (int x in new[] { -310, 0, 305, 420 })
        foreach (int y in new[] { -295, 0, 230 })
        {
            var pin = new Point(960 - x, 540 - y);
            if (SeatTeleport.WithinLayerFocus(pin)) continue;
            var pan = new SeatMapDrag(origin);
            double scale = SeatMapDrag.PixelsPerUnit(zoom);
            var target = new WorldPoint(x / scale, y / scale);
            if (pan.Next(target, zoom, measured: true, centerTarget: true) is not { } shift ||
                shift == (0, 0) || !SeatTeleport.WithinLayerFocus(new(pin.X + shift.X, pin.Y + shift.Y)) ||
                pan.Next(target, zoom, measured: true) == (0, 0))
                throw new InvalidDataException("地图二次居中未移动或生成空拖动。");
        }
        var offCenter = new WorldPoint(110, 300);
        if (new SeatMapDrag(origin).Next(offCenter, 532) == null ||
            !SeatTeleport.CanSelect(Fit(origin, 532), offCenter, 532) ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(-700, 0), 532) ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(0, 550), 532) ||
            SeatTeleport.CanSelect(Fit(origin, 585), origin, 585) ||
            SeatTeleport.CanSelect(Fit(origin, 585), origin, 532))
            throw new InvalidDataException("大地图直点范围或缩放校验错误。");
        var blind = new SeatMapDrag(origin);
        double units = SeatMapDrag.PixelsPerUnit(540);
        var endpoint = new WorldPoint(-1000 / units, 600 / units);
        blind.Advance(-650, 400, 540);
        var limited = blind.LimitBlind((-350, 200), endpoint, 540);
        if (limited is not { X: >= -150 and < 0, Y: > 0 and <= 80 } ||
            blind.LimitBlind((350,-200), endpoint, 540) != null)
            throw new InvalidDataException("丢失定位时推算越过剩余预算或方向反转。");
        try
        {
            SeatTeleport.Plan(Fit(new(15000,12000), 532), new(-6000,-6000), origin, 532, allowSwitch:false);
            throw new InvalidDataException("超出拖动预算的方案不应执行。");
        }
        catch (NavigationFailure) { }
        var distant = new WorldPoint(9000, 9000);
        if (!SeatTeleport.PreferRegion(distant, origin, origin, 534, false) ||
            SeatTeleport.PreferRegion(origin, offCenter, distant, 534, false) ||
            SeatTeleport.PreferRegion(null, origin, origin, 534, false))
            throw new InvalidDataException("玩家参考位置影响了近距离直点或缺失时跳过复测。");
        var hallPlan = SeatTeleport.Plan(null, new(5390, -2430), SeatMapDrag.Regions["须弥"].Center,
            533, layered: true);
        if (hallPlan.Travel <= 545 ||
            SeatTeleport.Plan(Fit(origin, 510), origin, distant, 510, layered: true) != new SeatTeleport.MapPlan(false, 510) ||
            SeatMapDrag.InteriorScale(690, -680, false) * 680 > 621 ||
            SeatMapDrag.InteriorScale(310, 205, false) != 1)
            throw new InvalidDataException("地下传送应在远景平移后一次放大，近景可直点时保留原缩放。");
        if (SeatTeleport.Plan(Fit(origin, 532), offCenter, distant, 532) != new SeatTeleport.MapPlan(false, 532) ||
            SeatTeleport.Plan(Fit(origin, 490), new(-440, 0), distant, 490) != new SeatTeleport.MapPlan(false, 532, Zooms: 1) ||
            SeatTeleport.Plan(Fit(origin, 585), origin, distant, 585) != new SeatTeleport.MapPlan(false, 532, Zooms: 1) ||
            !SeatTeleport.Plan(Fit(origin, 532), distant, distant, 532).SwitchRegion ||
            !SeatTeleport.Plan(null, origin, distant, 532).SwitchRegion ||
            SeatTeleport.CanSelect(Fit(origin, 532), new(930, 240), 532) ||
            !SeatTeleport.CanSelect(Fit(origin, 532), new(930, -240), 532))
            throw new InvalidDataException("直点、缩放、遮挡或切区策略错误。");
        // A2 had an unlocked Mondstadt canvas but no Snezhnaya menu entry.
        var current = Fit(new(-1121.13, 2190.88), 540);
        var north = new WorldPoint(2762.28, 9454.61);
        var regionCenter = SeatMapDrag.Regions["至冬"].Center;
        if (!SeatTeleport.Plan(current, north, regionCenter, 540).SwitchRegion ||
            SeatTeleport.Plan(current, north, regionCenter, 540, allowSwitch: false).SwitchRegion)
            throw new InvalidDataException("区域入口缺失后重复请求同一区域。");
        try
        {
            SeatTeleport.Plan(null, north, regionCenter, 540, allowSwitch: false);
            throw new InvalidDataException("没有当前位置时允许推算区域起点。");
        }
        catch (NavigationFailure) { }
        // A 540 slider reading and a four-gesture approach from the east.
        var travel = new SeatMapDrag(origin);
        if (travel.Expected(370, 0, 533) != (289, 0) || travel.Expected(370, 0, 590) != (307, 0))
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
        // A delayed gesture moved far past the target. Require a second stable
        // measure and reject an impossible jump despite matching scale.
        var overshoot = new SeatMapDrag(origin);
        var expected = new WorldPoint(850 / scale540, 0);
        var actualOvershoot = new WorldPoint(1650 / scale540, 0);
        overshoot.Advance(850, 0, 540);
        if (overshoot.Observe(Fit(actualOvershoot, 540), 540, expected) ||
            overshoot.ConfirmReacquisition(Fit(actualOvershoot, 540), Fit(distant, 540), 540) ||
            overshoot.ConfirmReacquisition(Fit(distant, 540), Fit(distant, 540), 540) ||
            !overshoot.ConfirmReacquisition(Fit(actualOvershoot, 540), Fit(actualOvershoot, 540), 540) ||
            Math.Abs(overshoot.Center.X - actualOvershoot.X) > 0.01 ||
            overshoot.Next(expected, 540, measured: true) is not { X: < 0 })
            throw new InvalidDataException("过拖后未能安全复核地图中心并反向纠偏。");
        foreach (int width in new[] { 1280, 1920, 2560, 3840, 5760 })
            foreach (int x in new[] { 0, 1, width / 2, width - 1 })
                if (GameWindow.AbsoluteCoordinate(x - 1920, -1920, width) * width / 65536 != x)
                    throw new InvalidDataException("多屏拖动坐标错误。");
        var stalled = new SeatMapDrag(origin);
        if (count != 10 || longest < 3 || stalled.Observe(Fit(distant, 585), 585, origin) ||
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

    private static void VerifyTransitionWaits()
    {
        MapZoom.Verify();
        SeatMapDrag.VerifyFeedback();
        SeatTeleport.VerifyPanelRegistration();
        SeatTeleport.VerifyPlan();
        SeatTeleport.VerifyConfirmation();
        SeatTeleport.VerifyOpenAndArea();
        SeatTeleport.VerifyLocate();
        SeatTeleport.VerifyTransition();
        TimeSpan response = TimeSpan.FromSeconds(6);
        TimeSpan before = TimeSpan.FromSeconds(2);
        using var terrain = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(23));
        using var changedTerrain = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(96));
        using var snapshot = MapStability.Snapshot(terrain);
        using var stable = new MapStability();
        if (stable.Observe(terrain, 533) || stable.Observe(terrain, 533) || !stable.Observe(terrain, 533) ||
            stable.TerrainChangedSince(snapshot) ||
            SeatTeleport.MapInputSettled(before, response, 533, 533, false, false) ||
            SeatTeleport.MapInputSettled(before, response, 533, null, true, false))
            throw new InvalidDataException("操作前重复收到的地图帧被误判为动作完成。");
        if (stable.Observe(changedTerrain, 533) || stable.Observe(changedTerrain, 533) ||
            !stable.Observe(changedTerrain, 533) || !stable.TerrainChangedSince(snapshot) ||
            !SeatTeleport.MapInputSettled(before, response, 533, null, true, true) ||
            !SeatTeleport.MapInputSettled(before, response, 540, 533, false, false) ||
            !MapStability.IsBlackTerrain(snapshot) ||
            !SeatTeleport.MapInputSettled(response, response, 533, null, true, false))
            throw new InvalidDataException("慢帧恢复后的实际动作、或无参照黑图继续推进校验失败。");
        stable.Reset();
        if (stable.Observe(changedTerrain, 533)) throw new InvalidDataException("缺帧后仍沿用旧地图稳态。");

        var sameAnchor = new WorldPoint(10, 20);
        var arrival = new TeleportArrival(sameAnchor, sameAnchor);
        if (arrival.Observe(false, sameAnchor, 0) || arrival.Observe(false, sameAnchor, 80) ||
            arrival.Observe(true, null, 100) || arrival.PollMs is < 250 or > 350 ||
            arrival.Observe(true, null, 380) || arrival.PollMs != 200 ||
            arrival.Observe(false, sameAnchor, 580) || arrival.PollMs != 80 || arrival.Observe(false, null, 660) ||
            arrival.Observe(false, sameAnchor, 860) || !arrival.Observe(false, sameAnchor, 940))
            throw new InvalidDataException("同锚点传送必须见到读条，并在丢帧后重新验证两帧坐标。");
        var flash = new TeleportArrival(sameAnchor, sameAnchor);
        if (flash.Observe(true, null, 0) || flash.Observe(true, null, 199) ||
            flash.Observe(false, sameAnchor, 280) || flash.Observe(false, sameAnchor, 360))
            throw new InvalidDataException("短暂灰幕被误认为同锚点传送。");
        var fade = new TeleportArrival(sameAnchor, null);
        fade.Observe(true, null, 0);
        fade.Observe(true, null, 280);
        fade.CaptureGap(500);
        if (fade.Observe(false, sameAnchor, 700) || !fade.Observe(false, sameAnchor, 780))
            throw new InvalidDataException("读条结束到 HUD 恢复之间的短暂淡出丢失了已核实的读条。");
        fade.CaptureGap(3000);
        if (fade.Observe(false, sameAnchor, 3200) || fade.Observe(false, sameAnchor, 3280))
            throw new InvalidDataException("画面长时间中断后沿用了旧读条。");
        var interrupted = new TeleportArrival(sameAnchor, null);
        interrupted.Observe(true, null, 0);
        interrupted.Observe(true, null, 200);
        interrupted.Interrupt();
        if (interrupted.Observe(false, sameAnchor, 400) || interrupted.Observe(false, sameAnchor, 480))
            throw new InvalidDataException("加载中断后沿用了旧读条或缺失的开图坐标。");
        var fast = new TeleportArrival(sameAnchor, sameAnchor, transitionObserved: true);
        if (fast.Observe(false, sameAnchor, 100) || fast.Observe(false, sameAnchor, 300) ||
            fast.Observe(false, new(300, 300), 1200) || fast.Observe(false, sameAnchor, 1300) ||
            !fast.Observe(false, sameAnchor, 1500))
            throw new InvalidDataException("同锚点快速传送应在过渡和落点连续确认后恢复。");
        var closed = new TeleportArrival(sameAnchor, sameAnchor);
        if (closed.Observe(false, sameAnchor, 0) || closed.Observe(false, sameAnchor, 80) ||
            closed.UnconfirmedWorld(true, 0) || closed.UnconfirmedWorld(true, 3000) ||
            closed.UnconfirmedWorld(true, 3499) || !closed.UnconfirmedWorld(true, 3500) ||
            closed.UnconfirmedReason != "tp-no-transition" || closed.UnconfirmedWorld(false, 12000) || closed.UnconfirmedWorld(true, 30000))
            throw new InvalidDataException("关闭地图未传送时，未能按连续主界面限制等待。");
        var other = new TeleportArrival(sameAnchor, new(500, 500));
        if (other.Observe(false, sameAnchor, 0) || !other.Observe(false, sameAnchor, 80))
            throw new InvalidDataException("跨区快速传送丢失读条时未能用实际位移确认。");
        var wrong = new TeleportArrival(sameAnchor, null);
        if (wrong.Observe(true, null, 0) || wrong.Observe(true, null, 200) || wrong.UnconfirmedWorld(false, 35000) ||
            wrong.UnconfirmedWorld(true, 40000) || wrong.Observe(false, new(300, 300), 40000) ||
            wrong.UnconfirmedWorld(true, 44000) || wrong.UnconfirmedWorld(true, 47000) ||
            !wrong.UnconfirmedWorld(true, 48000) || wrong.UnconfirmedReason != "tp-target-unseen")
            throw new InvalidDataException("读条时间被错误计入落点核验或错误落点被放行。");
        if (!NavigationFailure.CanRetryAfterRevival(new InvalidOperationException("节点", NavigationFailure.AfterRevival())) ||
            NavigationFailure.CanRetryAfterRevival(new InvalidOperationException("节点", new NavigationFailure("落点超时"))) ||
            NavigationFailure.CanRetryAfterRevival(new InvalidOperationException()))
            throw new InvalidDataException("仅本次明确复苏可以请求重新执行路线。");
        Console.WriteLine("Map transitions, stale input frames, black terrain and post-teleport arrival verification passed.");
    }

    private static void VerifySoloMovementProgress()
    {
        VerifyDynamicBraking();
        var lip = new SoloMovementProgress();
        lip.NeedsRecovery(3.5, 0, false);
        for (int tick = 1; tick <= 8; tick++)
        {
            lip.Held((tick - 1) * 500);
            if (lip.NeedsRecovery(3.5, tick * 500, true, plannedClimb: tick <= 7))
                throw new InvalidDataException("07 攀爬结束时沿用了垂直移动的停滞时间。");
        }
        var vertical = new SoloMovementProgress();
        vertical.NeedsRecovery(3.3, 0, false);
        for (int tick = 0; tick < 18; tick++)
        {
            vertical.Held(500 * tick);
            if (vertical.NeedsRecovery(3.3, 500 * (tick + 1), true, plannedClimb: true) != (tick == 17))
                throw new InvalidDataException("主动攀墙的重试时间未与地面移动分开。");
        }
        var progress = new SoloMovementProgress();
        long now = 0;

        bool Observe(double distance = 20, long elapsed = 500, bool moving = true)
        {
            progress.Held(now);
            now += elapsed;
            return progress.NeedsRecovery(distance, now, moving);
        }

        if (progress.NeedsRecovery(21, now, false)) throw new InvalidDataException("盗罐移动基准被判定为卡住。");
        for (int sample = 0; sample < 4; sample++)
            if (Observe(21)) throw new InvalidDataException("盗罐短暂卡住触发了重新定位。");
        if (Observe(21, moving: false) || Observe(21, elapsed: 10000) ||
            progress.NeedsRecovery(21, now += 10000, false))
            throw new InvalidDataException("停止移动或定位中断被计入盗罐卡住时间。");
        if (Observe()) throw new InvalidDataException("盗罐接近目标时触发了重新定位。");
        for (int sample = 0; sample < 4; sample++)
            if (Observe()) throw new InvalidDataException("盗罐移动取得进展后未清空累计卡住时间。");
        if (!Observe() || progress.Retries != 1) throw new InvalidDataException("盗罐首次重新定位未按时触发。");

        for (int attempt = 2; attempt <= 3; attempt++)
        {
            if (progress.NeedsRecovery(20, now, false)) throw new InvalidDataException("重新定位未建立新的进度基准。");
            for (int sample = 0; sample < 11; sample++)
                if (Observe()) throw new InvalidDataException("盗罐重新定位后未等待满六秒就再次判定卡住。");
            if (!Observe() || progress.Retries != attempt)
                throw new InvalidDataException("盗罐未在同一节点累计重试次数以终止第三次恢复。");
        }
        if (progress.NeedsRecovery(14, now + 100, false) || progress.Retries != 0)
            throw new InvalidDataException("越过前一处障碍后沿用了之前的重试次数。");
        if (new SoloMovementProgress().Retries != 0) throw new InvalidDataException("盗罐新节点沿用了上个节点的重试次数。");
        Console.WriteLine("Solo movement pauses, progress and per-waypoint retry accounting passed.");
    }

    private static void VerifyWeatherMinimap(string bundled)
    {
        var path = Path.Combine(bundled, "Assets/Map/Teyvat", PotMinimapPatch.FileName);
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        using var index = archive.GetEntry(PotMinimapPatch.IndexName)!.Open();
        var patches = System.Text.Json.JsonSerializer.Deserialize<PotMinimapPatch[]>(index)!;
        using var maps = new PotMinimapWeather(bundled);
        var snow = new WorldPoint(2776, 9427);
        using var baseFrame = Frame("City_6104", snow, 0.55);
        using var weather = Frame("City_6104", snow, 0.55, weatherEffect: true);
        using var floor = Frame("LayeredMap_39_-1", snow, 0.70, weatherEffect: true);
        using var blank = new Mat(240, 320, MatType.CV_8UC3, Scalar.All(190));
        var previous = new WorldPoint(snow.X + 7, snow.Y - 8);
        if (maps.Observe(baseFrame, previous, 0.55, 0, 18, 0) != null ||
            maps.Observe(weather, previous, 0.55, 0, 18, 90) != null ||
            !Fits(maps.Observe(weather, previous, 0.55, 0, 18, 190), snow) ||
            maps.Find(weather, new WorldPoint(snow.X + 42, snow.Y), [0.55], 0, 12) != null ||
            maps.Find(blank, snow, [0.55], 0, 18) != null)
            throw new InvalidDataException("天气定位双帧、亮度补偿或安全移动范围异常。");
        if (maps.Observe(floor, previous, 0.70, 0, 18, 380) != null ||
            !Fits(maps.Observe(floor, previous, 0.70, 0, 18, 570), snow, "LayeredMap_39_-1"))
            throw new InvalidDataException("盗罐分层缩放定位异常。");
        maps.Interrupt();
        var outside = new WorldPoint(2798, 9460);
        using var street = Frame("MapBack_07", outside, 5.0 / 3);
        if (maps.Observe(street, new(2791, 9457), 0.55, 0, 28, 250) != null ||
            !Fits(maps.Observe(street, new(2791, 9457), 0.55, 0, 28, 500), outside, "MapBack_07") ||
            !maps.Plausible(street, outside, 5.0 / 3, 0))
            throw new InvalidDataException("城外地图切换未获得连续可信坐标。");
        var edge = new WorldPoint(3049, 9372);
        using var boundary = Frame("MapBack_07", edge, 5.0 / 3);
        if (!Fits(maps.Find(boundary, new(3045, 9371), [5.0 / 3], 0, 12), edge, "MapBack_07") ||
            maps.Find(blank, edge, [5.0 / 3], 0, 28) != null)
            throw new InvalidDataException("城西南地图边界定位异常。");
        using var crossing = new PotMinimapWeather(bundled);
        var cityPoint = new WorldPoint(2730, 9487);
        var streetPoint = new WorldPoint(2731, 9487);
        using var cityCrossing = Frame("City_6104", cityPoint, 0.55);
        using var streetCrossing = Frame("MapBack_07", streetPoint, 0.55);
        if (crossing.Observe(cityCrossing, cityPoint, 0.55, 0, 12, 0) != null ||
            !Fits(crossing.Observe(cityCrossing, cityPoint, 0.55, 0, 12, 190), cityPoint, "City_6104") ||
            !Fits(crossing.Observe(streetCrossing, cityPoint, 0.55, 0, 12, 280), streetPoint, "MapBack_07") ||
            !Fits(crossing.Observe(cityCrossing, streetPoint, 0.55, 0, 12, 370), cityPoint, "City_6104"))
            throw new InvalidDataException("同一地表的城市和城外地图交替时丢失了连续定位。");
        // Change only the texture below a fixed, topmost avatar marker.
        var zoomRetry = new SeatRetry();
        using var changing = new PotMinimapWeather(bundled);
        double[] zooms = [.55, .60, .66, .70, .70];
        for (int i = 0; i < zooms.Length; i++)
        {
            using var zoom = Frame("City_6104", snow, zooms[i]);
            Cv2.FillPoly(zoom, new[] { new Point[] { new(179,125), new(159,135), new(163,125), new(159,115) } },
                new Scalar(250,220,25));
            var hit = maps.Find(zoom, previous, [zooms[i]], 0, 18);
            var tracked = changing.Observe(zoom, previous, .55, 0, 18, i * 210);
            if (tracked != null && !Fits(tracked, snow))
                throw new InvalidDataException("缩放过程中出现错误坐标。");
            if (!Fits(hit, snow) || SeatArrow.Heading(zoom) is not double arrow ||
                Math.Abs(SeatVision.AngleDifference(arrow,0)) > 5 ||
                zoomRetry.Confirm(hit!.Value.Point, arrow, i*120, hit.Value.Scale) != (i == zooms.Length-1))
                throw new InvalidDataException($"地图缩放与顶层箭头未独立复核 {i}");
        }
        using var finalZoom = Frame("City_6104", snow, .70);
        bool restored = false;
        for (int i = 5; i <= 14 && !restored; i++)
        {
            var fix = changing.Observe(finalZoom, previous, .55, 0, 18, i * 210);
            if (fix != null && !Fits(fix, snow)) throw new InvalidDataException("缩放后错误定位。");
            restored = fix != null;
        }
        if (!restored) throw new InvalidDataException("未知缩放比例未能重新定位。");
        if (!ZoomChanged(.55, .60) || !ZoomChanged(.60,.55) || ZoomChanged(.55,.56))
            throw new InvalidDataException("缩放动画与普通比例抖动未区分。");
        Console.WriteLine("Zoom under a fixed topmost marker: stable heading, reacquired at final scale.");
        // Simulate three moving co-op badges. Fully hidden arrow frames
        // must yield no heading. Map fixes remain independent of the centre.
        int locations = 0, headings = 0, rejected = 0;
        var center = new Point(SeatVision.MiniMap.X + SeatVision.MiniMap.Width / 2,
                               SeatVision.MiniMap.Y + SeatVision.MiniMap.Height / 2);
        for (int step = 0; step < 48; step++)
        {
            using var scene = cityCrossing.Clone();
            var angle = step * 15;
            var (sn, cs) = Math.SinCos(angle * Math.PI / 180);
            Point Tip(double x, double y) => new(center.X + (int)Math.Round(x * cs - y * sn),
                center.Y + (int)Math.Round(x * sn + y * cs));
            Cv2.FillPoly(scene, new[] { new[] { Tip(11,0), Tip(-8,8), Tip(-5,0), Tip(-8,-8) } },
                new Scalar(255, 225, 25));
            for (int j = 0; j < 3; ++j)
            {
                double phase = (step + j * 16) * Math.Tau / 48;
                int radius = j == 0 && step >= 24 ? (step - 24) * 2 - 24 : 29 + j * 17;
                var at = new Point(center.X + (int)Math.Round(radius * Math.Cos(phase)),
                    center.Y + (int)Math.Round(radius * Math.Sin(phase)));
                Cv2.Circle(scene, at, 11, new Scalar(62, 226, 48), -1);
                Cv2.PutText(scene, $"{j + 2}P", new Point(at.X - 8, at.Y + 4),
                    HersheyFonts.HersheySimplex, .4, Scalar.White, 1);
            }
            var fix = maps.Find(scene, cityPoint, [0.55], 0, 12);
            if (fix != null && !Fits(fix, cityPoint)) throw new InvalidDataException("队友标记造成地图误定位");
            if (fix != null) ++locations;
            if (SeatArrow.Heading(scene) is double h)
            {
                if (Math.Abs(SeatVision.AngleDifference(angle, h)) > 15 || step == 36)
                    throw new InvalidDataException("队友标记被误读为玩家方向");
                ++headings;
            }
            else if (step >= 24) ++rejected;
        }
        Console.WriteLine($"Moving 2P/3P/4P overlays: map {locations}/48, heading {headings}/48, rejected while crossing {rejected}/24.");
        if (locations < 44 || headings < 22 || rejected < 1)
            throw new InvalidDataException("队友标记遮挡回归失败");
        var random = new Random(4050);
        int accepted = 0;
        var veil = new Scalar(226, 204, 177);
        using var fog = new Mat(baseFrame.Rows, 1, baseFrame.Type(), veil);
        for (int i = 0; i < 40; i++)
        {
            using var sample = baseFrame.Clone();
            double strength = 1 - Math.Abs(i - 20) / 20.0;
            double phase = random.NextDouble() * Math.Tau;
            for (int x = 0; x < sample.Width; x++)
            {
                using var column = sample.Col(x);
                double alpha = strength * (0.74 + 0.25 * Math.Cos(phase + x * 0.032));
                Cv2.AddWeighted(column, 1 - alpha, fog, alpha, 0, column);
            }
            var result = maps.Find(sample, previous, [0.55], 0, 18);
            if (result == null) continue;
            if (!Fits(result, snow) || maps.Plausible(sample, new WorldPoint(snow.X + 6, snow.Y - 3), 0.55, 0))
                throw new InvalidDataException("雪雾遮挡导致定位漂移。");
            accepted++;
        }
        blank.SetTo(veil);
        if (accepted < 24 || maps.Observe(blank, previous, 0.55, 0, 18, 400) != null || maps.CanTryFeatures ||
            maps.Observe(baseFrame, previous, 0.55, 0, 18, 600) != null ||
            !Fits(maps.Observe(weather, previous, 0.55, 0, 18, 800), snow))
            throw new InvalidDataException("雪雾完全遮挡或消退后的双帧恢复异常。");
        Console.WriteLine($"Pot minimap layer zoom and reacquisition passed. Simulated moving veil: {accepted}/40 located within 2, no false fixes.");

        if (HasIceContours(blank) || WaterCourse.OpenWater(blank))
            throw new InvalidDataException("纯色雪雾不能作为地形证据。");
        blank.SetTo(Scalar.White);
        if (HasIceContours(blank) || WaterCourse.OpenWater(blank))
            throw new InvalidDataException("白屏不能作为地形证据。");
        int iceHits = 0;
        for (int i = 0; i < 24; i++)
        {
            using var ice = new Mat();
            baseFrame.ConvertTo(ice, -1, .15 + .025 * (i % 6), 156);
            Cv2.Add(ice, new Scalar(14, 6, 0), ice);
            for (int j = 0; j < i; j++)
            {
                int x = random.Next(95, 245), y = random.Next(50, 200);
                Cv2.Line(ice, new Point(x,y), new Point(x-8,y+4), new Scalar(238,230,221));
            }
            if (!HasIceContours(ice)) throw new InvalidDataException($"浅色轮廓漏检 {i}");
            var hit = maps.Find(ice, previous, [0.55], 0, 18);
            if (hit == null) continue;
            if (!Fits(hit, snow)) throw new InvalidDataException($"模拟冰面偏移 {i}");
            iceHits++;
        }
        Console.WriteLine($"Simulated pale terrain and streaks: {iceHits}/24 located within 2, no false fixes.");
        if (iceHits < 12) throw new InvalidDataException("浅色地形定位不足。");

        static bool Fits(PotMinimapWeather.Match? hit, WorldPoint at, string? layer = null) =>
            hit is { } fix && fix.Point.DistanceTo(at) <= 2 && (layer == null || fix.Layer == layer);

        Mat Frame(string layer, WorldPoint at, double scale, bool weatherEffect = false)
        {
            const int side = 156;
            var source = patches.Single(p => p.Layer == layer);
            using var data = new MemoryStream();
            using (var stream = archive.GetEntry(source.Image)!.Open()) stream.CopyTo(data);
            using var image = Cv2.ImDecode(data.ToArray(), ImreadModes.Grayscale);
            int width = (int)Math.Round(side * scale * source.ScaleX);
            int height = (int)Math.Round(side * scale * source.ScaleY);
            int x = (int)Math.Round((source.Left - at.X) * source.ScaleX - width / 2.0);
            int y = (int)Math.Round((source.Top - at.Y) * source.ScaleY - height / 2.0);
            using var padded = new Mat();
            Cv2.CopyMakeBorder(image, padded, 0, 0, 8, 0, BorderTypes.Replicate);
            using var patch = new Mat(padded, new Rect(x + 8, y, width, height));
            using var gray = new Mat();
            Cv2.Resize(patch, gray, new Size(side, side), interpolation: InterpolationFlags.Cubic);
            if (weatherEffect)
            {
                gray.ConvertTo(gray, -1, 0.61, 38);
                for (int row = 0; row < gray.Height; row++)
                {
                    using var line = gray.Row(row);
                    Cv2.Add(line, Scalar.All(row / 3), line);
                }
            }
            var frame = new Mat(240, 320, MatType.CV_8UC3, Scalar.Black);
            var mini = SeatVision.MiniMap;
            var rectangle = new Rect(mini.X + (mini.Width - side) / 2, mini.Y + (mini.Height - side) / 2, side, side);
            using var destination = new Mat(frame, rectangle);
            Cv2.CvtColor(gray, destination, ColorConversionCodes.GRAY2BGR);
            Cv2.Circle(destination, new Point(side / 2, side / 2), 9, new Scalar(248, 104, 20), -1);
            if (weatherEffect) Cv2.Circle(destination, new Point(45, 56), 4, Scalar.White, -1);
            return frame;
        }
    }

    private static void VerifyCommands()
    {
        var commands = SeatRoute.Compile(";万叶 keydown(E),wait(0.47),keyup(E),attack(0.2);琴 click(middle);wait(0.5)", "万叶");
        if (commands is not [{ Name: "keydown", Key: "E" }, { Name: "wait", A: 470 }, { Name: "keyup", Key: "E" },
            { Name: "attack", A: 200 }, { Name: "wait", A: 500 }])
            throw new InvalidDataException("角色动作脚本的分支选择或顺序错误。");

        foreach (var duration in new[] { "0.47", "0.8" })
        {
            var script = $"万叶 attack(0.02),keydown(E),keydown(S),wait({duration}),keyup(E),attack(0.2),keyup(S);wait(0.5)";
            var raw = SeatRoute.Compile(script, "枫原万叶");
            SeatCommand[] cycle = [new("click", "left"), new("wait", A: 200 - ScriptClickMs)];
            SeatCommand[] expected = [.. cycle, new("keydown", "E"), new("keydown", "S"),
                new("wait", A: duration == "0.47" ? 470 : 800), new("keyup", "E"),
                .. cycle, .. cycle, new("keyup", "S"), new("wait", A: 500)];
            if (!ExecutionCommands(raw).SequenceEqual(expected) ||
                !ExecutionCommands(raw[1..]).SequenceEqual(expected[2..]) ||
                ExecutionCommands(SeatRoute.Compile(script, "琴")) is not [{ Name: "wait", A: 500 }] ||
                raw[0] != new SeatCommand("attack", A: 20))
                throw new InvalidDataException("盗罐普攻节拍、万叶战技时长或角色过滤错误。");
        }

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
        var fix = new SeatRetry();
        if (fix.Confirm(new(10, 10), null, 0) || fix.Confirm(new(14, 10), null, 100) ||
            !fix.Confirm(new(14, 10), null, 200) || fix.Confirm(new(14, 10), 73, 300) ||
            fix.Confirm(new(14, 10), 285, 400) || fix.Confirm(new(14, 10), 73, 500) ||
            !fix.Confirm(new(14.1, 10), 73, 600))
            throw new InvalidDataException("定位重试未拒绝单帧坐标跳变或朝向冲突。");
        fix.Miss();
        if (fix.Confirm(new(14, 10), 73, 700) || fix.Confirm(new(14, 10), 73, 1700) ||
            fix.Confirm(new(14, 10), 359, 1800) || !fix.Confirm(new(14, 10), 2, 1900))
            throw new InvalidDataException("定位丢失后复用了旧帧或错误处理跨零朝向。");
        var lane = new PlatformLeg(new(5321.3, -2399.5), new(5319.3515625, -2330.076171875));
        if (lane.SideStep(new(5319, -2362.8), 275, SeatMotion.Normal, 0) != null ||
            lane.SideStep(new(5318.2, -2357.3), 275, SeatMotion.Normal, 700) != null ||
            lane.SideStep(new(5318.2, -2352.7), 275, SeatMotion.Normal, 1433) != "A" ||
            lane.SideStep(new(5317.4, -2347.2), 275, SeatMotion.Normal, 2139) != null ||
            lane.SideStep(new(5317.4, -2342.5), null, SeatMotion.Normal, 2867) != null ||
            lane.SideStep(new(5316.6, -2331.6), 270, SeatMotion.Normal, 4303) != null ||
            lane.SideStep(new(5316.6, -2331.6), 270, SeatMotion.Climbing, 4440) != null)
            throw new InvalidDataException("权杖厅末段未按实际横向偏移提前回到路线。");
        var otherSide = new PlatformLeg(new(0, 0), new(0, 69));
        if (otherSide.SideStep(new(2, 23), 270, SeatMotion.Normal, 0) != null ||
            otherSide.SideStep(new(2, 24), 270, SeatMotion.Normal, 50) != null ||
            otherSide.SideStep(new(2, 25), 270, SeatMotion.Normal, 100) != "D" ||
            otherSide.SideStep(new(2, 37), 225, SeatMotion.Normal, 1300) != null ||
            otherSide.SideStep(new(-2, 38), 270, SeatMotion.Normal, 1440) != null ||
            otherSide.SideStep(new(2, 39), 270, SeatMotion.Normal, 1550) != null)
            throw new InvalidDataException("平台横移方向、瞬时抖动或换侧确认异常。");
        if (MeasuredAxis(new(0, 0), new(0, 3), 270, -90, 15) != 360 ||
            MeasuredAxis(new(0, 0), new(0, 3), 170, -90, 15) != 15 ||
            MeasuredAxis(new(0, 0), new(0, 1), 270, -90, 15) != 15)
            throw new InvalidDataException("短线组合键方向推算与位移不符。");
        var rail = PotLane.Find(8, new(2666.6, 9454.2), new(2665.95, 9440.75));
        var pillar = PotLane.Find(27, new(2694.07, 9368.52), new(2699.66, 9327.01));
        if (rail == null || pillar == null ||
            PotLane.Find(8, new(2662, 9454), new(2665.95, 9440.75)) != null ||
            PotLane.Find(8, new(2666.6, 9454.2), new(2668, 9440.75)) != null ||
            rail.Aim(new(2662.4, 9447.5), out bool offRail).X <= 2663 || !offRail ||
            pillar.Aim(new(2689.5, 9365.5), out bool offPillar).X <= 2692 || !offPillar ||
            rail.Aim(new(2664.5, 9447.5), out bool spurious).Y >= 9447.5 || spurious ||
            rail.Aim(new(2665, 9441), out _) != new WorldPoint(2665.95, 9440.75))
            throw new InvalidDataException("城东通行线偏离、终点或路线边界判定异常。");
        WorldPoint doorIn = new(2966.94, 9402.73), doorOut = new(2972.59, 9400.14);
        if (!DoorJumpAligned(doorIn, doorOut, new(2969, 9400), 190) ||
            DoorJumpAligned(doorIn, doorOut, new(2969, 9400), 95) ||
            DoorJumpAligned(doorIn, doorOut, doorIn, null))
            throw new InvalidDataException("门口起跳方向与实际移动方向不符。");
        var walkway = new PlatformLeg(new(0, 0), new(0, 30));
        if (walkway.CorridorHeading(new(1.8, 10)) <= -90 || walkway.CorridorHeading(new(-1.8, 10)) >= -90)
            throw new InvalidDataException("平台横向修正方向错误。");
        WorldPoint hallGoal = new(5346.17, -2400.41);
        if (!TryPlatformAxis(new(5348.6, -2419), new(5347.1, -2419), hallGoal, 0) ||
            TryPlatformAxis(new(5348.6, -2419), new(5348.6, -2417.4), hallGoal, 275) ||
            TryPlatformAxis(new(5348.6, -2419), new(5347.1, -2419), hallGoal, 95))
            throw new InvalidDataException("落地首段偏航或箭头冲突判定不正确。");
        var edge = new PlatformLeg(new(5349.4, -2420.6), new(5346.1669921875, -2400.4140625));
        if (!edge.OnPlatform(new(5347.1, -2418.2), 280, SeatMotion.Normal) ||
            !edge.OnPlatform(new(5347.8, -2415.1), 265, SeatMotion.Normal) ||
            !edge.OnPlatform(new(5348.6, -2411.2), 250, SeatMotion.Normal) ||
            edge.OnPlatform(new(5350.2, -2408.1), 240, SeatMotion.Normal))
            throw new InvalidDataException("权杖厅落地后持续偏航未在跌落前停止。");
        var wall = new PlatformLeg(new(5345.5, -2399.5), new(5319.0, -2399.7));
        if (!wall.OnPlatform(new(5341.6, -2399.5), 0, SeatMotion.Climbing) ||
            wall.OnPlatform(new(5341.6, -2399.5), 0, SeatMotion.Climbing))
            throw new InvalidDataException("权杖厅平台持续攀墙时未停止。");
        var safe = new PlatformLeg(new(5349.4, -2420.6), new(5346.1669921875, -2400.4140625));
        if (!safe.OnPlatform(new(5348.6, -2415.1), 280, SeatMotion.Normal) ||
            !safe.OnPlatform(new(5347.8, -2409.0), null, SeatMotion.Normal) ||
            !safe.OnPlatform(new(5346.8, -2402.0), 275, SeatMotion.Normal))
            throw new InvalidDataException("权杖厅正常通过平台被误拦截。");
        using var marker = new Mat(160, 205, MatType.CV_8UC3, Scalar.Black);
        if (SeatArrow.Heading(marker) != null)
            throw new InvalidDataException("空白小地图被误认为角色箭头。");
        for (int direction = 0; direction < 360; direction += 15)
        {
            marker.SetTo(Scalar.Black);
            var (sin, cos) = Math.SinCos(direction * Math.PI / 180);
            Point Vertex(double u, double v) => new((int)Math.Round(167.5 + u * cos - v * sin),
                (int)Math.Round(124.5 + u * sin + v * cos));
            Point[] polygon = [Vertex(11, 0), Vertex(-9, 10), Vertex(-5, 0), Vertex(-9, -10)];
            Cv2.FillPoly(marker, new[] { polygon }, new Scalar(250, 220, 25));
            if (SeatArrow.Heading(marker) is not double measured ||
                Math.Abs(SeatVision.AngleDifference(direction, measured)) > 5)
                throw new InvalidDataException($"小地图角色箭头方向错误 {direction}°。");
        }
        var start = new WorldPoint(-3393.31, -3555.81);
        var end = new WorldPoint(-3391.99, -3550.19);
        var diff = SeatVision.AngleDifference(TargetHeading(start, end), 173);
        if (DirectionKeys(diff) != ("D", null) || DirectionKeys(-90) != ("A", null) ||
            DirectionKeys(-180) != ("S", null) || DirectionKeys(-45) != ("W", "A"))
            throw new InvalidDataException("镜头固定时的相对移动方向错误。");
        if (TravelDirection(-114, 8, 3, -90) != -90 || TravelDirection(-127, 4, 3, -90) != -90 ||
            TravelDirection(-127, 12, 3, -90) != -135 || TravelDirection(-180, 3.1, 3, 0) != -180)
            throw new InvalidDataException("固定镜头移动键未按到达范围保持或切换。");
        var path = new SeatWaypoint(1, start, "path", "dash", "", "", 0, []);
        var next = path with { Id = 2, Point = new WorldPoint(start.X - 10, start.Y) };
        if (!CanCarryForward(path, next, start, 0) || CanCarryForward(path, next, start, null) ||
            CanCarryForward(path, next, start, 90) || CanCarryForward(path with { SyncPoint = "fight_1" }, next, start, 0) ||
            !CanCarryForward(path with { Action = "combat_script" }, next, start, 0) ||
            CanCarryForward(path with { Action = "combat_script", Commands = [new("attack")] }, next, start, 0) ||
            CanCarryForward(path with { Type = "target" }, next, start, 0) ||
            CanCarryForward(path, next with { Type = "teleport" }, start, 0) ||
            CanCarryForward(path, null, start, 0))
            throw new InvalidDataException("连续移动跨越了转向、动作或同步边界。");
        if (!JumpAligned(-15, 6) || JumpAligned(15, 18) || JumpAligned(60, 2) || JumpAligned(175, 6))
            throw new InvalidDataException("跳跃段未区分临近崖壁的小偏差和真正偏航。");
        var leg = new StraightLeg(new(30, 0), new(0, 0), 0, 0);
        if (!leg.OnCourse(new(29, 0), 20) || !leg.OnCourse(new(25, 1), 700) ||
            !leg.OnCourse(new(24, 3), 800) || leg.OnCourse(new(23, 3), 820) ||
            new StraightLeg(new(30, 0), new(0, 0), 0, 0).OnCourse(new(30, 0), 1100))
            throw new InvalidDataException("直行偏离或停滞后未复核朝向。");
        // Route 08, node 6: camera read 243 degrees on a 25-degree run.
        var course = new ForwardCourse(new(2671.76, 9461.88));
        if (course.Aligned(new(2735.1, 9488.1), 0, 25) ||
            !course.Aligned(new(2731, 9487), 680, 25) ||
            course.Aligned(new(2731, 9487), 700, 243) ||
            course.Aligned(new(2731, 9487), 720, null) ||
            course.Aligned(new(2731, 9487), 1100, 25) ||
            course.Aligned(new(2735, 9488), 1200, 25))
            throw new InvalidDataException("箭头与连续位移未能区分直行、逆行或失效方向。");
        course.Reset();
        if (course.Aligned(new(2731, 9487), 1300, 25) ||
            !PreciseApproach(path with { Type = "target", SyncPoint = "fight_1" }, null) ||
            !PreciseApproach(path, next with { Mode = "walk" }) || PreciseApproach(path, next))
            throw new InvalidDataException("移动中断后沿用旧方向或错误缩小途经点范围。");
        var city = new PotMinimapWeather.Match(new(2735.1, 9488.1), 0.55, 0, "City_6104", 0.702);
        var street = city with { Layer = "MapBack_07", Point = new(2735, 9488), Score = 0.693 };
        var lower = city with { Layer = "LayeredMap_39_-1", Point = new(2734.7, 9488.8), Score = 0.711 };
        if (!PotMinimapWeather.OverlappingFloor(lower, city.Point, city.Scale) ||
            PotMinimapWeather.OverlappingFloor(street, city.Point, city.Scale) ||
            PotMinimapWeather.OverlappingFloor(lower, city.Point, 0.87) ||
            PotMinimapWeather.OverlappingFloor(lower, new(2730, 9488), city.Scale) ||
            PotMinimapWeather.OverlappingFloor(lower with { Score = .48 }, city.Point, city.Scale))
            throw new InvalidDataException("直行复测未区分短暂重叠、坐标冲突和缩放变化。");
        if (PotMinimapWeather.SurfaceConsensus([city, street, lower], lower) != city ||
            PotMinimapWeather.SurfaceConsensus([city, lower], lower) != null ||
            PotMinimapWeather.SurfaceConsensus([city, street, lower with { Point = new(2731, 9488) }], city) != null ||
            PotMinimapWeather.SurfaceConsensus([city, street, lower], lower with { Score = 0.93 }) != null)
            throw new InvalidDataException("城内地表定位未核实双图一致性或竞争图层。");
        var stairs = new PlatformLeg(new(2666, 9441), new(2648.26, 9458));
        var doorway = new PlatformLeg(new(2664.83, 9456.67), new(2686.36, 9446.03));
        if (stairs.SideStep(new(2657.8, 9446.7), 325, SeatMotion.Normal, 100, 1.1) != null ||
            stairs.SideStep(new(2657.3, 9446.9), 325, SeatMotion.Normal, 210, 1.1) != "A" ||
            doorway.ReturnSide(new(2669.5, 9453.5), 165) != "D" ||
            doorway.ReturnSide(new(2669.5, 9453.5), 330) != null ||
            !PreciseApproach(path, next with { Mode = "fly" }))
            throw new InvalidDataException("08 线楼梯纠偏或门前起飞复位方向错误。");
        var origin = new WorldPoint(13979.16, 470.81);
        var target = new WorldPoint(13982.29, 463.10);
        var landed = new WorldPoint(13983.23, 462.88);
        var transform = new TransformProgress(target);
        if (transform.Stable(origin, 0, 650) || transform.Stable(origin, 200, 650) ||
            transform.Stable(null, 500, 650) || transform.Stable(origin, 700, 650) ||
            transform.Stable(origin, 850, 650) || !transform.Stable(origin, 1400, 650) ||
            transform.Ready(origin, true, false, 1450) || transform.Ready(origin, false, true, 1470) ||
            transform.Stable(landed, 1500, 130) || !transform.Stable(landed, 1700, 130) ||
            transform.Ready(landed, false, false, 1800) || transform.Ready(landed, true, false, 1900) ||
            transform.Ready(null, false, false, 2300) || transform.Ready(landed, true, false, 2600) ||
            transform.Ready(landed, true, false, 3200) || !transform.Ready(landed, true, false, 3300) ||
            transform.Ready(landed, true, true, 3400))
            throw new InvalidDataException("传送稳定、附身位移或动作栏交叉验证错误。");
        var post = new PlatformLeg(new(5319.03, -2399.66), new(5319.35, -2330.08));
        if (post.SideStep(new(5320.5, -2395.6), 270, SeatMotion.Normal, 100, 1.25) != null ||
            post.SideStep(new(5320.5, -2389.3), 265, SeatMotion.Normal, 800, 1.25) != "D")
            throw new InvalidDataException("长廊偏移未在柱脚前纠正。");
        var backToLane = new PlatformLeg(new(5319.03, -2399.66), new(5319.35, -2330.08));
        if (!backToLane.OnPlatform(new(5321.3, -2374.5), 305, SeatMotion.Normal) ||
            !backToLane.OnPlatform(new(5321.3, -2374.5), 305, SeatMotion.Normal) ||
            backToLane.OnPlatform(new(5322.3, -2374.5), 230, SeatMotion.Normal))
            throw new InvalidDataException("长廊回中与向外偏离判定错误。");
        var leftPost = new PlatformLeg(new(5319.03, -2399.66), new(5319.35, -2330.08));
        if (!leftPost.OnPlatform(new(5318.2, -2379.2), 275, SeatMotion.Normal) ||
            !leftPost.OnPlatform(new(5317.4, -2374.5), 275, SeatMotion.Normal) ||
            leftPost.SideStep(new(5317.4, -2374.5), 275, SeatMotion.Normal, 100, 0.95) != null ||
            leftPost.SideStep(new(5317.4, -2373.7), 275, SeatMotion.Normal, 260, 0.95) != "A")
            throw new InvalidDataException("长廊左侧偏移误停或未纠正。");
        var hallTurn = new ArrowReference();
        hallTurn.Reset(345);
        if (hallTurn.Plan(-68, hall: true) != -724 || hallTurn.Plan(-68, hall: true) != 0 ||
            !TryPlatformAxis(new(5344.7, -2401.8), new(5343.9, -2400.3), new(5319.03, -2399.66), 320))
            throw new InvalidDataException("权杖厅第六点偏航未确认或重复转向。");
        var bearing = new ArrowReference();
        bearing.Reset(260);
        var jump = TargetHeading(new(2428.1, 9238.9), new(2436.29, 9253.18));
        if (bearing.Plan(SeatVision.AngleDifference(jump, 260)) >= 0 || !bearing.NeedsConfirmation ||
            bearing.Plan(-20) != 0 || bearing.Observe(new(20, 0), 245, 0) ||
            bearing.Observe(new(20, 0), 245, 200) || bearing.Plan(-15) != 0 ||
            bearing.Observe(new(17, 0), 245, 400) || bearing.Plan(180) != 0)
            throw new InvalidDataException("09 跳跃点在原地或位移冲突时重复转向。");
        bearing.Interrupt();
        if (bearing.Observe(new(20, 0), 355, 500) || !bearing.Observe(new(17, 0), 0, 650) ||
            bearing.NeedsConfirmation || bearing.Forward != 0 || bearing.Plan(90) == 0)
            throw new InvalidDataException("连续位移与跨零箭头未确认新的前进方向。");
        bearing.Reset();
        if (bearing.Forward != null || bearing.Plan(90) != 0 ||
            bearing.Observe(new(17, 0), 0, 1000) || bearing.Observe(new(17, 0), null, 1150) ||
            bearing.Observe(new(14, 0), 0, 1250) || bearing.Observe(new(11, 0), 180, 1400))
            throw new InvalidDataException("传送后、箭头缺失或方向突变时使用了旧方向。");
        bearing.Reset(90);
        if (bearing.Plan(-90) == 0 || bearing.Observe(new(40,0),0,0) ||
            !bearing.Observe(new(26,0),0,200) || bearing.NeedsConfirmation ||
            bearing.Observe(new(14,0),0,800))
            throw new InvalidDataException("高速直行确认或长时间采样间断判断异常。");
    }

    private static void VerifyCourseCorrection()
    {
        var model = new MotionPrior(new(0, 0), 2.6);
        model.Observe(new(new(50, 0), 0, SeatMotion.Normal, 0), 0, "W");
        model.Observe(new(new(48, 0), 0, SeatMotion.Normal, 0), 250, "W");
        if (model.Predict(new(48,0), 375, "W") != new WorldPoint(47,0) ||
            model.Predict(new(48,0), 375, "WA") != null ||
            model.Predict(new(48,0), 900, "W") != null ||
            model.Predict(new(12,0), 375, "W") != null ||
            !MotionPrior.RequiresConfirmation(new(48,0), new(47,0), new(30,7)) ||
            MotionPrior.RequiresConfirmation(new(48,0), new(47,0), new(48,0)))
            throw new InvalidDataException("直行预测或异常坐标复核失败。");
        model.Observe(new(new(47,0), 0, SeatMotion.Flying, 0), 375, "W");
        if (model.Predict(new(47,0), 500, "W") != null)
            throw new InvalidDataException("起飞沿用了地面速度。");
        model.Observe(new(new(45,0), 0, SeatMotion.Flying, 0), 625, "W");
        model.Observe(new(new(43,0), 0, SeatMotion.Flying, 0, 220), 875, "W");
        if (model.Predict(new(43,0), 1000, "W") != null)
            throw new InvalidDataException("重定位沿用了过期速度。");
        var segment = new RouteSegment(new(100, 0), new(0, 0), 1.6);
        var returnTrack = new GroundTrack(segment, followFile: true);
        var platform = new GroundTrack(new(new(2475.8506,9286.7285), new(2469.2969,9291.4473),1.6), followFile: true);
        if (!platform.WithinReach(new(2478.9,9290.4)) ||
            platform.NeedsCorrection(new(2478.9,9290.4), 10) ||
            platform.NeedsCorrection(new(2478.9,9290.4), 240) ||
            platform.NeedsCorrection(new(2477,9290.7), 480, 7) ||
            returnTrack.NeedsCorrection(new(80,7), 10, 17) ||
            !returnTrack.WithinReach(new(80,7)) ||
            returnTrack.NeedsCorrection(new(77,7.5), 360, 15) ||
            returnTrack.NeedsCorrection(new(74,6.5), 670, 15) ||
            returnTrack.NeedsCorrection(new(73,8.5), 850, 15) ||
            !returnTrack.NeedsCorrection(new(75,9.5), 1200, 15) ||
            returnTrack.WithinReach(new(70,12)))
            throw new InvalidDataException("落地和赶路横移未区分持续回线、偏差扩大或不可信落点。");
        var track = new GroundTrack(segment);
        if (track.NeedsCorrection(new(89, 3), 100) || !track.NeedsCorrection(new(88, 3), 260) ||
            track.NeedsCorrection(new(87, .5), 300) || track.NeedsCorrection(new(86, 3), 340) ||
            track.NeedsCorrection(new(85, 3), 1300) || track.WithinReach(new(80, 8)) ||
            track.Settled(new(new(90, 2), 0, SeatMotion.Normal, 0), new(new(90, 2), 0, SeatMotion.Flying, 0)))
            throw new InvalidDataException("地面回线误用了过期观测或非地面位置。");
        foreach (double speed in new double[] { 3, 6, 10, 14, 24, 36, 48, 72 })
        foreach (int side in new[] { -1, 1 })
        {
            var p = new WorldPoint(80, side * 3.8);
            double measured = 0;
            for (int i = 0; i < 14 && !track.BackOnLine(p); i++)
            {
                double d = segment.Offset(p);
                int ms = GroundTrack.Pulse(d, measured);
                var prior = p;
                var (sin, cos) = Math.SinCos(track.RejoinChord(p, 0) * Math.PI / 180);
                p = new(p.X - cos * speed * ms / 1000, p.Y - sin * speed * ms / 1000);
                if (p.X >= prior.X) throw new InvalidDataException("地面回线没有向前汇入。");
                measured = prior.DistanceTo(p) * 1000 / ms;
            }
            if (!track.BackOnLine(p)) throw new InvalidDataException("地面短步未能回线。");
        }
        foreach (double speed in new double[] { 3, 6, 10, 14 })
        foreach (int side in new[] { -1, 1 })
        {
            var p = new WorldPoint(80, side * 4);
            var air = new AirTrack(segment.Start, segment.End);
            double arrow = 0;
            for (int i = 0; i < 32 && Math.Abs(p.Y) > .7; ++i)
            {
                arrow = air.Steer(new(p, 0, SeatMotion.Flying, arrow), 2.6, i * 100) ??
                    throw new InvalidDataException("普通飞行中断。");
                var (sin, cos) = Math.SinCos(arrow * Math.PI / 180);
                p = new(p.X - speed * .1 * cos, p.Y - speed * .1 * sin);
            }
            if (Math.Abs(p.Y) > .7 || p.X >= 80 ||
                air.Steer(new(new(1,0), 0, SeatMotion.Flying), 2.6, 4000) != null ||
                air.Steer(new(p, 0, SeatMotion.Climbing), 2.6, 4100) != null ||
                air.Steer(new(new(60,0), 90, SeatMotion.Flying, 0, 800), 2.6, 5000) != -90)
                throw new InvalidDataException("空中回线、到点或中断后航向重建异常。");
        }
        foreach (int side in new[] { -1, 1 })
        {
            var glide = new AirTrack(new(40, 0), new(0, 0), alignForward: true);
            glide.Steer(new(new(40,0), 0, SeatMotion.Flying, 0), 2.6, 0);
            if (glide.Steer(new(new(37,side), 0, SeatMotion.Flying, -side * 20), 2.6, 500) != 0 ||
                glide.Correction * side < 15)
                throw new InvalidDataException("飞行未按实测航向对准目标。");
            glide.Steer(new(new(34,side), 0, SeatMotion.Flying, -side * 20, 900), 2.6, 1600);
            if (glide.Correction != 0) throw new InvalidDataException("定位中断后沿用过期飞行航向。");
        }
        foreach (var motion in new[] { SeatMotion.Normal, SeatMotion.Flying })
        {
            var water = new WaterCourse(segment, 2.6, motion);
            var ice = new WaterCourse(segment, 2.6, motion);
            for (int i = 0; i <= 3; ++i)
                ice.Observe(new(new(100 - 10.8*i, 0), 0, motion, 0), i*300, true, 0);
            if (!ice.Predict(1100, 0, motion, out var fast, ice: true) ||
                fast.DistanceTo(new(60.4,0)) > .01 || ice.Predict(1400, 0, motion, out _, ice: true))
                throw new InvalidDataException("高速冰面短时推算异常。");
            for (int i = 0; i <= 3; ++i)
                water.Observe(new(new(100 - 2*i, 0), 0, motion, 0), i*300, true, 0);
            if (!water.Predict(3900, 0, motion, out var at) || at.DistanceTo(new(74,0)) > .01 ||
                !water.Plausible(at, new(76,1)) || water.Plausible(at, new(21,0)) ||
                water.Plausible(at, new(75,8)) || water.Predict(4000, 16, motion, out _) ||
                water.Predict(4000, null, motion, out _) || water.Predict(4000, 0, SeatMotion.Climbing, out _) ||
                water.Predict(6200, 7, motion, out _) ||
                water.Predict(9500, 0, motion, out _))
                throw new InvalidDataException("沿线推算或地形重定位约束异常。");
            water.Observe(new(at, 0, motion, 0, 600), 4000, true, 0);
            if (water.Predict(4050, 0, motion, out _)) throw new InvalidDataException("推算状态跨越定位中断。");
        }
        using var frame = new Mat(320, 400, MatType.CV_8UC3, Scalar.Black);
        if (WaterCourse.OpenWater(frame)) throw new InvalidDataException("黑屏被误认为空旷水面。");
        frame.SetTo(new Scalar(175, 135, 58));
        if (!WaterCourse.OpenWater(frame)) throw new InvalidDataException("未识别模拟水面。");
        var route = SeatRoute.ReadFileRoute("""
            {"info":{},"positions":[{"id":1,"type":"teleport","move_mode":"walk","x":10,"y":5},
            {"id":2,"type":"path","move_mode":"fly","x":22,"y":7,"action":"combat_script","action_params":"keydown(w),j,wait(0.7),keyup(w)"},
            {"id":3,"type":"target","move_mode":"fly","x":30,"y":7,"action":"stop_flying","action_params":"250"}]}
            """u8.ToArray(), "", out var named);
        if (named || route[1].Commands is not [{ Name:"keydown", Key:"W" }, { Name:"keypress", Key:"SPACE" },
            { Name:"wait", A:700 }, { Name:"keyup", Key:"W" }] || route[2].LandingDelay != 250)
            throw new InvalidDataException("简易策略或收翼动作被改写。");
        Console.WriteLine("Ground recovery at 8 speeds, flight recovery at 4 speeds, water prediction, script keys and landing delay passed.");
    }

    private static void VerifyCollectionImport()
    {
        const string route = """
            {"info":{},"positions":[{"id":1,"type":"teleport","move_mode":"walk","x":10,"y":5},
            {"id":2,"type":"target","move_mode":"run","x":11,"y":7,"action":"combat_script","action_params":"w(0.25),keypress(VK_LSHIFT)"}]}
            """;
        var bytes = System.Text.Encoding.UTF8.GetBytes("\uFEFF" + route);
        using var json = SeatRoute.Document(bytes);
        var nodes = SeatRoute.ReadBgi(json.RootElement, "", bytes, collection: true);
        if (nodes[1].Commands is not [{ Name:"hold", Key:"W", A:250 }, { Name:"keypress", Key:"SHIFT" }])
            throw new InvalidDataException("采集移动动作解析异常。");
        foreach (var script in new[] { "万叶 e", "unknown()" })
        {
            try { SeatRoute.Compile(script, "", collection: true); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("采集预检遗漏了角色或动作限制。");
        }
        var catalog = new SeatTeleportCatalog("""
            {"data":[{"mapName":"Teyvat","points":[
            {"type":"Goddess","country":"A","position":[0,0,-12],"tranPosition":[0,0,-12]},
            {"type":"TeleportWaypoint","country":"A","position":[0,0,12],"tranPosition":[0,0,12]}]}]}
            """u8.ToArray());
        _ = catalog.Resolve(new(12, 0), false);
        var arrivals = new SeatTeleportCatalog("""
            {"data":[{"mapName":"Teyvat","points":[
            {"type":"Goddess","country":"A","position":[0,0,0],"tranPosition":[0,0,18]},
            {"type":"TeleportWaypoint","country":"A","position":[0,0,60],"tranPosition":[0,0,76]},
            {"type":"TeleportWaypoint","country":"A","position":[0,0,100],"tranPosition":[0,0,78]},
            {"type":"TeleportWaypoint","country":"A","position":[0,0,150],"tranPosition":[0,0,114]}]}]}
            """u8.ToArray());
        foreach (bool force in new[] { false, true })
        {
            var point = arrivals.Resolve(new(18, 1), force);
            if (point.Marker != new WorldPoint(0, 0) || point.Arrival != new WorldPoint(18, 0))
                throw new InvalidDataException("落点坐标不能替代地图图标。");
            foreach (int x in new[] { 23, 77, 114 })
            {
                try { arrivals.Resolve(new(x, 0), force); }
                catch (NotSupportedException) { continue; }
                throw new InvalidDataException("未拒绝落点超界、重复或相邻图标冲突。");
            }
        }
        try { catalog.Resolve(new(0, 0), false); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("传送点边界歧义未被拒绝。");
    }

    internal static void VerifyMapProjection(string bgiRoot, IMapFeatures? remote = null)
    {
        var selection = new MapTransform(.25,0,0,0);
        var icon = selection.ToMap(538,425);
        if (!SeatTeleport.SamePanelView(selection,selection with { X = 1 },icon) ||
            SeatTeleport.SamePanelView(selection,selection with { X = 2 },icon) ||
            SeatTeleport.SamePanelView(selection,selection with { A = .26 },icon))
            throw new InvalidDataException("详情滑块变暗时未校验地图比例与锚点位置。");
        var path = Path.Combine(bgiRoot, "Assets", "Map", "Teyvat", "Teyvat_0_256.png");
        using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        using var big = remote ?? new SeatMapFeatures(bgiRoot, 256);
        foreach (var position in new[] { SeatTeleportCatalog.Statue, new WorldPoint(2763.7588, 9453.8516) })
        {
            var expected = SeatMapFeatures.ImagePoint(position, 256);
            var center = new Point((int)Math.Round(expected.X), (int)Math.Round(expected.Y));
            using var crop = new Mat(image, new Rect(center.X - 240, center.Y - 135, 480, 270));
            using var enlarged = new Mat();
            using var frame = new Mat();
            Cv2.Resize(crop, enlarged, new Size(1920, 1080), interpolation: InterpolationFlags.Nearest);
            Cv2.CvtColor(enlarged, frame, ColorConversionCodes.GRAY2BGR);
            SeatTeleport.VerifyOverviewProjection(big, frame, position);
            if (SeatTeleport.LocateMap(big, frame) is not { } fit)
                throw new InvalidDataException($"无法识别地图基准图 ({position.X:F1}, {position.Y:F1})。");
            var mapped = fit.ToMap(960, 540);
            var screen = fit.ToScreen(new Point2f(center.X, center.Y));
            if (double.Hypot(mapped.X - center.X, mapped.Y - center.Y) > 2 || Math.Abs(screen.X - 960) > 8 || Math.Abs(screen.Y - 540) > 8)
                throw new InvalidDataException("地图坐标到屏幕坐标的往返验证失败。");
        }
    }

    internal static void VerifyMinimap(string bgiRoot, IMapFeatures features)
    {
        var folder = Path.Combine(bgiRoot, "Assets", "Map", "Teyvat");
        var sources = new (string Asset, int Left, int Top, WorldPoint World)[]
        {
            ("MapBack_4", 15684, 2144, new WorldPoint(13977, 468)),
            ("MapBack_1", 7168, 6144, new WorldPoint(5384, -2456)),
            ("MapBack_3", 8, -1016, new WorldPoint(-3394, -3555)),
            ("MapBack_07", 9216, 11264, new WorldPoint(2764, 9454)),
        };
        using var vision = new SeatVision(bgiRoot);
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var minimapView = new Mat(frame, SeatVision.MiniMap);
        if (vision.LocateMinimap(features, frame, sources[0].World) is not null)
            throw new InvalidDataException("局部定位接收了纯色小地图。");

        int reacquired = 0, wider = 0;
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
            // Real terrain at the outer edge of a synthetic water minimap.
            // Feed an offset search prior and require two accurate matches.
            bool RecoverWithStrip(int strip)
            {
                var retry = new SeatRetry();
                minimapView.SetTo(new Scalar(175, 135, 58));
                using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.Black);
                Cv2.Rectangle(mask, new Rect(width - strip, 0, strip, height), Scalar.White, -1);
                using var terrain = new Mat();
                Cv2.CvtColor(crop, terrain, ColorConversionCodes.GRAY2BGR);
                terrain.CopyTo(minimapView, mask);
                if (!WaterCourse.OpenWater(frame, strip > 60)) throw new InvalidDataException("边缘地形影响了模拟水面判断。");
                var prior = new WorldPoint(source.World.X + 5, source.World.Y - 1);
                for (int i = 0; i < 2; ++i)
                {
                    if (vision.LocateMinimap(features, frame, prior) is not { } edge) return false;
                    var fix = SeatMapFeatures.WorldPosition(edge.ToMap(width/2.0, height/2.0), 2048);
                    if (fix.DistanceTo(source.World) > 1.5) throw new InvalidDataException("小地图边缘地形误定位。");
                    if (retry.Confirm(fix, 0, 100 + i*100)) return true;
                }
                return false;
            }
            if (RecoverWithStrip(60)) ++reacquired;
            if (RecoverWithStrip(88)) ++wider;
        }
        Console.WriteLine($"Synthetic water with real terrain at edge: 60 px {reacquired}/{sources.Length}, 88 px {wider}/{sources.Length} reacquired.");
        if (reacquired == 0) throw new InvalidDataException("模拟水面未能利用边缘地形重新定位。");
    }
}
