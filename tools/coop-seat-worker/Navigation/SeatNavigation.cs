using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Only controlled navigation messages can cross the worker boundary.
internal sealed class NavigationFailure(string detail, bool stuck = false) : InvalidOperationException(detail)
{
    internal bool Stuck { get; } = stuck;
}

internal sealed partial class SeatNavigation : IDisposable
{
    private readonly string _bgiRoot;
    private readonly IGameWindow _game;
    private readonly CancellationToken _ct;
    private readonly SeatVision _vision;
    private readonly SeatTeleport _teleport;
    private SeatTeleportCatalog? _catalog;
    private SeatMapFeatures? _miniMap;
    private PotMinimapWeather? _weatherMap;
    private SeatMapLayer? _mapLayer;
    private double? _mapScale;
    private double _mapRotation;
    private long _lastMapFix;
    private WorldPoint? _lastPosition;
    private bool SoloPots => IsPotRoute && Rendezvous == null;
    private int _recoveries;
    private bool _disposed;

    public SeatNavigation(string bgiRoot, IGameWindow game, CancellationToken ct)
    {
        _bgiRoot = bgiRoot;
        _game = game;
        _ct = ct;
        _vision = new SeatVision(bgiRoot);
        _teleport = new SeatTeleport(bgiRoot, game, _vision, ct);
    }

    public string Avatar { get; set; } = "";
    internal Func<string, CancellationToken, Task<string>>? VerifyStrategyAvatar { get; set; }
    public Func<string, Task>? Rendezvous { get; set; }
    public Func<CancellationToken, Func<Task>?, Task>? CollectArtifacts { get; set; }
    internal bool IsPotRoute { get; set; }
    internal Func<PotParty.LiftPickup>? BeginLiftPickup { get; set; }
    private PotParty.LiftPickup? _liftPickup;
    internal bool MoreSoloRoutes { get; set; }
    internal DebugShots? Shots { get; set; }
    internal Action<string>? Diagnostic
    {
        get => _teleport.Diagnostic;
        set => _teleport.Diagnostic = value;
    }

    internal static bool LootPoint(SeatWaypoint[] nodes, int i) =>
        nodes[i].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (i + 1 == nodes.Length || nodes[i + 1].SyncPoint.Length == 0 || nodes[i + 1].Point != nodes[i].Point);
    internal static bool LootArrival(SeatWaypoint[] nodes, int i) =>
        nodes[i].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (i == 0 || !nodes[i - 1].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) ||
         nodes[i - 1].Point != nodes[i].Point);

    // Poll on the input thread only. The meeting owns the pipe until it
    // completes, so receipts are reported by DrainAsync after the barrier.
    private async Task WaitAtPotAsync(Task meeting, PotParty.LiftPickup? scan)
    {
        if (scan != null)
        {
            long since = Environment.TickCount64;
            while (!meeting.IsCompleted)
            {
                _ct.ThrowIfCancellationRequested();
                scan.Poll(_ct);
                await Task.WhenAny(meeting, Task.Delay(Environment.TickCount64 - since < 3500 ? 80 : 300, _ct));
            }
        }
        await meeting.WaitAsync(_ct);
    }

    public Action<string>? SoloProgress { get; set; }

    public async Task RunAsync(string absoluteJsonPath)
    {
        RequireActive();
        var native = InspectBundledPots ? SoulRoute.Bundled(absoluteJsonPath) : null;
        var nodes = native?.Compile(Avatar) ?? SeatRoute.Read(absoluteJsonPath, Avatar);
        if (IsPotRoute)
        {
            ApplyStreetGuides(nodes);
            nodes = SimplifySnowApproach(nodes);
            if (InspectBundledPots) ApplyInspectionGuides(nodes);
        }
        bool descending = InspectBundledPots && GuardedSolo && WestDescent(nodes);
        bool shieldTrial = SoloPots && (!GuardedSolo || InspectBundledPots && CurrentShield != null) && nodes.Length == 35 && IsIceGate(nodes[4], nodes[5]);
        if (shieldTrial && CurrentShield != null)
        {
            // Do not turn toward pursuers at the stair foot. The empty
            // transit action also allows the normal continuous approach.
            foreach (var idx in new[] { 5, 11, 29 })
                if (nodes[idx].Id == idx + 1 && nodes[idx].SyncPoint.Length == 0 &&
                    nodes[idx].Commands is [{ Name: "attack" }, { Name: "keypress", Key: "E" },
                        { Name: "wait", A: 100 }, { Name: "keypress", Key: "E" }])
                    nodes[idx] = nodes[idx] with { Commands = [] };
        }
        var rendezvous = Rendezvous;
        if (rendezvous is null && SoloProgress is null && nodes.Any(node => node.SyncPoint.Length > 0))
            throw new InvalidOperationException("此路线需要联机同步回调。");
        var teleportPoints = nodes.Where(node => node.Type == "teleport")
            .ToDictionary(node => node.Id, node => Catalog.Resolve(node.Point, node.Action == "force_tp"));

        try
        {
            using var movement = new SeatMovement(_game);
            int index = 0, checkpointIndex = 0, replayThrough = 0;
            HashSet<int> replayed = [];
            WorldPoint? liftTarget = null;
            bool hallPlatform = false;
            WorldPoint? gathered = null;
            while (index < nodes.Length)
            {
                _ct.ThrowIfCancellationRequested();
                var node = nodes[index++];
                bool traversing = false;
                if (descending && index is 2 or 3) continue;
                if (IsPotRoute && index < nodes.Length && WestLedge(node, nodes[index]) &&
                    nodes[index].Mode == "walk" && node.Action.Length == 0 && node.SyncPoint.Length == 0 &&
                    node.Commands.Count == 0) continue;
                if (node.Type == "teleport")
                {
                    _routeMap = null;
                    Overlay?.ClearPath();
                }
                _routeMap?.Advance(index);
                Diagnostic?.Invoke("node-" + node.Id);
                ShelterOnFailure = InspectBundledPots && GuardedSolo && nodes.Length == 35 &&
                    IsIceGate(nodes[4], nodes[5]) && node.Id is >= 6 and <= 20;
                if (shieldTrial) ShieldBoundary(node.Id);
                var action = node.Type == "teleport" ? "传送" : node.Type == "orientation" ? "调整朝向" :
                    node.Mode == "fly" ? "飞行" : "移动";
                SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · {action}");
                try
                {
                    if (node.Type == "teleport")
                    {
                        hallPlatform = false;
                        await TeleportAsync(teleportPoints[node.Id], SoloProgress is { } report
                            ? stage => report($"节点 {index}/{nodes.Length} · {stage}") : null);
                        checkpointIndex = index;
                        if (native != null) _routeMap = new PotRouteMap(nodes,index,descending,_lastPosition,
                            plan: native.Legs.Single(l=>l.TeleportId == node.Id));
                        if (!IsPotRoute && rendezvous is not null)
                            await rendezvous($"tp_{node.Id}").WaitAsync(_ct);
                        continue;
                    }

                    if (index < nodes.Length && IsApproachHint(node, nodes[index]) &&
                        _lastPosition is { } here && here.DistanceTo(node.Point) <= 1.3)
                        continue; // No bearing exists when the orientation point coincides with the player.
                    if (index < nodes.Length && IsTransform(node, nodes[index]))
                    {
                        await TransformAsync(node);
                        continue;
                    }
                    if (node.Type == "orientation" && !IsPotRoute && index < nodes.Length &&
                        nodes[index].DirectGlide && nodes[index].Point == node.Point &&
                        node.Commands is [{ Name: "wait", A: 1000 }] && node.SyncPoint.Length == 0)
                    {
                        // The camera is locked just after the hall loads. Spend the
                        // route's wait before aiming and its tail after the turn.
                        await Task.Delay(1000, _ct);
                        _bearing.Reset();
                        await FaceAsync(node.Point);
                        await Task.Delay(SeatScriptTailMs, _ct);
                        continue;
                    }
                    traversing = true;
                    if (descending && index == 5)
                        await StraightApproachAsync(movement, node.Point, false);
                    if (InspectBundledPots && node.Point == DoorCenter)
                    {
                        if (GuardedSolo && CurrentShield == _nicole)
                        {
                            await ShieldAsync(node with { Id = 6, Point = DoorFoot }, movement);
                            ShieldBoundary(7);
                        }
                        // This signed transit node has no action or rendezvous.
                        // Keep W down across the threshold into node 8.
                        await RunThroughDoorAsync(movement);
                        continue;
                    }
                    if (InspectBundledPots && GuardedSolo && node.Id == 8 && nodes[index - 2].Point == DoorCenter &&
                        _lastPosition is WorldPoint doorway && CurrentShield != null)
                        await ShieldAsync(node with { Point = doorway, Mode = "walk" }, movement);
                    if (InspectBundledPots && node.Point == EastStairTurn && Transit(node) && node.Commands.Count == 0 &&
                        _lastPosition is WorldPoint insideStairs && insideStairs.DistanceTo(EastStairTurn) < 1.8)
                        continue;
                    if (InspectBundledPots && node.Id == 12 && nodes[index - 2].Point == EastStairTurn &&
                        node.Point.DistanceTo(new(2663.04, 9442.36)) < .1)
                        await StraightApproachAsync(movement, node.Point, true);
                    if (node.Type == "orientation")
                        await FaceAsync(node.Point, groundOnly: hallPlatform);
                    else if (node.DirectGlide)
                        await GlideAsync(node, movement);
                    else if (hallPlatform && node.Mode is "dash" or "run")
                        await WalkPlatformAsync(nodes[index - 2], node, movement);
                    else
                        await MoveAsync(node, index > 1 && IsApproachHint(nodes[index - 2], node),
                            movement, index < nodes.Length ? nodes[index] : null, index > 1 ? nodes[index - 2] : null);

                    traversing = false;
                    bool pot = IsPotRoute && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);
                    // Replaying a leg reuses its movement and traversal commands.
                    // Completed pot actions, meetings and pickups are never repeated.
                    if (pot && index <= replayThrough) continue;
                    if (pot && LootArrival(nodes, index - 1))
                    {
                        Overlay?.Log("到达拾取点，开始扫描");
                        _liftPickup = BeginLiftPickup?.Invoke();
                        if (_liftPickup != null)
                        {
                            Shots?.Stage("loot-arrival");
                            _liftPickup.Start();
                            _liftPickup.Poll(_ct);
                        }
                        if (rendezvous != null) await WaitAtPotAsync(rendezvous(node.SyncPoint), _liftPickup);
                    }
                    else if (!IsPotRoute && rendezvous != null && node.SyncPoint.Length > 0)
                        await rendezvous(node.SyncPoint).WaitAsync(_ct);

                    if (liftTarget != node.Point) liftTarget = null;
                    var commands = node.Commands;
                    if (SoloPots && !GuardedSolo && node.Strategy is string script && VerifyStrategyAvatar is { } verify)
                    {
                        string current = await verify(Avatar, _ct);
                        if (current != Avatar)
                        {
                            Avatar = current;
                            SoloProgress?.Invoke("复核出战角色 " + current);
                        }
                        commands = SeatRoute.Compile(script, Avatar);
                    }
                    bool shield = shieldTrial && CurrentShield != null && node.Id < 15;
                    if (GatherSolo)
                    {
                        if (gathered != node.Point) gathered = null;
                        commands = gathered == node.Point && WaitAtSamePot(nodes[index-2],node) ?
                            [] : SoloGatherCommands(node);
                    }
                    else if (GuardedSolo)
                    {
                        commands = InspectionCommands(commands, roleStrategy: node.Strategy != null);
                        // Script delays belonging to a removed skill need not be replayed.
                        // Keep the original follow-up wait and its independent ground check.
                        if (InspectBundledPots && node.Strategy != null && index < nodes.Length && WaitAtSamePot(node, nodes[index]))
                            commands = [];
                    }
                    else if (shield) commands = ReserveShield(commands);
                    if (node.Action == "stop_flying")
                    {
                        await LandAsync(node);
                        hallPlatform = node.DirectGlide;
                    }
                    else if (commands.Count > 0)
                    {
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 执行动作");
                        // Keep scripted keys down through the configured tail. Transfer W
                        // to the movement watchdog only after the last scripted wait.
                        bool lift = IsPotRoute && UsesPotLift(GatherSolo ? "万叶" : Avatar, node, commands);
                        if (lift) await HoldPotAsync(node.Point, movement, false);
                        if (lift && GatherSolo)
                        {
                            await CheckInspectionAvatarAsync();
                            if (shield && CurrentShield is { } window && SafeShieldSite(node.Id, node.Point))
                            {
                                // Do not hand off with an E about to become
                                // ready while Kazuha is still in the air.
                                long now = Environment.TickCount64;
                                long pending = window.ReadyAt - now;
                                if (pending is > 0 and <= 2900 && window.ProtectedUntil < now + 6900)
                                    await Task.Delay((int)pending + 45, _ct);
                                await ShieldAsync(node, movement);
                            }
                            Shots?.Stage("swap-kazuha");
                            await ChangeSoloAvatar!("枫原万叶", _ct);
                            Shots?.Stage("kazuha-lift");
                            SoloProgress?.Invoke($"节点 {index} · 万叶聚怪");
                        }
                        var pickup = _liftPickup;
                        await ExecuteAsync(IsPotRoute ? PotCommands(commands) : SeatCommands(node),
                            index < nodes.Length && TransfersForward(node, nodes[index]) ? movement : null);
                        if (lift)
                        {
                            liftTarget = node.Point;
                            await ConfirmLiftAsync(node.Point, movement, commands);
                            await HoldPotAsync(node.Point, movement, true);
                            Shots?.Stage("skill-hold-complete");
                            if (GatherSolo)
                            {
                                if (pickup != null)
                                {
                                    await pickup.DrainAsync(_ct, false);
                                    gathered = node.Point;
                                }
                                await ChangeSoloAvatar!(Avatar, _ct);
                                Shots?.Stage("nicole-return");
                                _bearing.Reset();
                                if (pickup != null)
                                {
                                    // Re-check after the vortex has drawn the last drops in.
                                    // Return to the pot only if displaced outside pickup range.
                                    if (_lastPosition is WorldPoint at && at.DistanceTo(node.Point) > 1.65)
                                        await HoldPotAsync(node.Point, movement, false);
                                }
                            }
                        }
                    }
                    if (GuardedSolo && (node.Action == "stop_flying" || LootPoint(nodes, index - 1) || index == nodes.Length))
                        await CheckInspectionAvatarAsync();
                    if (GuardedSolo && LootPoint(nodes, index - 1) && Shots != null)
                    {
                        Shots.Stage("pot-arrival");
                        using var evidence = GameVision.CaptureIfAvailable(_game, true);
                    }
                    if (shield && node.Id != 6) await ShieldAsync(node, movement);
                    if (LootPoint(nodes, index - 1))
                    {
                        if (_liftPickup != null)
                        {
                            if (rendezvous != null)
                            {
                                if (liftTarget == node.Point && _lastPosition is WorldPoint at &&
                                    at.DistanceTo(node.Point) > 1.65)
                                    await HoldPotAsync(node.Point, movement, false);
                                await _liftPickup.DrainAsync(_ct, false);
                                await WaitAtPotAsync(rendezvous("loot_" + node.SyncPoint[6..]), _liftPickup);
                            }
                            await _liftPickup.DrainAsync(_ct, true);
                            _liftPickup.Dispose();
                            _liftPickup = null;
                        }
                        else if (!GuardedSolo && CollectArtifacts is { } collect)
                        {
                            Func<Task>? returnToPot = liftTarget == node.Point && rendezvous != null
                                ? () => HoldPotAsync(node.Point, movement, false) : null;
                            await collect(_ct, returnToPot);
                            if (rendezvous != null) await rendezvous("loot_" + node.SyncPoint[6..]).WaitAsync(_ct);
                        }
                        liftTarget = null;
                    }
                }
                catch (NavigationFailure ex) when (ex.Stuck && traversing && IsPotRoute &&
                    rendezvous != null && checkpointIndex > 0 && _liftPickup == null &&
                    !_ct.IsCancellationRequested && !replayed.Contains(checkpointIndex))
                {
                    movement.Stop();
                    _game.ReleaseAll();
                    _bearing.Reset();
                    replayed.Add(checkpointIndex);
                    replayThrough = index - 1;
                    Diagnostic?.Invoke($"pot-replay-{checkpointIndex}-to-{index}");
                    index = checkpointIndex - 1;
                    liftTarget = null;
                    gathered = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException($"{Path.GetFileName(absoluteJsonPath)} · 节点 {node.Id} 执行失败。{ex.Message}", ex);
                }
            }
        }
        finally
        {
            _game.ReleaseAll();
            _liftPickup?.Dispose();
            _liftPickup = null;
            if (shieldTrial) ShieldBoundary(0);
        }
    }

    internal static readonly WorldPoint Mingyun = new(-256.0605, 628.7695);

    internal async Task RecoverAtMingyunAsync()
    {
        RequireActive();
        var target = Catalog.Resolve(Mingyun, false);
        if (target is not { Type: "Goddess", Country: "璃月" }) throw new InvalidDataException();
        bool pots = IsPotRoute;
        try
        {
            IsPotRoute = false;
            await TeleportAsync(target);
            await Task.Delay(2200, _ct);
        }
        finally
        {
            IsPotRoute = pots;
            _game.ReleaseAll();
        }
    }

    public async Task TeleportStatueAsync()
    {
        RequireActive();
        try
        {
            await TeleportAsync(Catalog.Resolve(SeatTeleportCatalog.Statue, false));
        }
        finally
        {
            _game.ReleaseAll();
        }
    }

    public async Task<(double X, double Y)> PositionAsync()
    {
        RequireActive();
        var position = await ReadPositionAsync();
        var watch = Stopwatch.StartNew();
        do
        {
            await Task.Delay(115, _ct);
            var verified = await ReadPositionAsync();
            if (position.Point.DistanceTo(verified.Point) <= 5)
                return (verified.Point.X, verified.Point.Y);
            position = verified;
        } while (watch.ElapsedMilliseconds < 3000);
        throw new NavigationFailure("小地图定位失败或坐标跳变");
    }

    private SeatTeleportCatalog Catalog => _catalog ??= new SeatTeleportCatalog(_bgiRoot);
    private SeatMapFeatures MiniMap => _miniMap ??= new SeatMapFeatures(_bgiRoot, 2048);

    private async Task TeleportAsync(SeatTeleportPoint point, Action<string>? progress = null)
    {
        if (_mapLayer != point.Layer)
        {
            _weatherMap?.Dispose();
            _weatherMap = null;
        }
        _mapLayer = point.Layer;
        if (point.Layer is { } layer)
        {
            _weatherMap ??= new PotMinimapWeather(AppContext.BaseDirectory, layer.Area);
            if (!_weatherMap.HasLayer(point.Arrival, layer.Arrival))
                throw new InvalidDataException("传送落点缺少已签名的目标层小地图资源。");
        }
        else if (!IsPotRoute && !MiniMap.ContainsFeatures(point.Arrival))
            throw new InvalidDataException("传送落点缺少局部小地图特征。");
        var previous = _lastPosition;
        _lastPosition = null;
        _weatherMap?.Interrupt();
        _mapScale = null;
        _mapRotation = 0;
        _lastMapFix = 0;
        _bearing.Reset();
        _teleport.SoloPots = SoloPots;
        _teleport.Shots = Shots;
        try { await _teleport.SelectAsync(point, progress); }
        // Reuse the immutable SIFT index only inside this job. Never reuse a frame or projection.
        finally { if (!MoreSoloRoutes) _teleport.ReleaseMap(); }
        Diagnostic?.Invoke("teleport-loading");
        progress?.Invoke("已点击传送 · 等待游戏画面返回");
        var watch = Stopwatch.StartNew();
        var arrival = new TeleportArrival(point.Arrival, previous);
        long nextRecovery = 3000;
        bool revived = false;
        bool foundWorld = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(150))
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game, foundWorld);
            bool world = frame != null && _vision.IsMain(frame);
            if (!world) _weatherMap?.Interrupt();
            if (world && !foundWorld)
            {
                foundWorld = true;
                Diagnostic?.Invoke("teleport-position");
                progress?.Invoke("游戏画面已返回 · 等待落点坐标稳定");
            }
            WorldPoint? estimate = world ? Locate(frame!, point.Arrival, point.Layer?.Arrival)?.Point : null;
            if (arrival.Observe(frame != null && !world && _vision.Slider(frame) is null, estimate))
            {
                _lastPosition = estimate;
                return;
            }
            // Keep polling through capture gaps and loading. Do not issue another
            // teleport action even if the transition is slow.
            if (!revived && frame != null && !world && watch.ElapsedMilliseconds >= nextRecovery)
            {
                nextRecovery = watch.ElapsedMilliseconds + 3500;
                if (Revival.Find(_game, frame) is { } button &&
                    await Revival.TryAsync(_game, button, progress, _ct))
                {
                    if (SoloPots) throw new NavigationFailure("已就近复苏，重新开始当前路线");
                    revived = true;
                    arrival.Interrupt();
                }
            }
            await Task.Delay(estimate != null ? 125 : world && point.Layer != null ? 185 :
                SeatTeleport.PollInterval(watch.Elapsed), _ct);
        }
        _ct.ThrowIfCancellationRequested();
        throw new NavigationFailure(foundWorld ? "传送后主界面已出现，但未能核实预期落点" : "触发传送后未等到游戏主界面");
    }

    internal sealed class TeleportArrival(WorldPoint target, WorldPoint? origin)
    {
        private int loadingFrames;
        private bool loadingSeen;
        private WorldPoint? previous;

        internal void Interrupt()
        {
            loadingFrames = 0;
            previous = null;
        }

        internal bool Observe(bool loading, WorldPoint? position)
        {
            loadingFrames = loading ? loadingFrames + 1 : 0;
            loadingSeen |= loadingFrames >= 2;
            if (position is not { } hit || hit.DistanceTo(target) > 12)
            {
                previous = null;
                return false;
            }
            // At the same anchor, merely closing the map would yield the same coordinates.
            bool changed = origin is { } before && before.DistanceTo(hit) >= 18;
            bool verified = (loadingSeen || changed) && previous is { } prior && prior.DistanceTo(hit) <= 4;
            previous = hit;
            return verified;
        }
    }

    // This script targets a nearby transformation, then aims a charged jump.
    // Do not shortcut unrelated T actions or synchronization points.
    private static bool IsTransform(SeatWaypoint node, SeatWaypoint next) =>
        node is { Type: "orientation", Action: "combat_script", SyncPoint: "",
            Commands: [{ Name: "keypress", Key: "T" }, { Name: "wait" },
                { Name: "keypress", Key: "T" }, { Name: "wait" }] } &&
        next is { Type: "orientation", Action: "combat_script",
            Commands: [{ Name: "keydown", Key: "SPACE" }, ..] };

    private sealed class TransformProgress(WorldPoint origin, WorldPoint target)
    {
        private WorldPoint? previous;
        private long since;

        internal bool Stable(WorldPoint? fix, long now, int duration)
        {
            if (fix == null || previous == null || previous.Value.DistanceTo(fix.Value) > 1)
            {
                since = now;
                previous = fix;
                return false;
            }
            return now - since >= duration;
        }

        internal bool AtTarget(WorldPoint fix, bool controls, bool activeT) =>
            fix.DistanceTo(target) <= 4 && (controls ||
                !activeT && origin.DistanceTo(fix) >= 4 && fix.DistanceTo(target) <= 2);
    }

    private async Task TransformAsync(SeatWaypoint node)
    {
        var origin = _lastPosition ?? throw new NavigationFailure("小地图定位失败或坐标跳变");
        var progress = new TransformProgress(origin, node.Point);
        var watch = Stopwatch.StartNew();
        bool aimed = false;
        int presses = 0;
        long pressedAt = 0;
        SoloProgress?.Invoke($"节点 {node.Id} · 等待落地稳定");
        Shots?.Stage("transform-settle");
        while (watch.ElapsedMilliseconds < 6500)
        {
            await Task.Delay(80, _ct);
            using var frame = GameVision.CaptureIfAvailable(_game, true);
            var fix = frame != null && _vision.IsMain(frame) ? Locate(frame, origin)?.Point : null;
            long now = watch.ElapsedMilliseconds;
            bool stable = progress.Stable(fix, now, presses == 0 && !aimed ? 650 : 130);
            if (fix is not { } point || frame == null) continue;
            bool active = SeatVision.HasActiveT(frame);
            _lastPosition = point;
            Shots?.Pose(point, null, point.DistanceTo(node.Point), active ? "T" : "wait");
            if (!stable) continue;

            // The skill bar can animate or be obscured. Settling at the intended
            // landing after a real displacement also confirms completion.
            if (progress.AtTarget(point, _vision.HasTransformedControls(frame), active))
            {
                // The T shortcut replaces a 600 ms script plus its node tail.
                if (presses == 0 || now - pressedAt >= 600 + SeatScriptTailMs)
                {
                    _bearing.Reset();
                    return;
                }
                continue;
            }
            if (point.DistanceTo(origin) > 1.5 || presses >= 2) continue;
            if (presses != 0 && now - pressedAt < 1100) continue;
            if (!aimed && (presses != 0 || !active || point.DistanceTo(node.Point) > 12))
            {
                if (presses != 0 && !active) continue;
                Shots?.Stage("transform-aim");
                await FaceAsync(node.Point);
                aimed = true;
                progress.Stable(null, watch.ElapsedMilliseconds, 0);
                continue; // Recheck the new frame before pressing T again.
            }
            if (!active) continue;
            _ct.ThrowIfCancellationRequested();
            Shots?.Stage(presses == 0 ? "transform-T" : "transform-retry");
            _game.KeyDown("T");
            try { await Task.Delay(85, _ct); }
            finally { _game.KeyUp("T"); }
            presses++;
            pressedAt = watch.ElapsedMilliseconds;
            progress.Stable(null, pressedAt, 0);
        }
        throw new NavigationFailure(presses == 0 ? "落地后未等到稳定位置和可用的 T 提示" :
            "按 T 后未到达附身起跳位置，已停止起跳");
    }

    private static bool TransfersForward(SeatWaypoint node, SeatWaypoint next)
    {
        if (node is not { Type: "orientation", Action: "combat_script", SyncPoint: "" } ||
            next is not { Type: "path", Mode: "jump", Action: "", SyncPoint: "", Commands.Count: 0 } ||
            next.Point != node.Point) return false;
        var held = new HashSet<string>();
        foreach (var command in node.Commands)
        {
            if (command.Name == "keydown") held.Add(command.Key);
            if (command.Name is "keyup" or "hold") held.Remove(command.Key);
        }
        return held.Count == 1 && held.Contains("W");
    }

    // The transformed HUD still shows the flight icon on the grass.
    // Do not turn in the gap. Once over the platform, transfer the W
    // reference to key steering without rotating the camera.
    private static bool OnResortPlatform(SeatWaypoint node, WorldPoint point) =>
        node is { Id: 5, Type: "path", Mode: "jump" } &&
        node.Point.DistanceTo(new(14034.53, 459.59)) < 0.1 && point.X >= 14030.5;

    // A3's BGI guest group waits 900 ms after each combat script.
    private const int SeatScriptTailMs = 900;
    private static SeatCommand[] SeatCommands(SeatWaypoint node) =>
        [.. node.Commands, new("wait", A: SeatScriptTailMs)];

    private const int ScriptClickMs = 65;
    private const int AttackIntervalMs = 200;

    private static IReadOnlyList<SeatCommand> PotCommands(IReadOnlyList<SeatCommand> commands)
    {
        if (!commands.Any(c => c.Name == "attack")) return commands;

        // BGI Avatar.Attack clicks at t = 0, 200, ... <= duration and waits
        // one interval after the last click. A 20 ms attack must not run into E.
        var result = new List<SeatCommand>(commands.Count);
        foreach (var command in commands)
        {
            if (command.Name != "attack")
            {
                result.Add(command);
                continue;
            }
            for (int remaining = command.A; remaining >= 0; remaining -= AttackIntervalMs)
            {
                result.Add(new("click", "left"));
                result.Add(new("wait", A: AttackIntervalMs - ScriptClickMs));
            }
        }
        return result;
    }

    private async Task FaceAsync(WorldPoint target, bool groundOnly = false)
    {
        // A scripted orientation can follow a glide or a non-W script. Do
        // not reuse an unverified turn from the preceding action.
        if (_bearing.NeedsConfirmation) _bearing.Reset();
        var pose = await ReadPositionAsync(heading: true, checkpoint: true);
        if (groundOnly && pose.Motion != SeatMotion.Normal)
            throw new NavigationFailure("权杖厅落点未稳定，已停止前进");
        if (pose.Point.DistanceTo(target) <= 1.3)
            throw new NavigationFailure("朝向点与当前位置重合");
        var diff = SeatVision.AngleDifference(TargetHeading(pose.Point, target), pose.Forward!.Value);
        if (Math.Abs(diff) > (IsPotRoute ? 7 : 2))
        {
            // A mouse delta sent during the middle-button animation can
            // be overwritten by the end of that same animation.
            if (!IsPotRoute) await Task.Delay(310, _ct);
            await TurnAsync(diff, opening: !IsPotRoute, hall: groundOnly);
        }
    }

    private static bool IsApproachHint(SeatWaypoint hint, SeatWaypoint path) =>
        hint is { Type: "orientation", Action: "log_output", SyncPoint.Length: 0, Commands.Count: 0 } &&
        path is { Type: "path", Action.Length: 0, SyncPoint.Length: 0, Commands.Count: 0 } &&
        path.Point == hint.Point;

    // Camera-relative movement in the same clockwise coordinate system as TargetHeading.
    private static (string First, string? Second) DirectionKeys(double difference) =>
        (((int)Math.Round(difference / 45) + 8) % 8) switch
        {
            0 => ("W", null), 1 => ("W", "D"), 2 => ("D", null), 3 => ("S", "D"),
            4 => ("S", null), 5 => ("S", "A"), 6 => ("A", null), _ => ("W", "A")
        };

    // Estimate the W reference from a stable chord only if the triangle
    // corroborates actual movement. Ignore sliding along a wall.
    private static double MeasuredAxis(WorldPoint start, WorldPoint now, double? arrow, double chord, double fallback)
    {
        if (arrow is not double facing || start.DistanceTo(now) is < 2.5 or > 6 ||
            Math.Abs(SeatVision.AngleDifference(TargetHeading(start, now), facing)) > 16) return fallback;
        return facing - chord;
    }

    // Retain the current key chord if its line intersects the arrival circle.
    // A small dead band also avoids key chatter at the 22.5-degree boundaries.
    private static double TravelDirection(double relative, double distance, double radius, double? held)
    {
        if (held is double prior)
        {
            double deviation = Math.Abs(SeatVision.AngleDifference(relative, prior));
            if (deviation <= 30 || deviation < 90 && distance * Math.Sin(deviation * Math.PI / 180) <= radius - 0.4)
                return prior;
        }
        return Math.Round(relative / 45) * 45;
    }

    // A script for other avatars compiles to an empty command list. Its path
    // point can be crossed normally, but a target or a rendezvous always stops.
    private static bool Transit(SeatWaypoint node) =>
        node is { Type: "path", Mode: "walk" or "run" or "dash" or "jump" or "fly",
            Action: "" or "log_output" or "combat_script", SyncPoint: "", Commands.Count: 0 };

    private static bool CanCarryForward(SeatWaypoint node, SeatWaypoint? next, WorldPoint actual, double? heading)
    {
        // Continue only across plain, aligned ground waypoints. Never coast into a script or barrier.
        if (heading is not { } facing || !Transit(node) ||
            next is not { Type: "path" or "target", Mode: "walk" or "run" or "dash" or "jump" or "fly" } ||
            actual.DistanceTo(next.Point) <= 3) return false;
        return Math.Abs(SeatVision.AngleDifference(TargetHeading(actual, next.Point), facing)) <= 32;
    }

    // Heading is measured at a leg boundary. While W is held, check the
    // position against the planned line without steering from stale angles.
    private sealed class StraightLeg(WorldPoint start, WorldPoint goal, double heading, long now)
    {
        private readonly double length = start.DistanceTo(goal);
        private long advancedAt = now;
        private double best = start.DistanceTo(goal);
        private int outside;
        public double Facing => heading;

        public bool OnCourse(WorldPoint point, long time)
        {
            double distance = point.DistanceTo(goal);
            if (distance < best - 0.8) { advancedAt = time; best = distance; }
            double lateral = Math.Abs((point.X - start.X) * (goal.Y - start.Y) -
                (point.Y - start.Y) * (goal.X - start.X)) / Math.Max(length, 1);
            bool drift = lateral > 2.1 || distance > best + 1.5 ||
                distance < 6 && Math.Abs(SeatVision.AngleDifference(TargetHeading(point, goal), heading)) > 25;
            outside = drift ? outside + 1 : 0;
            return outside < 2 && time - advancedAt < 1000;
        }
    }

    // Only spans between two valid poses with uninterrupted movement count.
    // Each waypoint owns a fresh counter. No timer runs while waiting for the party.
    private sealed class SoloMovementProgress
    {
        private double best = double.PositiveInfinity;
        private long? heldSince;
        private long blockedMs;
        private bool wasClimbing;
        private double? obstacleDistance;
        public int Retries { get; private set; }

        public void Held(long now) => heldSince = now;

        public bool NeedsRecovery(double distance, long now, bool stillMoving, bool plannedClimb = false)
        {
            // A vertical climb can consume the entire ground stall budget.
            // Start ground timing at the lip, never sidestep on the first frame up.
            // A second obstacle further along this leg gets its own attempts.
            if (obstacleDistance is double last && distance < last - 4)
            {
                Retries = 0;
                obstacleDistance = null;
                blockedMs = 0;
            }
            bool toppedOut = wasClimbing && !plannedClimb;
            wasClimbing = plannedClimb;
            if (toppedOut || distance < best - 0.8)
            {
                best = distance;
                blockedMs = 0;
            }
            else if (stillMoving && heldSince is long start && now - start is > 0 and <= 600)
                blockedMs += now - start;
            heldSince = null;
            // Vertical progress is invisible on the minimap. Give deliberate
            // climbs time to clear a ledge while keeping a finite stall budget.
            if (blockedMs < (plannedClimb ? 9000 : Retries == 0 ? 2500 : 6000)) return false;
            blockedMs = 0;
            best = double.PositiveInfinity;
            obstacleDistance = distance;
            Retries++;
            return true;
        }
    }

    // A reviewed straight glide has a single launch bearing. Do not invoke
    // steering, including after a missed sample or a transient glide HUD gap.
    private async Task GlideAsync(SeatWaypoint node, SeatMovement movement)
    {
        var watch = Stopwatch.StartNew();
        long nextJump = 0, advanced = 0;
        WorldPoint? launch = null;
        double? forward = null, held = null;
        double best = double.PositiveInfinity;
        int inside = 0, climbing = 0;
        try
        {
            long paused = 0;
            while (watch.ElapsedMilliseconds < 30000 + paused)
            {
                var pose = await ReadPositionAsync(heading: false, movement: movement);
                paused = Math.Min(30000, paused + pose.WaitMs);
                if (movement.RecoverFromStall()) { inside = 0; continue; }
                double distance = pose.Point.DistanceTo(node.Point);
                Shots?.Pose(pose.Point, null, distance, movement.Keys);
                climbing = pose.Motion == SeatMotion.Climbing ? climbing + 1 : 0;
                if (climbing >= 2)
                    throw new NavigationFailure("直飞途中碰到墙面，已停止前进");
                if (distance <= 2.6)
                {
                    movement.Stop();
                    if (++inside >= 2) return;
                    await Task.Delay(55, _ct);
                    continue;
                }
                inside = 0;
                long now = watch.ElapsedMilliseconds;
                advanced += pose.WaitMs;
                if (distance < best - 0.8) { best = distance; advanced = now; }
                if (now - advanced > 2500 || distance > best + 3)
                    throw new NavigationFailure($"移动无进展，直飞距落点 {distance:F1}", stuck: true);
                _ct.ThrowIfCancellationRequested();
                // BGI delays forward input until the second pass of a fly node.
                // Check the current HUD again even after an earlier open wing.
                if (nextJump == 0 && pose.Motion == SeatMotion.Normal)
                {
                    _game.Press("SPACE");
                    nextJump = watch.ElapsedMilliseconds + 300;
                    await Task.Delay(300, _ct);
                    continue;
                }
                launch ??= pose.Point;
                if (forward == null && launch.Value.DistanceTo(pose.Point) >= 4.5)
                {
                    forward = TargetHeading(launch.Value, pose.Point);
                    Shots?.Stage("glide-vector");
                }
                if (forward is double axis)
                {
                    var delta = SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), axis);
                    held = TravelDirection(delta, distance, 2.6, held);
                    var (primary, secondary) = DirectionKeys(held.Value);
                    movement.Hold(primary, secondary, false);
                }
                else movement.Hold("W", null, false);
                if (pose.Motion == SeatMotion.Normal && now >= nextJump)
                {
                    _game.Press("SPACE");
                    nextJump = watch.ElapsedMilliseconds + 300;
                }
                else if (nextJump == 0) nextJump = now + 100;
            }
            throw new NavigationFailure("路线节点移动时间已用完", stuck: true);
        }
        finally { movement.Stop(); }
    }

    // The minimap also matches the floor below the walkway. Don't keep
    // chasing the same XY coordinates after leaving the planned segment.
    private sealed class PlatformLeg(WorldPoint start, WorldPoint end)
    {
        private readonly double length = Math.Max(1, start.DistanceTo(end));
        private readonly double bearing = TargetHeading(start, end);
        private double best = start.DistanceTo(end);
        private int deviating, climbing;

        private int pendingSide;
        private long observedAt, retryAfter;

        private double CrossTrack(WorldPoint point) =>
            ((end.X - start.X) * (point.Y - start.Y) - (end.Y - start.Y) * (point.X - start.X)) / length;

        // A small launch error accumulates along the long final run. Require
        // sustained displacement on one side, not just a noisy arrow reading.
        internal string? SideStep(WorldPoint point, double? arrow, SeatMotion motion, long now, double tolerance = 1.5)
        {
            double offset = CrossTrack(point);
            double remaining = point.DistanceTo(end);
            if (motion != SeatMotion.Normal || now < retryAfter || remaining <= 4 ||
                Math.Abs(offset) < tolerance || arrow is not double facing ||
                Math.Abs(SeatVision.AngleDifference(bearing, facing)) > 15)
            {
                pendingSide = 0;
                return null;
            }
            int side = Math.Sign(offset);
            if (side != pendingSide || now - observedAt > 850)
            {
                pendingSide = side;
                observedAt = now;
                return null;
            }
            if (now - observedAt < 80) return null;
            pendingSide = 0;
            retryAfter = now + 900;
            return side > 0 ? "A" : "D";
        }

        internal double CorridorHeading(WorldPoint point)
        {
            // Look ahead only a few strides so that a distant target does
            // not hide drift towards an edge of the walkway.
            double distance = point.DistanceTo(end);
            if (distance < 6) return TargetHeading(point, end);
            return bearing - Math.Atan2(CrossTrack(point), 3.8) * 180 / Math.PI;
        }

        internal string? ReturnSide(WorldPoint point, double camera)
        {
            var cross = CrossTrack(point);
            if (Math.Abs(cross) < 0.45 || Math.Abs(SeatVision.AngleDifference(bearing, camera)) > 45) return null;
            return cross > 0 ? "A" : "D";
        }

        internal bool OnPlatform(WorldPoint point, double? arrow, SeatMotion motion)
        {
            if (motion == SeatMotion.Flying) return false;
            climbing = motion == SeatMotion.Climbing ? climbing + 1 : 0;
            double distance = point.DistanceTo(end);
            best = Math.Min(best, distance);
            double lateral = Math.Abs(CrossTrack(point));
            // Allow for map quantization and the launch tolerance on long segments.
            double turn = arrow is double facing ? SeatVision.AngleDifference(facing, bearing) : 0;
            bool returning = length > 50 && Math.Abs(turn) <= 60 && CrossTrack(point) * turn < 0;
            bool wrongWay = !returning && Math.Abs(turn) > 30;
            // A large cross-track error plus a conflicting actor heading is
            // enough to release W without waiting for another sample.
            if (wrongWay && lateral > 2.4) return false;
            bool outside = lateral > 1.7 + start.DistanceTo(point) * 0.035 ||
                lateral > 1.2 && wrongWay || distance > best + 1.5;
            deviating = outside ? deviating + 1 : 0;
            return climbing < 2 && deviating < 2;
        }
    }

    private static bool TryPlatformAxis(WorldPoint origin, WorldPoint point, WorldPoint target, double arrow) =>
        origin.DistanceTo(point) is >= 1.35 and <= 2.8 &&
        Math.Abs(SeatVision.AngleDifference(TargetHeading(origin, point), arrow)) <= 26 &&
        Math.Abs(SeatVision.AngleDifference(TargetHeading(point, target), arrow)) is > 8 and < 135;

    private async Task WalkPlatformAsync(SeatWaypoint previous, SeatWaypoint node, SeatMovement movement)
    {
        movement.Stop();
        try
        {
            if (previous.DirectGlide)
            {
                // A missing wing icon alone does not mean the landing has settled.
                Shots?.Stage("landing-settle");
                var watch = Stopwatch.StartNew();
                WorldPoint? prior = null;
                while (true)
                {
                    await Task.Delay(140, _ct);
                    var pose = await ReadPositionAsync();
                    bool grounded = pose.Motion == SeatMotion.Normal && pose.Point.DistanceTo(previous.Point) <= 4;
                    if (grounded && prior is { } at && at.DistanceTo(pose.Point) <= 0.9) break;
                    if (watch.ElapsedMilliseconds >= 2400)
                        throw new NavigationFailure("权杖厅落点未稳定，已停止前进");
                    prior = grounded ? pose.Point : null;
                }
                await Task.Delay(330, _ct);
            }
            // An orientation immediately preceding this leg has already aimed
            // the camera. Other corners need their own turn before pressing W.
            if (previous.Type != "orientation" || previous.Point != node.Point)
            {
                if (!previous.DirectGlide) await Task.Delay(240, _ct);
                Shots?.Stage("platform-turn");
                SoloProgress?.Invoke($"节点 {node.Id} · 对准平台路线");
                await FaceAsync(node.Point, groundOnly: true);
            }
            Shots?.Stage("platform-walk");
            var start = _lastPosition ?? throw new NavigationFailure("小地图定位失败或坐标跳变");
            var leg = new PlatformLeg(start, node.Point);
            bool launchChecked = false;
            bool longHall = node.Mode == "run" && node.Action == "combat_script" &&
                previous.Point.DistanceTo(node.Point) > 50;
            // Collision clearance belongs to the recorded lane, not to
            // the edge of the previous node's arrival circle.
            var lane = longHall ? new PlatformLeg(previous.Point, node.Point) : null;
            bool passedPost = false;
            double? inputAxis = null, chord = null;
            WorldPoint chordStart = start;
            var elapsed = Stopwatch.StartNew();
            double best = start.DistanceTo(node.Point);
            long progress = 0;
            int inside = 0;
            double radius = Transit(node) ? 3 : 2.6;
            long paused = 0;
            while (elapsed.ElapsedMilliseconds < 30000 + paused)
            {
                var pose = await ReadPositionAsync(false, movement, node.Point, radius);
                paused = Math.Min(30000, paused + pose.WaitMs);
                if (movement.RecoverFromStall()) { inside = 0; continue; }
                double distance = pose.Point.DistanceTo(node.Point);
                Shots?.Pose(pose.Point, pose.Arrow, distance, movement.Keys);
                // After landing, the camera can ignore a turn while the actor
                // is still braking. Measure W before sprinting towards a ledge.
                if (!launchChecked && movement.Advancing && pose.Motion == SeatMotion.Normal &&
                    start.DistanceTo(pose.Point) >= (longHall ? 3.8 : 1.35) && pose.Arrow is double firstAxis)
                {
                    launchChecked = true;
                    double error = SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), firstAxis);
                    if (longHall && start.DistanceTo(pose.Point) <= 6 &&
                        Math.Abs(SeatVision.AngleDifference(TargetHeading(start, pose.Point), firstAxis)) <= 18 &&
                        Math.Abs(error) is > 10 and < 55)
                    {
                        movement.Stop();
                        Shots?.Stage("platform-bearing");
                        _bearing.Reset(firstAxis);
                        await TurnAsync(error, hall: true);
                        await Task.Delay(135, _ct);
                        progress = elapsed.ElapsedMilliseconds;
                        continue;
                    }
                    if (TryPlatformAxis(start, pose.Point, node.Point, firstAxis))
                    {
                        movement.Stop();
                        Shots?.Stage("platform-aim");
                        _bearing.Reset(firstAxis);
                        inputAxis = firstAxis;
                        chordStart = pose.Point;
                        await Task.Delay(100, _ct);
                        start = pose.Point;
                        leg = new PlatformLeg(start, node.Point);
                        progress = elapsed.ElapsedMilliseconds;
                        continue;
                    }
                }
                // Intentional lateral keys can temporarily turn the arrow by 45°.
                // Keep checking measured drift and climbing throughout.
                var guard = lane != null && start.DistanceTo(pose.Point) >= 4 ? lane : leg;
                if (!guard.OnPlatform(pose.Point, inputAxis != null ||
                    longHall && distance > 58 && Math.Abs(pose.Point.X - node.Point.X) < 2.4
                        ? null : pose.Arrow, pose.Motion))
                    throw new NavigationFailure("权杖厅偏离平台路线，已停止前进");
                if (distance <= radius && pose.Motion == SeatMotion.Normal)
                {
                    movement.Stop();
                    if (++inside >= 2)
                    {
                        if (inputAxis != null) _bearing.Reset();
                        return;
                    }
                    await Task.Delay(90, _ct);
                    continue;
                }
                if (inside > 0 && distance > radius + 0.8)
                    throw new NavigationFailure("权杖厅偏离平台路线，已停止前进");
                inside = 0;
                progress += pose.WaitMs;
                if (distance < best - 0.9) { best = distance; progress = elapsed.ElapsedMilliseconds; }
                if (elapsed.ElapsedMilliseconds - progress > 2200)
                    throw new NavigationFailure("移动无进展，权杖厅平台已停止前进", stuck: true);
                _ct.ThrowIfCancellationRequested();
                // Only the reviewed hall route's final run needs this. Keep W
                // down and release the lateral key before the camera follows it.
                string? side = inputAxis == null && movement.Advancing
                    ? lane?.SideStep(pose.Point, pose.Arrow, pose.Motion, elapsed.ElapsedMilliseconds, 0.95) : null;
                if (lane != null && !passedPost && inputAxis == null && movement.Advancing &&
                    distance is > 38 and < 45 && pose.Motion == SeatMotion.Normal &&
                    elapsed.ElapsedMilliseconds - progress > 650 && pose.Arrow is double facing &&
                    Math.Abs(SeatVision.AngleDifference(facing, 270)) <= 12)
                {
                    passedPost = true;
                    Shots?.Stage("platform-post");
                    movement.Hold("W", pose.Point.X > node.Point.X ? "D" : "A", false);
                    await Task.Delay(270, _ct);
                    movement.HoldForward(node.Mode, distance, Environment.TickCount64);
                    progress = elapsed.ElapsedMilliseconds;
                    continue;
                }
                if (side != null)
                {
                    movement.HoldTravel("W", side, node.Mode, distance, Environment.TickCount64);
                    await Task.Delay(150, _ct);
                }
                if (inputAxis is double axis)
                {
                    if (chord is double held && chordStart.DistanceTo(pose.Point) >= 2.5)
                    {
                        axis = MeasuredAxis(chordStart, pose.Point, pose.Arrow, held, axis);
                        inputAxis = axis;
                        chordStart = pose.Point;
                    }
                    var delta = SeatVision.AngleDifference((lane ?? leg).CorridorHeading(pose.Point), axis);
                    double chosen = TravelDirection(delta, distance, radius, chord);
                    if (chosen != chord) chordStart = pose.Point;
                    chord = chosen;
                    var (primary, secondary) = DirectionKeys(chosen);
                    movement.Hold(primary, secondary, false);
                }
                else if (!launchChecked) movement.Hold("W", null, false);
                else movement.HoldForward(node.Mode, distance, Environment.TickCount64);
            }
            throw new NavigationFailure("路线节点移动时间已用完", stuck: true);
        }
        finally { movement.Stop(); }
    }

    // Near the lip a small lateral offset exaggerates the target bearing.
    // Preserve momentum only if the current line still crosses the arrival circle.
    private static bool JumpAligned(double difference, double distance) =>
        Math.Abs(difference) <= 22 && distance * Math.Abs(Math.Sin(difference * Math.PI / 180)) <= 2.0;

    // Only predict when to release W. Arrival, actions and pickup always
    // require fresh map fixes. Ignore small single-pixel jumps and stale frames.
    private sealed class GroundApproach
    {
        private WorldPoint? origin;
        private long since;
        private double? speed;
        private double bearing;
        private bool used;

        internal bool Brake(WorldPoint point, double? arrow, long now, WorldPoint goal,
            double radius, bool straight)
        {
            if (used) return false;
            if (!straight || arrow is not double facing)
            {
                origin = null;
                speed = null;
                return false;
            }
            if (origin is not { } start || now - since > 350 ||
                Math.Abs(SeatVision.AngleDifference(facing, bearing)) > 12)
            {
                origin = point;
                since = now;
                bearing = facing;
                speed = null;
                return false;
            }
            long elapsed = now - since;
            if (elapsed < 120) return false;
            double traveled = point.DistanceTo(start);
            double current = traveled * 1000 / elapsed;
            double? prior = speed;
            origin = point;
            since = now;
            bearing = facing;
            if (traveled < 0.65 || current is < 2 or > 15 ||
                Math.Abs(SeatVision.AngleDifference(TargetHeading(start, point), facing)) > 24)
            {
                speed = null;
                return false;
            }
            speed = current;
            if (prior is not double previous || Math.Max(previous, current) > Math.Min(previous, current) * 2)
                return false;
            double lead = Math.Min(1.1, (previous + current) * 0.05);
            var (sin, cos) = Math.SinCos(facing * Math.PI / 180);
            var predicted = new WorldPoint(point.X - lead * cos, point.Y - lead * sin);
            if (point.DistanceTo(goal) <= radius || predicted.DistanceTo(goal) > radius - 0.1)
                return false;
            used = true;
            return true;
        }
    }

    private static readonly WorldPoint SnowLaunch = new(3061, 9402);
    private static readonly WorldPoint SnowGlide = new(3041.11, 9391.18);

    // One continuously measured diagonal from the actual spawn to the lip.
    // Keep custom scripts, all flight commands and both rendezvous intact.
    private static SeatWaypoint[] SimplifySnowApproach(SeatWaypoint[] nodes)
    {
        if (nodes.Length < 16 || nodes[10] is not { Id: 11, Type: "teleport" } ||
            nodes[10].Point.DistanceTo(new(3056.45,9414.49)) >= .1 ||
            nodes[11] is not { Id: 12, Type: "path", Mode: "dash", Action: "" } ||
            !Transit(nodes[11]) || nodes[11].Point.DistanceTo(new(3059.31,9416.48)) >= .1 ||
            nodes[12] is not { Id: 13, Type: "orientation", Mode: "walk", Action: "combat_script", SyncPoint: "" } ||
            nodes[12].Point.DistanceTo(new(3063.35,9397.88)) >= .1 ||
            !nodes[12].Commands.SequenceEqual(SeatRoute.Compile(
                "keydown(w),wait(0.3),dash,wait(0.4),dash,wait(1),dash,keyup(w),wait(0.7)", "")) ||
            nodes[13] is not { Id: 14, Mode: "fly", Type: "path", Action: "combat_script", SyncPoint: "" } ||
            nodes[13].Point.DistanceTo(SnowGlide) >= .1 ||
            !nodes[13].Commands.SequenceEqual(SeatRoute.Compile("wait(0.4),j,wait(1.2),j", "")) ||
            nodes[14] is not { Id: 15, Mode: "fly", Action: "stop_flying" })
            return nodes;
        return [..nodes[..11], nodes[11] with { Point = SnowLaunch }, ..nodes[13..]];
    }

    private static readonly WorldPoint RackTop = new(2686.4, 9324.0);
    private static readonly WorldPoint RackAisle = new(2682.0, 9329.2);
    private static readonly WorldPoint IceBend = new(2684.0, 9397.4);

    // Reviewed right-hand passage around the ice. A diagonal from the old
    // start clips the ice, but going too far east runs off the platform.
    private static WorldPoint IcePassAim(WorldPoint here, WorldPoint goal)
    {
        double eastLimit = 2687.4 + Math.Max(0, 9396.3 - here.Y);
        if (here.X >= eastLimit - .25)
            return new(here.X - .9, here.Y - 2.8);
        if (here.X < 2686 && here.Y > 9394.5) return new(2686.7, 9396.0);
        if (here.X < 2689 && here.Y > 9392.5) return new(2689.7, 9393.5);
        return goal;
    }

    // Keep the turn on the open street side of the lamp and the railing.
    // Do not move action, synchronization or takeoff points.
    private static void ApplyStreetGuides(SeatWaypoint[] nodes)
    {
        if (nodes.Length >= 6 && WestLedge(nodes[3], nodes[4]) &&
            nodes[2] is { Type: "orientation", Commands: [{ Name: "keydown", Key: "W" },
                { Name: "wait" }, { Name: "click", Key: "right" }, { Name: "keyup", Key: "W" }, { Name: "wait" }] })
        {
            // Drop onto the lower deck with a bounded walk. The old climb
            // point lay past the pot and aimed directly at the outside rail.
            nodes[2] = nodes[2] with { Commands = [new("keydown","W"), new("wait", A: 620),
                new("keyup","W"), new("wait", A: 1000)] };
            nodes[4] = nodes[4] with { Mode = "walk" };
            if (WaitAtSamePot(nodes[4], nodes[5])) nodes[5] = nodes[5] with { Mode = "walk" };
        }
        // 07: square up to the low wall between the buttress and ice.
        if (nodes.Length >= 10 && WestBoulderRoute(nodes[6], nodes[7]) &&
            nodes[8] is { Id: 9, Mode: "jump", Action: "" } && Transit(nodes[8]) &&
            nodes[8].Point.DistanceTo(new(2764.34, 9410.79)) < 0.1 &&
            nodes[9].Point.DistanceTo(new(2765.60, 9403.01)) < 0.1)
            {
            nodes[7] = nodes[7] with { Point = WestRunUp };
            nodes[8] = nodes[8] with { Point = WestRail };
        }

        if (nodes.Length > 7 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[6] is { Id: 7, Type: "path", Mode: "dash", Action: "", SyncPoint: "", Commands.Count: 0 } &&
            nodes[6].Point.DistanceTo(new(2661.71, 9454.07)) < 0.1 &&
            nodes[7].Point.DistanceTo(new(2665.95, 9440.75)) < 0.1)
            nodes[6] = nodes[6] with { Point = new(2666.6, 9454.2) };

        if (nodes.Length > 10 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[9] is { Id: 10, Type: "path", Mode: "dash", Action: "", SyncPoint: "", Commands.Count: 0 } &&
            nodes[9].Point.DistanceTo(new(2648.26, 9458.00)) < 0.1 &&
            nodes[10].Point.DistanceTo(new(2650.89, 9440.04)) < 0.1)
        {
            // The original stair base is inside the two posts.
            if (Transit(nodes[10])) nodes[10] = nodes[10] with { Point = new(2649.2, 9440.04) };
        }

        if (nodes.Length >= 23 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[20] is { Id: 21, Mode: "dash" } && Transit(nodes[20]) &&
            nodes[20].Point.DistanceTo(new(2684.26, 9395.89)) < .1 &&
            nodes[21] is { Id: 22, Mode: "jump" } && Transit(nodes[21]) &&
            nodes[21].Point.DistanceTo(new(2694.03, 9388.98)) < .1 &&
            nodes[22].Point.DistanceTo(new(2695.67, 9386.13)) < .1)
            nodes[20] = nodes[20] with { Point = IceBend };

        // The pot is on top of the wooden stand. Approach from the
        // crate side, climb the face and step onto the platform.
        if (nodes.Length >= 30 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[27] is { Id: 28, Mode: "walk", Action: "" } && Transit(nodes[27]) &&
            nodes[28] is { Id: 29, Mode: "jump", Action: "" } && Transit(nodes[28]) &&
            nodes[27].Point.DistanceTo(new(2692.87, 9324.99)) < 0.1 &&
            nodes[28].Point.DistanceTo(new(2686.83, 9323.70)) < 0.1 &&
            nodes[29].Point.DistanceTo(new(2682.94, 9324.75)) < 0.1)
        {
            nodes[27] = nodes[27] with { Point = new(2692.3, 9324.6) };
            nodes[28] = nodes[28] with { Point = RackTop };
        }

        // Leave the glider above the open snow. The old point can put
        // the actor under the west overhang, facing into the rock.
        if (nodes.Length >= 16 && nodes[14] is { Id: 15, Mode: "fly", Action: "stop_flying" } &&
            nodes[13].Point.DistanceTo(new(3041.11,9391.18)) < .1 &&
            nodes[14].Point.DistanceTo(new(3025.75,9384.50)) < .1 &&
            nodes[15].Point.DistanceTo(new(3028.24,9377.12)) < .1)
            nodes[14] = nodes[14] with { Point = SnowGlideAim };

        // Turn over the gap before the opposite wall catches the glider.
        if (nodes.Length > 16 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[15] is { Id: 16, Mode: "fly", Action: "" } && Transit(nodes[15]) &&
            nodes[16] is { Id: 17, Mode: "fly" } && Transit(nodes[16]) &&
            nodes[15].Point.DistanceTo(new(2686.36, 9446.03)) < 0.1 &&
            nodes[16].Point.DistanceTo(new(2675.66, 9440.67)) < 0.1)
        {
            nodes[15] = nodes[15] with { Point = new(2682.7, 9452.2) };
            nodes[16] = nodes[16] with { Point = new(2682.5, 9440.7) };
        }
    }

    // 08: the east gate's ice spur catches the runner at (2725, 9477)
    // if forward is held while turning out of the first fight.
    private static bool IsIceGate(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 5, Type: "path", Mode: "dash" } && to is { Id: 6, Type: "path", Mode: "dash" } &&
        from.Point.DistanceTo(new(2736.07, 9487.57)) < 0.1 && to.Point.DistanceTo(new(2671.76, 9461.88)) < 0.1;

    private static bool DoorJumpAligned(WorldPoint entry, WorldPoint exit, WorldPoint point, double? arrow) =>
        arrow is double moving && point.DistanceTo(exit) <= entry.DistanceTo(exit) + 1 &&
        (Math.Abs(SeatVision.AngleDifference(TargetHeading(entry, exit), moving)) <= 23 ||
         Math.Abs(SeatVision.AngleDifference(TargetHeading(point, exit), moving)) <= 25);

    // 07 crosses a ridge immediately before the first pot. The rail is
    // only one running step beyond the target.
    private static bool WestLedge(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 4, Type: "path", Mode: "climb" } && from.Point.DistanceTo(new(2803.67, 9461.35)) < 0.1 &&
        to is { Id: 5, Type: "target", SyncPoint: "fight_1" } && to.Point.DistanceTo(new(2801.74, 9463.41)) < 0.1;

    private static readonly WorldPoint StairOpening = new(2654.6,9452.15);
    // Hold the open strip until past the stair post. Turning directly to
    // the foot from the lip makes the wall catch the character mid-jump.
    private static WorldPoint StairApproachAim(WorldPoint here) =>
        here.X > 2656 ? StairOpening :
        here.X > 2651.9 ? new(2651.0,9452.2) : EastStairEntry;
    private static readonly WorldPoint EastLampPass = new(2753,9474.2);
    private static readonly WorldPoint SnowDoor = new(2971.2,9402.55);
    private static readonly WorldPoint RailExit = new(2666.6, 9458.8);
    private static readonly WorldPoint WestRunUp = new(2761.9, 9417.7);
    private static readonly WorldPoint WestRail = new(2764.7, 9411.5);
    private static readonly WorldPoint WestPass = new(2771.3, 9428.3);
    private static bool WestBoulder(SeatWaypoint? from, SeatWaypoint to, WorldPoint? here) =>
        (WestBoulderRoute(from, to) || (to.Point == WestRunUp || to.Point == WestApproach) && from is { Id: 7, Type: "teleport" }) && here is { X: > 2770, Y: > 9432.5 };

    private static bool WestBoulderRoute(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 7, Type: "teleport" } && from.Point.DistanceTo(new(2763.76, 9453.85)) < 0.1 &&
        to is { Id: 8, Mode: "dash" } && Transit(to) && to.Point.DistanceTo(new(2760.33, 9417.90)) < 0.1;

    private static bool IsNarrowDoor(SeatWaypoint? from, SeatWaypoint? to) =>
        from is { Id: 6, Type: "target", Mode: "walk" } && to is { Id: 7, Type: "path", Mode: "jump" } &&
        from.Point.DistanceTo(new(2966.94, 9402.73)) < 0.1 && to.Point.DistanceTo(new(2972.59, 9400.14)) < 0.1;

    // 09: the straight line from the near edge of the arrival circle
    // clips the pillar. Use the observed open side until the runner clears it.
    private static bool IsPillarExit(SeatWaypoint? from, SeatWaypoint? to) =>
        from is { Type: "path", Mode: "jump", Id: 6 } && to is { Type: "path", Mode: "dash", Id: 7 } &&
        from.Point.DistanceTo(new(2436.29, 9253.18)) < 0.1 && to.Point.DistanceTo(new(2470.21, 9279.65)) < 0.1;

    private async Task ClearPillarAsync(SeatMovement movement)
    {
        movement.Stop();
        _bearing.Reset();
        Shots?.Stage("ledge-align");
        var start = await ReadPositionAsync(heading: true, checkpoint: true);
        WorldPoint guide = new(2437.5, 9255.3);
        double distance = start.Point.DistanceTo(guide);
        if (start.Motion != SeatMotion.Normal || distance is < 1.4 or > 8) return;
        double difference = SeatVision.AngleDifference(TargetHeading(start.Point, guide), start.Forward!.Value);
        if (Math.Abs(difference) > 5) await TurnAsync(difference);
        long until = Environment.TickCount64 + 1600;
        try
        {
            while (Environment.TickCount64 < until)
            {
                movement.Hold("W", null, false);
                var pose = await ReadPositionAsync(false, movement, guide);
                if (pose.Motion != SeatMotion.Normal || pose.WaitMs > 0 || !movement.Moving ||
                    pose.Point.DistanceTo(guide) <= 1.4 || pose.Point.DistanceTo(guide) > distance + 0.8 ||
                    pose.Point.Y >= guide.Y) break;
            }
        }
        finally { movement.Stop(); }
        // Do not use this short approach as the heading of the long dash.
        if (_bearing.NeedsConfirmation) _bearing.Reset();
    }

    private async Task BypassObstacleAsync(SeatWaypoint node, SeatMovement movement, Pose blocked,
        double facing, int attempt)
    {
        var ground = await ReadPositionAsync();
        if (ground.Motion != SeatMotion.Normal || ground.Point.DistanceTo(blocked.Point) > 1.5 ||
            ground.Point.DistanceTo(node.Point) <= 4) return;
        double relative = SeatVision.AngleDifference(TargetHeading(ground.Point, node.Point), facing);
        string side = relative > 0 ? "D" : "A";
        if (attempt == 1)
        {
            var (first, second) = DirectionKeys(relative);
            Shots?.Stage("obstacle-jump");
            _ct.ThrowIfCancellationRequested();
            movement.Hold(first, second, false);
            try
            {
                _game.Press("SPACE");
                await Task.Delay(360, _ct);
            }
            finally { movement.Stop(); }
            await Task.Delay(310, _ct);
            var after = await ReadPositionAsync();
            if (after.Motion != SeatMotion.Normal || after.Point.DistanceTo(ground.Point) > 1.5 ||
                after.Point.DistanceTo(node.Point) <= 4) return;
        }
        // Step across on the first attempt. If still pinned, back out on
        // the other diagonal. Never carry a recovery chord into the next fix.
        _ct.ThrowIfCancellationRequested();
        Shots?.Stage(attempt == 1 ? "obstacle-side" : "obstacle-back");
        if (attempt == 1) movement.Hold(side, null, false);
        else movement.Hold("S", side == "A" ? "D" : "A", false);
        try { await Task.Delay(attempt == 1 ? 340 : 270, _ct); }
        finally { movement.Stop(); }
    }

    private static bool CanStepAroundPot(SeatWaypoint node, SeatMotion motion, double distance) =>
        node is { Type: "target", Mode: "dash" or "run" or "walk", Action: "combat_script" } &&
        node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) && motion == SeatMotion.Normal && distance > 4;

    private static WorldPoint StairBearingPoint(SeatWaypoint node, WorldPoint here) =>
        node.Id == 12 && here.X < 2658.5 ? new(2659.5, 9439.8) :
        node.Id == 13 && here.Y < 9449.0 ? new(2660.3, 9451.5) : node.Point;

    private static double EscapeHeading(SeatWaypoint node, WorldPoint here, double? normal, int attempt)
    {
        // Fixed lanes recorded from the route, never inferred from scenery.
        if (node.Id == 30 && node.Point.DistanceTo(new(2682.94, 9324.75)) < 0.1)
            return here.X > 2686 ? 0 : 270;
        if (node.Id == 11 && node.Point.DistanceTo(new(2649.2, 9440.04)) < 0.1)
            return here.X > 2650 ? 0 : 90;
        if (node.Id == 12 && node.Point.DistanceTo(new(2663.04, 9442.36)) < 0.1)
            return here.Y > 9442 ? 90 : 180;
        if (node.Point == RailExit) return 270;
        double goal = TargetHeading(here, node.Point);
        if (normal is not double face) return goal + (attempt % 2 == 1 ? 90 : -90);
        double diff = SeatVision.AngleDifference(goal, face);
        if (Math.Abs(diff) > 115) return goal;
        int side = diff >= 0 ? 1 : -1;
        return face + side * (attempt % 2 == 1 ? 110 : -110);
    }

    private static bool PreciseApproach(SeatWaypoint node, SeatWaypoint? next) =>
        node.Type == "target" && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) ||
        Transit(node) && node.Mode == "dash" && next is { Type: "path", Mode: "walk" or "fly" };

    // A second barrier at the same pot keeps its script and loot rendezvous.
    // It does not require a second precision approach during the skill animation.
    private static bool WaitAtSamePot(SeatWaypoint? previous, SeatWaypoint node) =>
        previous is { Type: "target", Action: "combat_script" } &&
        node is { Type: "target", Action: "combat_script", Commands: [{ Name: "wait" }] } &&
        previous.Point == node.Point && previous.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);

    private async Task MoveAsync(SeatWaypoint node, bool approach, SeatMovement movement, SeatWaypoint? next,
        SeatWaypoint? previous = null, bool alignStart = false)
    {
        if (IsPotRoute && node.Point != WestApproach && WestBoulder(previous, node, _lastPosition))
        {
            // Pass the observed rock at (2766.5, 9432.5) on the open side.
            // Keep the original jump approach and point IDs.
            Shots?.Stage("west-pass");
            await MoveAsync(node with { Point = WestPass }, false, movement, node, alignStart: true);
            Shots?.Stage("node-8");
            alignStart = !movement.Advancing;
        }
        if (InspectBundledPots && previous?.Point == WestFace && node.Id == 10 &&
            _lastPosition is { X: < 2765.8, Y: > 9407.5 })
        {
            // The direct chord from the lip intersects the barrel and crates.
            // Line up with the open strip on their right before turning in.
            Shots?.Stage("west-aisle");
            var pass = new SeatWaypoint(10,WestAisle,"path","walk","","",0,[]);
            await MoveAsync(pass,false,movement,node);
        }
        if (IsPotRoute && previous?.Point == WestRail && node.Id == 10 &&
            node.Point.DistanceTo(new(2765.60, 9403.01)) < 0.1 && _lastPosition is { Y: > 9408 })
        {
            // Cross the rail before steering around the stack of crates.
            var pass = new SeatWaypoint(10, new(2769.0, 9406.9),
                "path", "walk", "", "", 0, []);
            if (!InspectBundledPots)
            {
                movement.Stop();
                _bearing.Reset();
            }
            await MoveAsync(pass, false, movement, InspectBundledPots ? node : null);
            if (!InspectBundledPots) _bearing.Reset();
        }
        bool insideRoof = InspectBundledPots && node.Point == RoofInside;
        if (insideRoof && previous?.Point == RoofDeck)
        {
            await CrossSecondRoofAsync(movement);
            return;
        }
        if (IsPotRoute && node.Id == 18 && (node.Point.DistanceTo(new(2663.73, 9425.98)) < 0.1 || insideRoof) &&
            _lastPosition is { X: > 2677, Y: > 9436 })
        {
            // Jump the low lip at the end of the boards before turning.
            var ridge = new SeatWaypoint(18, new(2673.5, 9439.3), "path", "jump", "", "", 0, []);
            await MoveAsync(ridge, false, movement, node);
        }
        if (InspectBundledPots && node.Point == RackPlatform && previous?.Point == RackRunUp)
        {
            // Prefer the right board. The neighbouring crate is also a
            // usable foothold after a collision, never a required detour.
            Overlay?.Log("木架右侧木板，直上平台");
            Shots?.Stage("rack-board");
            await MoveAsync(node with { Point = RackCrate }, false, movement, null);
            movement.Stop();
            await Task.Delay(185, _ct);
            if (_lastPosition is WorldPoint board && RackSafe(board))
            {
                await VerifyRackSurfaceAsync();
                return;
            }
            Overlay?.Log("木架第二跳，落到板面内侧");
            Shots?.Stage("rack-platform");
        }
        if (InspectBundledPots && previous?.Point == RackPlatform && node.Id == 30)
        {
            await VerifyRackSurfaceAsync();
            Overlay?.Log("已到板面内侧，向前靠近罐点");
        }
        if (IsPotRoute && node.Id == 31 && node.Point.DistanceTo(new(2662.08, 9341.50)) < 0.1 &&
            previous?.Point.DistanceTo(new(2682.94, 9324.75)) < 0.1 && _lastPosition is { Y: < 9329 })
        {
            // Clear the timber rack before going west down the aisle.
            if (InspectBundledPots)
            {
                await VerifyRackSurfaceAsync();
                await JumpRackDoorAsync(movement);
            }
            else
            {
                Overlay?.Log("转向门口，进入中间通道");
                Shots?.Stage("rack-exit");
                var exit = new SeatWaypoint(31, new(2682.8,9329.1), "path", "jump", "", "", 0, []);
                await MoveAsync(exit, false, movement, null);
            }
            Shots?.Stage("node-31");
        }
        if (IsPotRoute && !InspectBundledPots && node.Id == 10 &&
            node.Point.DistanceTo(new(2648.26, 9458.0)) < .1 &&
            previous?.Point.DistanceTo(new(2665.95, 9440.75)) < 0.1 &&
            _lastPosition is { Y: < 9448 })
        {
            // Step back out of the row of pots before crossing the street.
            // The passage is open to the south of the rail.
            Shots?.Stage("rail-exit");
            var exit = new SeatWaypoint(node.Id, RailExit, "path", "walk", "", "", 0, []);
            await MoveAsync(exit, false, movement, null);
            Shots?.Stage("node-10");
        }
        if (IsPotRoute && IsIceGate(previous, node))
        {
            bool throughGate = InspectBundledPots && movement.Moving && _bearing.Forward.HasValue && !_bearing.NeedsConfirmation;
            if (!throughGate)
            {
                movement.Stop();
                _bearing.Reset();
            }
            Shots?.Stage("ice-gate");
            var guide = new SeatWaypoint(node.Id, InspectBundledPots ? GateGround : new(2720.5, 9486.5), "path", "dash", "", "", 0, []);
            await MoveAsync(guide, false, movement, node, alignStart: !InspectBundledPots && !throughGate);
            if (SoloPots && (!GuardedSolo || InspectBundledPots) && CurrentShield != null)
            {
                await ShieldAsync(guide, movement);
                _bearing.Reset();
                ShieldBoundary(7);
            }
            if (InspectBundledPots && next?.Point == DoorCenter)
            {
                await RunStraightGroundAsync(movement, DoorFoot);
                return;
            }
            Shots?.Stage("node-6");
        }
        var watch = Stopwatch.StartNew();
        var lastProgress = Stopwatch.StartNew();
        var potProgress = IsPotRoute ? new SoloMovementProgress() : null;
        var impulse = Stopwatch.StartNew();
        bool firstJump = true;
        bool crateAligned = false;
        int rackRealignments = 0;
        int lipChecks = 0;
        bool climbedOnJump = false;
        bool lamp = IsPotRoute && previous?.Point.DistanceTo(new(2990.72,9377.06)) < .1 &&
            node.Id == 9 && node.Point.DistanceTo(new(3048.73,9374.48)) < .1;
        var best = double.PositiveInfinity;
        int recovery = _recoveries, initial = _recoveries;
        var inRange = 0;
        bool checkpoint = true, recentered = false;
        bool doorEntry = IsPotRoute && IsNarrowDoor(node, next);
        bool eastFirstPot = InspectBundledPots && node.Id == 3 && previous?.Point.DistanceTo(new(2744.16,9477.71)) < .1 &&
            node.Point.DistanceTo(new(2737.12,9492.14)) < .1;
        bool clearedStone = false;
        bool rackLanding = IsPotRoute && node.Id == 30 && node.Point.DistanceTo(new(2682.94, 9324.75)) < 0.1;
        bool eastTurn = rackLanding || IsPotRoute && (
            node.Id == 13 && node.Point.DistanceTo(new(2650.63, 9459.62)) < 0.1 ||
            node.Id == 28 && node.Point.DistanceTo(new(2692.3, 9324.6)) < 0.1 ||
            node.Id == 31 && (node.Point == RackAisle ||
            node.Point.DistanceTo(new(2662.08, 9341.50)) < 0.1) ||
            node.Id == 33 && node.Point.DistanceTo(new(2666.12, 9339.06)) < 0.1 ||
            node.Id == 34 && node.Point.DistanceTo(new(2666.48, 9324.33)) < 0.1);
        bool westFace = InspectBundledPots && previous?.Point == WestApproach && node.Point == WestFace;
        bool snowDoor = InspectBundledPots && IsNarrowDoor(previous, node);
        bool alignJump = westFace || IsPotRoute && previous?.Point == WestRunUp && node.Point == WestRail || IsPotRoute && IsNarrowDoor(previous, node);
        long? doorRunAt = null;
        bool doorExit = IsPotRoute && previous is { Id: 4, Type: "target" } &&
            node is { Id: 5, Mode: "dash" } && next?.Point.DistanceTo(new(2966.94, 9402.73)) < 0.1 &&
            node.Point.DistanceTo(new(2962.65, 9403.55)) < 0.1;
        bool innerRecovery = false;
        bool steppedUp = false;
        bool inspectionStairs = InspectBundledPots && (node.Point == EastStairEntry || node.Point == EastStairTurn);
        bool stairEntry = IsPotRoute && (node.Id == 10 && node.Point.DistanceTo(new(2648.26, 9458.0)) < 0.1 ||
            node.Id == 11 && node.Point.DistanceTo(new(2649.2, 9440.04)) < 0.1 || inspectionStairs);
        bool stairTop = IsPotRoute && node.Id == 12 && node.Point.DistanceTo(new(2663.04, 9442.36)) < 0.1;
        bool aboveStairs = IsPotRoute && node.Id == 13 && node.Point.DistanceTo(new(2650.63, 9459.62)) < 0.1;
        bool stairs = IsPotRoute && (stairEntry || node.Point == RailExit ||
            node.Id == 11 && node.Point.DistanceTo(new(2649.2, 9440.04)) < 0.1 ||
            node.Id == 12 && node.Point.DistanceTo(new(2663.04, 9442.36)) < 0.1);
        bool platformWalk = IsPotRoute && previous is { Id: 15, Action: "stop_flying" } &&
            node is { Id: 16, Mode: "walk" } && node.Point.DistanceTo(new(3028.24, 9377.12)) < 0.1;
        bool eastExit = IsPotRoute && node is { Id: 15, Mode: "dash" } &&
            node.Point.DistanceTo(new(2664.83, 9456.67)) < 0.1;
        bool eastRoof = IsPotRoute && node.Id == 18 &&
            (node.Point.DistanceTo(new(2663.73, 9425.98)) < 0.1 || insideRoof);
        bool refresh = InspectBundledPots && GuardedSolo && CurrentShield != null &&
            (node.Point == EastStairEntry || node.Id == 13);
        bool climbingRoof = false;
        bool directRoof = InspectBundledPots && (node.Point == RoofFlight || node.Point == RoofDeck);
        bool roofApproach = IsPotRoute && node.Id == 17 && node.Point.DistanceTo(new(2682.5, 9440.7)) < 0.1;
        bool roofLanded = false;
        bool snowStart = IsPotRoute && node.Point == SnowLaunch && previous?.Type == "teleport";
        bool snowFlight = IsPotRoute && previous?.Point == SnowLaunch && node.Id == 14 && node.Mode == "fly" &&
            node.Point.DistanceTo(SnowGlide) < .1;
        bool airCorner = directRoof || snowFlight || IsPotRoute && node is { Id: 16, Mode: "fly" } && next?.Mode == "fly" &&
            node.Point.DistanceTo(new(2682.7, 9452.2)) < 0.1;
        bool northeastLanding = IsPotRoute && previous?.Action == "stop_flying" &&
            (node.Id == 3 && node.Point.DistanceTo(new(2590.44,9392)) < .1 ||
             node.Id == 9 && node.Point.DistanceTo(new(2469.3,9291.45)) < .1);
        bool westLedge = IsPotRoute && WestLedge(previous, node);
        bool westEntry = IsPotRoute && (node.Point == WestRunUp || InspectBundledPots && node.Point == WestApproach);
        bool ridgeJump = IsPotRoute && node.Id == 18 && node.Point.DistanceTo(new(2673.5, 9439.3)) < 0.1;
        bool iceExit = IsPotRoute && node.Id == 21 && node.Point == IceBend;
        bool inspectionIce = InspectBundledPots && node.Point == IceLanding;
        bool icePass = IsPotRoute && previous?.Point == IceBend && node is { Id: 22, Mode: "jump" } &&
            (node.Point.DistanceTo(new(2694.03, 9388.98)) < .1 || inspectionIce);
        bool pastRack = IsPotRoute && node.Id == 31 && node.Point.DistanceTo(new(2662.08, 9341.50)) < .1;
        bool westTurn = IsPotRoute && node.Id == 10 && (InspectBundledPots ?
            node.Point == WestAisle || previous?.Point == WestFace :
            previous?.Point == WestRail || node.Point == new WorldPoint(2769.0, 9406.9));
        bool rackCrossing = IsPotRoute && (node.Point == RackTop || node.Point == RackAisle);
        bool inspectionRack = InspectBundledPots && (node.Point == RackCrate || node.Point == RackPlatform);
        bool rackRunUp = InspectBundledPots && node.Point == RackRunUp;
        var lane = IsPotRoute && node.Mode is "dash" or "walk" ? PotLane.Find(node.Id, previous?.Point, node.Point) : null;
        if (InspectBundledPots) lane = lane?.OpenRoad();
        bool enteringDoor = InspectBundledPots && node.Point == DoorCenter;
        bool keyCorner = enteringDoor || northeastLanding || snowStart || icePass || airCorner || lane != null || rackCrossing || inspectionRack || ridgeJump || westTurn || iceExit || platformWalk || doorExit || doorEntry || stairs || eastExit || eastRoof || eastTurn;
        bool keepGlideAxis = directRoof && node.Point == RoofDeck && previous?.Point == RoofFlight &&
            _bearing.Forward.HasValue && movement.Moving;
        if (alignJump || keyCorner && !keepGlideAxis && !((node.Point == EastStairEntry || node.Point == EastStairTurn) && movement.Moving && _bearing.Forward.HasValue && !_bearing.NeedsConfirmation) && !(lane != null && movement.Moving && _bearing.Forward.HasValue && !_bearing.NeedsConfirmation))
        {
            movement.Stop();
            _bearing.Reset();
        }
        if (InspectBundledPots && iceExit) await CrossIceRailAsync(movement);
        if (directRoof && node.Point == RoofFlight) await AlignBrokenWallAsync(movement);
        if (IsPotRoute && IsPillarExit(previous, node)) await ClearPillarAsync(movement);
        bool opening = IsPotRoute && !snowStart && !westFace && (previous?.Type == "teleport" || alignJump && node.Point != WestRail || alignStart);
        bool gateTurn = InspectBundledPots && next != null && IsIceGate(node, next);
        bool gateGuide = InspectBundledPots && node.Id == 6 && node.Point == GateGround;
        bool reverseStart = keyCorner || gateTurn || gateGuide;
        WorldPoint? chordOrigin = null;
        bool verifyOpening = false;
        var approachSpeed = IsPotRoute && node.Mode is "dash" or "run" or "walk" &&
            next?.Mode is not ("jump" or "fly" or "climb") ? new GroundApproach() : null;
        bool reportedKeys = false;
        StraightLeg? leg = null;
        var course = IsPotRoute && node.Mode is "walk" or "run" or "dash" ? new ForwardCourse(node.Point) : null;
        double? seatCamera = null, travelDirection = null;
        bool scriptedJump = !IsPotRoute && node.Mode == "jump" && movement.Advancing;
        bool crossedResort = false;
        int offCourse = 0;
        bool guidedRoad = InspectBundledPots && _routeMap?.Straight(node.Point) == true && _routeMap.HasGround(node.Point) &&
            node.Mode is "walk" or "dash" or "run";
        var lineWatch = InspectBundledPots && node.Mode is "walk" or "run" or "dash" &&
            _routeMap?.Guided(node.Point) == true ? new LineReturnWatch() : null;
        int lineRetries = 0;
        bool waitHere = IsPotRoute && WaitAtSamePot(previous, node);
        bool precise = iceExit || westEntry || rackRunUp || stairTop || stairEntry || westLedge || doorEntry || eastTurn || IsPotRoute && !waitHere && PreciseApproach(node, next);
        bool fight = IsPotRoute && node.Type == "target" && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);
        bool settling = waitHere || westLedge;
        int approaches = 0;
        double closest = double.PositiveInfinity;
        WorldPoint? settledAt = null;
        var corner = precise && Transit(node) && _lastPosition is { } entry
            ? new PlatformLeg(entry, node.Point) : null;
        bool launchPoint = corner != null && next?.Mode == "fly";
        var launch = IsPotRoute && previous is { Mode: "dash" } && Transit(previous) &&
            node.Mode == "fly" && Transit(node) ? new PlatformLeg(previous.Point, node.Point) : null;
        int detachments = 0;
        bool launching = launch != null;
        double westCreepDistance = InspectBundledPots ? 3.2 : 5.0;
        bool icePot = InspectBundledPots && node.Id == 23 && previous?.Point == IceLanding &&
            node.Point.DistanceTo(new(2695.67,9386.13)) < .1;
        double arrivalRadius = node.Point == EastStairEntry ? .9 : inspectionStairs ? 1.35 : InspectBundledPots && snowStart ? 1.25 : icePot ? 1.8 : gateTurn || node.Point == DoorFoot || enteringDoor ? 1.45 : rackRunUp || inspectionRack || inspectionIce ? .9 : rackCrossing ? 1.6 : launchPoint ? 0.95 : precise ? 1.25 : alignJump ? 1.5 :
            waitHere || Transit(node) ? 3.0 : 2.6;
        if (guidedRoad && _lastPosition is WorldPoint entryFix && entryFix.DistanceTo(node.Point)>10)
        {
            await RunStraightGroundAsync(movement,node.Point);
            // The approach is a separate phase, always from a fresh position.
            leg = null;
            opening = false;
            checkpoint = true;
            course?.Reset();
            lastProgress.Restart();
        }
        WorldPoint? lastGroundFix = null;
        double nudgeBest = double.PositiveInfinity;
        int shortSteps = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            long sampleStarted = Environment.TickCount64;
            if (!movement.Moving || !movement.Advancing) leg = null;
            // Sample long verified straights less often. Never throttle the
            // last approach, a turn, a jump or a lost bearing.
            if (InspectBundledPots && movement.Advancing && leg != null && !checkpoint &&
                _lastPosition is { } priorFix && priorFix.DistanceTo(node.Point) > 16 &&
                node.Mode is "walk" or "dash" or "run" && !_bearing.NeedsConfirmation)
            {
                var wait = 205 - (Environment.TickCount64 - _lastMapFix);
                if (wait > 0 && wait <= 205) await Task.Delay((int)wait, _ct);
            }
            bool needBearing = IsPotRoute ? leg == null && !settling : !scriptedJump && seatCamera == null;
            var pose = await ReadPositionAsync(needBearing, movement, node.Point, arrivalRadius, course, checkpoint,
                snowStart || snowFlight);
            checkpoint = false;
            // Time spent stopped waiting for terrain to reappear is not a movement stall.
            // Keep the overall timeout for this node even with recurring weather.
            if (pose.WaitMs > 0 || IsPotRoute && Environment.TickCount64 - sampleStarted >= 1500)
            {
                lastProgress.Restart();
                inRange = 0;
            }
            if (movement.RecoverFromStall())
            {
                inRange = 0;
                continue;
            }
            if (recovery != _recoveries)
            {
                if (_recoveries - initial > 2) throw new TimeoutException("移动期间多次丢失主界面。");
                recovery = _recoveries;
                seatCamera = travelDirection = null;
                _bearing.Interrupt();
                watch.Restart();
                lastProgress.Restart();
                best = double.PositiveInfinity;
                inRange = 0;
                checkpoint = true;
            }
            var distance = pose.Point.DistanceTo(node.Point);
            Shots?.Pose(pose.Point, pose.Arrow, distance, movement.Keys);
            NoteDeferred(node, pose.Motion, pose.Point);
            // Once attached, XY describes the wall, not the remaining height.
            // Do not steer sideways, detach or run ground recovery on a bump.
            if (inspectionRack && pose.Motion == SeatMotion.Climbing &&
                pose.Point is { X: >= 2686.2 and <= 2691.3, Y: >= 9323.4 and <= 9327.05 } &&
                pose.Arrow is double rackFacing && Math.Abs(SeatVision.AngleDifference(rackFacing,0)) <= 38 &&
                !climbedOnJump)
            {
                movement.Hold("W",null,false);
                await CenterAsync(rackFacing);
                await ClimbToLipAsync(movement,rack:true);
                climbedOnJump = true;
                firstJump = false;
                potProgress = new SoloMovementProgress();
                checkpoint = true;
                lastProgress.Restart();
                continue;
            }
            if (inspectionRack && node.Point == RackCrate && climbedOnJump &&
                pose.Motion == SeatMotion.Normal && RackSafe(pose.Point))
            {
                movement.Stop();
                _bearing.Reset();
                await VerifyRackSurfaceAsync();
                return;
            }
            if ((westFace || node.Point == WestRail) && pose.Motion == SeatMotion.Climbing)
            {
                if (InspectBundledPots && !climbedOnJump)
                {
                    movement.Hold("W", null, false);
                    await CenterAsync(pose.Arrow ?? 90);
                    await ClimbToLipAsync(movement);
                    potProgress = new SoloMovementProgress();
                    climbedOnJump = true;
                    checkpoint = true;
                    impulse.Restart();
                    lastProgress.Restart();
                    leg = null;
                    course?.Reset();
                    inRange = 0;
                    continue;
                }
                if (!climbedOnJump)
                {
                    Shots?.Stage("west-climb");
                    movement.Hold("W", null, false);
                    await CenterAsync(pose.Arrow ?? 90);
                    impulse.Restart();
                }
                climbedOnJump = true;
                movement.Hold("W", null, false);
                if (impulse.ElapsedMilliseconds >= 700)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
                lastProgress.Restart();
                leg = null;
                course?.Reset();
                inRange = 0;
                continue;
            }
            if (refresh && CurrentShield!.Needed(Environment.TickCount64, RiskAhead(node.Id)) &&
                pose.Motion == SeatMotion.Normal && SafeShieldSite(node.Id, pose.Point))
            {
                refresh = false;
                await ShieldAsync(node with { Point = pose.Point, Mode = "walk" }, movement);
                _bearing.Reset();
                travelDirection = null;
                lastProgress.Restart();
                continue;
            }
            if (InspectBundledPots && node.Point == EastStairEntry && pose.Point.Y > 9454.6)
                throw new NavigationFailure("离开栏杆后遭遇横向偏移，停止贴墙重试");
            if (lamp && movement.Advancing && pose.Motion == SeatMotion.Normal &&
                pose.Point is { X: >= 3024 and <= 3028.5, Y: >= 9367 and <= 9373 } &&
                pose.Arrow is double lampApproach && Math.Abs(SeatVision.AngleDifference(lampApproach, 180)) < 32)
            {
                lamp = false;
                Shots?.Stage("lamp-jump");
                _game.Press("SPACE");
            }
            // One recovery per leg, only after two moving samples agree with the
            // measured path but contradict the commanded direction.
            if (!inspectionRack && !inspectionIce && !recentered && pose.Recenter && distance > 8 && pose.Arrow is double confirmed)
            {
                recentered = true;
                movement.Stop();
                course?.Reset();
                leg = null;
                await CenterAsync(confirmed);
                checkpoint = true;
                continue;
            }
            // The timber rack has a narrow gap next to the ice wall. Get
            // off the wall while still low, then retry from the open side.
            if (IsPotRoute && !eastRoof && node.Mode is "dash" or "walk" or "run" &&
                pose.Motion == SeatMotion.Climbing)
            {
                movement.Stop();
                await Task.Delay(110, _ct);
                var wall = await ReadPositionAsync(destination: node.Point);
                if (wall.Motion != SeatMotion.Climbing) continue;
                if (++detachments > 3) throw new NavigationFailure("地面路线多次脱离后仍在攀爬", stuck: true);
                Shots?.Stage("wall-drop");
                _ct.ThrowIfCancellationRequested();
                _game.Press("X");
                _bearing.Reset();
                leg = null;
                course?.Reset();
                checkpoint = true;
                travelDirection = null;
                chordOrigin = null;
                settling = fight;
                settledAt = null;
                reverseStart = keyCorner;
                // No blind S after a slide. Confirm a stable landing first.
                Pose? landed = null;
                for (int tick = 0; tick < 10; tick++)
                {
                    await Task.Delay(tick == 0 ? 260 : 90, _ct);
                    var sample = await ReadPositionAsync();
                    if (sample.Motion != SeatMotion.Normal) { landed = null; continue; }
                    if (landed is { } last && last.Point.DistanceTo(sample.Point) < 0.9)
                    {
                        if (sample.Point.DistanceTo(node.Point) > arrivalRadius)
                        {
                            var fix = await ReadPositionAsync(true, checkpoint: true);
                            if (fix.Motion != SeatMotion.Normal || fix.Forward is not double axisAfterDrop) break;
                            var angle = lamp && fix.Point.X is >= 2996 and < 3017 && fix.Point.Y < 9372 ?
                                TargetHeading(fix.Point, new(fix.Point.X,9375)) :
                                platformWalk && fix.Point.X < 3026 ? TargetHeading(fix.Point, new(3028.6,9385.2)) :
                                iceExit ? TargetHeading(fix.Point, IceBend) :
                                EscapeHeading(node, fix.Point, wall.Arrow ?? pose.Arrow, detachments);
                            var (away, side) = DirectionKeys(SeatVision.AngleDifference(angle, axisAfterDrop));
                            Shots?.Stage("wall-clear");
                            movement.Hold(away, side, false);
                            try { await Task.Delay(westLedge ? 120 : 310, _ct); }
                            finally { movement.Stop(); }
                            await Task.Delay(100, _ct);
                            var moved = await ReadPositionAsync();
                            if (moved.Motion == SeatMotion.Normal && moved.Point.DistanceTo(fix.Point) < 0.65)
                            {
                                // Reacquire the axis and try the open side once.
                                _bearing.Reset();
                                var retryAxis = await ReadPositionAsync(true, checkpoint: true);
                                if (retryAxis.Motion == SeatMotion.Normal && retryAxis.Forward is double retryHeading)
                                {
                                    var keys = DirectionKeys(SeatVision.AngleDifference(angle + 90, retryHeading));
                                    movement.Hold(keys.First, keys.Second, false);
                                    try { await Task.Delay(westLedge ? 100 : 220, _ct); }
                                    finally { movement.Stop(); }
                                }
                            }
                            _bearing.Reset();
                        }
                        break;
                    }
                    landed = sample;
                }
                continue;
            }
            // A launch, hit or knockback may move the actor after the
            // previous barrier. Verify the new ground position before steering.
            if (fight && (settling || pose.Motion == SeatMotion.Flying ||
                closest < 5 && distance > closest + 2 && approaches < 3))
            {
                movement.Stop();
                if (!settling) approaches++;
                settling = true;
                leg = null;
                inRange = 0;
                course?.Reset();
                bool grounded = pose.Motion == SeatMotion.Normal;
                bool stable = grounded && settledAt is { } prior && prior.DistanceTo(pose.Point) <= 1.2;
                settledAt = grounded ? pose.Point : null;
                if (!stable && !(node.Mode == "climb" && pose.Motion == SeatMotion.Climbing))
                {
                    await Task.Delay(95, _ct);
                    continue;
                }
                if (stable && (distance <= arrivalRadius || InspectBundledPots && westLedge && distance <= 1.65)) return;
                settling = false;
                settledAt = null;
                closest = distance;
                shortSteps = 0;
                nudgeBest = double.PositiveInfinity;
                potProgress = IsPotRoute ? new SoloMovementProgress() : null;
                lastProgress.Restart();
                best = distance;
                checkpoint = true;
                _bearing.Reset();
                Shots?.Stage("fight-approach");
                continue;
            }
            if (eastFirstPot && !clearedStone && pose.Motion == SeatMotion.Normal &&
                pose.Point.X < 2736.4 && pose.Point.Y is >= 9486.5 and < 9491.0 && pose.Forward is double stoneAxis)
            {
                // The slab faces the incoming diagonal. Clear its exposed side
                // instead of keeping W pressed into it after re-localization.
                var keys = DirectionKeys(SeatVision.AngleDifference(203,stoneAxis));
                Shots?.Stage("stone-inside");
                movement.Hold(keys.First,keys.Second,false);
                await Task.Delay(335,_ct);
                clearedStone = true;
                leg = null;
                course?.Reset();
                checkpoint = true;
                continue;
            }
            if (fight) closest = Math.Min(closest, distance);
            // The teleport icon and actual spawn can be far apart. Aim once
            // from the measured landing, even if the leg is a short ground path.
            if (opening && pose.Motion == SeatMotion.Normal && distance > arrivalRadius &&
                pose.Forward is double initialForward)
            {
                opening = false;
                double angle = SeatVision.AngleDifference(TargetHeading(pose.Point, snowDoor ? SnowDoor : node.Point), initialForward);
                verifyOpening = course != null;
                // A long camera sweep at spawn can leave the first sprint
                // travelling backwards. For a rear ground target, keep the
                // camera fixed and choose S, SA or SD from each fresh fix.
                reverseStart = course != null && node.Mode == "dash" && Math.Abs(angle) >= 135;
                if (!reverseStart && Math.Abs(angle) > 7)
                {
                    if (InspectBundledPots && (lamp || node.Id == 2 && previous?.Type == "teleport" &&
                        node.Point.DistanceTo(new(2744.16,9477.71)) < .12 && Math.Abs(angle) is >= 32 and <= 78))
                    {
                        // Start along the closest camera-relative diagonal.
                        // The stationary camera sweep took effect too late
                        // and put the first 8-10 units on the wrong side.
                        Overlay?.Log("对准大路，直达转角");
                        var keys = DirectionKeys(angle);
                        movement.Hold(keys.First, keys.Second, false);
                        await Task.Delay(340, _ct);
                        var aligned = await ReadPositionAsync(false,movement,node.Point);
                        if (aligned.Motion != SeatMotion.Normal || aligned.Arrow is not double axisNow ||
                            Math.Abs(SeatVision.AngleDifference(TargetHeading(aligned.Point,node.Point),axisNow)) > 34)
                        {
                            movement.Stop();
                            _bearing.Reset();
                            checkpoint = true;
                            continue;
                        }
                        movement.Hold(keys.First, keys.Second, false);
                        await HoldMouseAsync("middle",65);
                        movement.Hold("W",null,false);
                        await Task.Delay(235,_ct);
                        // Bias the long straight just south of the lamp at 2753,9471.
                        double trim = SeatVision.AngleDifference(TargetHeading(aligned.Point,lamp ? node.Point : EastLampPass),axisNow);
                        if (Math.Abs(trim) > 4) _game.Move((int)Math.Round(trim*8.8),0);
                        _bearing.Reset(axisNow+trim);
                        potProgress?.Held(Environment.TickCount64);
                    }
                    else await TurnAsync(angle, opening: true);
                    continue;
                }
            }
            if (verifyOpening && pose.VerifiedForward && pose.Arrow is double actual)
            {
                verifyOpening = false;
                double correction = SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), actual);
                if (NeedsCourseAdjustment(correction, distance))
                {
                    leg = null;
                    course?.Reset();
                    movement.Hold("W", null, false);
                    potProgress?.Held(Environment.TickCount64);
                    await TurnAsync(correction);
                    continue;
                }
            }
            // The far wall may be the intended climb onto a roof. Never
            // detach after opening the glider or leaving the takeoff area.
            if (launch != null && (pose.Motion == SeatMotion.Flying || previous!.Point.DistanceTo(pose.Point) > 7 ||
                distance <= 8))
            {
                launch = null;
                launching = false;
            }
            if (launch != null && pose.Motion == SeatMotion.Climbing)
            {
                // A blocked takeoff can attach to a door frame. Never press X
                // on a single HUD sample, or while already gliding.
                movement.Stop();
                await Task.Delay(140, _ct);
                var check = await ReadPositionAsync();
                if (check.Motion != SeatMotion.Climbing) continue;
                if (++detachments > 2) throw new NavigationFailure("起飞时连续攀墙，未能脱离障碍", stuck: true);
                Diagnostic?.Invoke("fly-detach");
                _ct.ThrowIfCancellationRequested();
                _game.Press("X");
                await Task.Delay(420, _ct);
                var ground = await ReadPositionAsync(heading: true);
                if (ground.Motion == SeatMotion.Normal && ground.Point.DistanceTo(node.Point) > arrivalRadius &&
                    launch.ReturnSide(ground.Point, ground.Forward!.Value) is { } side)
                {
                    movement.Hold(side, null, false);
                    try { await Task.Delay(280, _ct); }
                    finally { movement.Stop(); }
                }
                launching = true;
                impulse.Restart();
                checkpoint = true;
                continue;
            }
            if (pose.Motion == SeatMotion.Flying) launching = false;
            bool groundPath = potProgress != null && node.Mode is "walk" or "run" or "dash" && Transit(node);
            bool plannedClimb = node.Mode is "jump" or "climb" || IsPotRoute && node.Mode == "fly" && launch == null;
            bool climbing = (plannedClimb || groundPath) && pose.Motion == SeatMotion.Climbing;
            if (directRoof && node.Point == RoofDeck && !roofLanded &&
                pose.Motion == SeatMotion.Normal && pose.Point is { X: >= 2681 and <= 2686, Y: >= 9449 and <= 9452.5 } &&
                pose.Arrow is double sill && Math.Abs(SeatVision.AngleDifference(90, sill)) < 30)
            {
                movement.Stop();
                await CenterAsync(sill);
                Shots?.Stage("roof-sill");
                movement.Hold("W", null, false);
                _game.Press("SPACE");
                impulse.Restart();
                roofLanded = true;
                continue;
            }
            if (directRoof && (climbing || roofLanded && pose.Point.Y > 9448.8 && pose.Motion == SeatMotion.Normal))
            {
                // Stay square to the wall until the feet have cleared the lip.
                // Never use an in-flight strafe as a climbing direction.
                if (!roofLanded)
                {
                    Shots?.Stage("roof-contact");
                    roofLanded = true;
                    movement.Stop();
                    _bearing.Reset();
                    await CenterAsync(pose.Arrow ?? 90);
                }
                movement.Hold("W", null, false);
                if (climbing && impulse.ElapsedMilliseconds > 850)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
                if (watch.ElapsedMilliseconds > 9500) throw new NavigationFailure("屋面未落稳，停止横移");
                continue;
            }
            if (roofApproach && !roofLanded && pose.Motion == SeatMotion.Normal && pose.Point.Y < 9450)
            {
                movement.Stop();
                roofLanded = true;
                Shots?.Stage("roof-entry");
                if (pose.Point.Y > 9446.5 && distance > 6) _game.Press("SPACE");
                _bearing.Reset();
                reverseStart = true;
                checkpoint = true;
                continue;
            }
            if (eastRoof && climbing)
            {
                plannedClimb = true;
                climbingRoof = true;
            }
            if (climbingRoof && pose.Motion == SeatMotion.Normal)
            {
                movement.Stop();
                Shots?.Stage("roof-top");
                climbingRoof = false;
                _bearing.Reset();
                checkpoint = true;
                leg = null;
                course?.Reset();
                travelDirection = null;
                chordOrigin = null;
                reverseStart = true;
                await Task.Delay(160, _ct);
                continue;
            }
            if (climbing && node.Mode == "jump" && IsPotRoute) climbedOnJump = true;
            if ((westFace || node.Point == WestRail) && climbedOnJump && pose.Motion == SeatMotion.Normal)
            {
                // Keep climbing direction through the short lip. A turn on
                // the ledge can send the runner back off the platform.
                if (pose.Point.Y > 9412.3)
                {
                    Shots?.Stage("west-lip");
                    movement.Hold("W", null, false);
                    _game.Press("SPACE");
                    try { await HoldStraightAsync(movement,460); }
                    finally { movement.Stop(); }
                    await Task.Delay(120,_ct);
                }
                else movement.Stop();
                Shots?.Stage("west-verify");
                var top = await ReadPositionAsync(destination: node.Point);
                if (westFace && top.Motion == SeatMotion.Normal && top.Point.Y is > 9412.7 and <= 9414.8 &&
                    top.Arrow is double facing && Math.Abs(SeatVision.AngleDifference(facing,100)) <= 35)
                {
                    // Finish the last step across the lip before changing heading.
                    try { await HoldStraightAsync(movement,280); }
                    finally { movement.Stop(); }
                    await Task.Delay(120,_ct);
                    top = await ReadPositionAsync(destination: node.Point);
                }
                // Never steer back to the original wall contact after climbing.
                // Follow the wall normal past the crates before the pickup turn.
                if (westFace && top.Motion == SeatMotion.Normal &&
                    top.Point is { X: >= 2763.3 and <= 2766.8, Y: > 9409.8 and <= 9413.4 } &&
                    top.Arrow is double intoLane && Math.Abs(SeatVision.AngleDifference(intoLane,115)) <= 13)
                {
                    Shots?.Stage("west-straight");
                    Overlay?.Log("已翻墙，直走通过箱旁平路");
                    int ms = (int)Math.Clamp((top.Point.Y-9409.1)*210,155,790);
                    try { await HoldStraightAsync(movement, ms); }
                    finally { movement.Stop(); }
                    await Task.Delay(125,_ct);
                    top = await ReadPositionAsync(destination: WestAisle);
                    Shots?.Pose(top.Point,top.Arrow,top.Point.DistanceTo(WestAisle),"stop");
                }
                if (top.Motion == SeatMotion.Normal && top.Point.Y <= 9412.7)
                {
                    // ReadPositionAsync updated _lastPosition. Start the next
                    // leg from the measured landing rather than revisiting the lip.
                    Shots?.Stage("west-top");
                    _bearing.Reset();
                    return;
                }
                if (top.Motion == SeatMotion.Climbing) movement.Hold("W", null, false);
                else if (westFace)
                {
                    if (++lipChecks > 2) throw new NavigationFailure("翻墙后未确认平路，停止回跳", stuck:true);
                    await Task.Delay(160,_ct);
                }
                else
                {
                    climbedOnJump = false;
                    firstJump = true;
                    _bearing.Reset();
                }
                checkpoint = true;
                continue;
            }
            if (!gateTurn && !gateGuide && approachSpeed?.Brake(pose.Point, pose.Arrow, Environment.TickCount64, node.Point, arrivalRadius,
                movement.Moving && movement.Advancing && pose.Motion == SeatMotion.Normal && pose.WaitMs == 0 &&
                !CanCarryForward(node, next, pose.Point, pose.Arrow)) == true)
            {
                movement.Stop();
                leg = null;
                course?.Reset();
                Shots?.Stage("ground-brake");
                await Task.Delay(100, _ct);
                continue;
            }
            bool nearTarget = distance <= arrivalRadius || climbedOnJump && IsPillarExit(node, next) &&
                pose.Motion == SeatMotion.Normal && distance <= 4.2;
            if (gateTurn && pose.Point.Y <= 9488.5 && pose.Point.X is >= 2734.0 and <= 2738.2 &&
                pose.Point.Y >= 9485.0) nearTarget = true;
            if (InspectBundledPots && node.Point == EastStairEntry)
                nearTarget = pose.Point.X is >= 2647.6 and <= 2649.5 && pose.Point.Y is >= 9448.5 and <= 9450.7;
            if (enteringDoor && pose.Point.X >= 2668.0) nearTarget = false;
            if (node.Point == WestAisle)
                nearTarget = pose.Motion == SeatMotion.Normal && pose.Point.X >= 2765.6 &&
                    pose.Point.Y is >= 9407.5 and <= 9410.8 && distance <= 2;
            if (inspectionRack)
                nearTarget = pose.Motion == SeatMotion.Normal && RackStageArrived(pose.Point, node.Point, distance, !firstJump);
            if (inspectionIce)
                nearTarget = pose.Motion == SeatMotion.Normal && (nearTarget && !firstJump ||
                    InsideIcePlatform(pose.Point));
            // On this side of the 07 wall the minimap can be within the
            // arrival radius while the character is still on the lower step.
            if (westFace && pose.Point.Y > 9412.35) nearTarget = false;
            if (!climbing && nearTarget)
            {
                if (directRoof && node.Point == RoofFlight && pose.Motion == SeatMotion.Flying && movement.Moving)
                    return;
                if (airCorner && pose.Motion == SeatMotion.Flying)
                {
                    if (node.Point != RoofDeck || !directRoof) return;
                    movement.Stop();
                    await Task.Delay(110, _ct);
                    continue;
                }
                // Turn out of the pot row without recentering between two ground chords.
                if ((gateTurn || gateGuide) && movement.Moving && pose.Motion == SeatMotion.Normal &&
                    pose.Arrow.HasValue && pose.Forward.HasValue && !_bearing.NeedsConfirmation) return;
                bool carry = !alignJump && !climbedOnJump && !reverseStart && movement.Moving && movement.Advancing &&
                    (pose.Motion == SeatMotion.Normal || node.Mode == "fly" && pose.Motion == SeatMotion.Flying) &&
                    CanCarryForward(node, next, pose.Point, pose.Arrow);
                if (carry) return;
                movement.Stop();
                leg = null;
                if (++inRange >= 2)
                {
                    // Climbing turns the character into the wall. The outgoing
                    // dash needs a fresh W reference, not the wall normal.
                    if (alignJump || climbedOnJump || reverseStart) _bearing.Reset();
                    return;
                }
                await Task.Delay(potProgress != null ? 110 : 90, _ct);
                continue;
            }
            inRange = 0;
            if (leg != null && (!movement.Moving || !movement.Advancing || pose.Motion != SeatMotion.Normal ||
                !leg.OnCourse(pose.Point, Environment.TickCount64)))
            {
                leg = null;
                continue; // verify travel on the next fresh frame
            }

            // Timing is local to the current ground segment. An off-line
            // recovery never uses the generic random side-step near a drop.
            WorldPoint? lineAim = null;
            if (lineWatch != null && pose.Motion == SeatMotion.Normal && pose.WaitMs == 0 &&
                _routeMap?.ActiveSegment is { } segment && segment.End == node.Point &&
                distance > Math.Max(2.7,arrivalRadius) && !settling)
            {
                bool overdue = lineWatch.Expired(segment,pose.Point,Environment.TickCount64);
                if (segment.Offset(pose.Point) > segment.Tolerance)
                {
                    lineAim = segment.Ahead(pose.Point,7);
                    leg = null;
                    if (overdue)
                    {
                        movement.Stop();
                        _game.ReleaseAll();
                        _bearing.Reset();
                        if (++lineRetries > 2) throw new NavigationFailure("两次重试后未回到导航线",stuck:true);
                        Shots?.Stage($"guided-line-retry-{lineRetries}");
                        Overlay?.Log("偏离导航线 5 秒，重新定位");
                        travelDirection = null;
                        chordOrigin = null;
                        course?.Reset();
                        lineWatch.Reset();
                        potProgress = new SoloMovementProgress();
                        checkpoint = true;
                        continue;
                    }
                }
            }
            else lineWatch?.Reset();
            if (potProgress != null)
            {
                if (lineAim == null && potProgress.NeedsRecovery(distance, Environment.TickCount64, movement.Moving,
                    climbing && plannedClimb))
                {
                    movement.Stop();
                    if (potProgress.Retries > 2)
                        throw new NavigationFailure($"移动无进展，两次重新定位后仍距目标 {distance:F1}", stuck: true);
                    Diagnostic?.Invoke($"solo-retry-{potProgress.Retries}");
                    _weatherMap?.Interrupt();
                    checkpoint = true;
                    double? facing = pose.Forward ?? leg?.Facing ?? pose.Arrow;
                    leg = null;
                    course?.Reset();
                    reverseStart = keyCorner;
                    if (keyCorner)
                    {
                        _bearing.Reset();
                        travelDirection = null;
                        chordOrigin = null;
                    }
                    bool blockedTarget = CanStepAroundPot(node, pose.Motion, distance);
                    if (GuardedSolo) await CheckInspectionAvatarAsync();
                    if (gateGuide && pose.Point.X > 2733.5)
                        throw new NavigationFailure("冰门起步被石堆挡住，停止重试");
                    if (enteringDoor || InspectBundledPots && previous?.Point == DoorCenter && pose.Point.Y > 9451)
                        throw new NavigationFailure("门洞入口受阻，取消贴墙重试");
                    if (westFace || directRoof)
                        throw new NavigationFailure("高台或屋顶未确认通行，停止侧移重试");
                    if (inspectionRack)
                        throw new NavigationFailure("木架正面分段起跳未确认，停止以免继续挤进夹缝");
                    if ((icePass || iceExit || insideRoof || inspectionStairs) && pose.Motion == SeatMotion.Normal)
                    {
                        // Reacquire the fixed line instead of trying a blind sidestep near the edge.
                        _bearing.Reset();
                        checkpoint = true;
                    }
                    else if (roofLanded && pose.Motion == SeatMotion.Normal)
                    {
                        _bearing.Reset();
                        reverseStart = true;
                        _game.Press("SPACE");
                    }
                    else if (alignJump && pose.Motion == SeatMotion.Normal)
                    {
                        // Leave the door frame before lining up a second run.
                        var check = await ReadPositionAsync();
                        if (check.Motion == SeatMotion.Normal && check.Point.DistanceTo(pose.Point) <= 1.5 &&
                            check.Point.DistanceTo(node.Point) > arrivalRadius)
                        {
                            var angle = TargetHeading(previous!.Point, node.Point);
                            var offset = SeatVision.AngleDifference(TargetHeading(check.Point, node.Point), angle);
                            movement.Hold("S", offset > 0 ? "D" : "A", false);
                            try { await Task.Delay(240, _ct); }
                            finally { movement.Stop(); }
                            _bearing.Reset();
                            firstJump = true;
                            doorRunAt = null;
                            opening = true;
                        }
                    }
                    else if ((doorExit || doorEntry || eastTurn) && pose.Motion == SeatMotion.Climbing)
                    {
                        // The low post alongside this doorway is not a climbing route.
                        // Confirm attachment again before dropping back to the street.
                        var wall = await ReadPositionAsync();
                        if (wall.Motion == SeatMotion.Climbing && wall.Point.DistanceTo(pose.Point) <= 1.5)
                        {
                            _game.Press("X");
                            await Task.Delay(430, _ct);
                            _bearing.Reset();
                            reverseStart = true;
                        }
                    }
                    else if (climbing && plannedClimb && (node.Mode == "jump" ||
                        node.Id == 17 && node.Point.DistanceTo(new(2682.5, 9440.7)) < 0.1))
                    {
                        // A ledge can block vertical movement. Stay attached
                        // and try moving along it instead of jumping in place.
                        var wall = await ReadPositionAsync(false, movement, node.Point);
                        if (wall.Motion == SeatMotion.Climbing && wall.Arrow is double normal)
                        {
                            bool left = SeatVision.AngleDifference(TargetHeading(wall.Point, node.Point), normal) < 0;
                            if (potProgress.Retries > 1) left = !left;
                            movement.Hold(left ? "A" : "D", null, false);
                            try { await Task.Delay(400, _ct); }
                            finally { movement.Stop(); }
                        }
                    }
                    else if ((blockedTarget || groundPath && distance > (launchPoint ? 8 : 4)) &&
                        pose.Motion == SeatMotion.Normal && facing is double direction)
                    {
                        await BypassObstacleAsync(node, movement, pose, direction, potProgress.Retries);
                    }
                    else if (groundPath && (climbing || corner != null || node.Mode == "walk" || potProgress.Retries > 1) &&
                        pose.Motion != SeatMotion.Flying)
                    {
                        // On a plain path, replaying W into a pillar reattaches
                        // immediately. Confirm the HUD before dropping or sidestepping.
                        if (climbing)
                        {
                            if ((await ReadPositionAsync()).Motion == SeatMotion.Climbing)
                                _game.Press("X");
                            await Task.Delay(300, _ct);
                        }
                        var ground = await ReadPositionAsync();
                        if (ground.Motion == SeatMotion.Normal && ground.Point.DistanceTo(node.Point) > arrivalRadius)
                        {
                            bool left = facing == null || SeatVision.AngleDifference(
                                TargetHeading(ground.Point, node.Point), facing.Value) <= 0;
                            if (potProgress.Retries > 1) left = !left;
                            string around = left ? "A" : "D";
                            if (climbing && ground.Point.DistanceTo(node.Point) > 8)
                                movement.Hold("S", around, false);
                            else movement.Hold(around, null, false);
                            try { await Task.Delay(380, _ct); }
                            finally { movement.Stop(); }
                        }
                    }
                    else if (node.Mode is "dash" or "run" or "jump" && Transit(node) && pose.Motion == SeatMotion.Normal)
                    {
                        var angle = facing is double reference ? SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), reference) : 0;
                        // Jump paths already press Space on approach. Move clear of the obstacle first.
                        var offset = node.Mode == "jump" ? (potProgress.Retries == 1 ? 90 : -90)
                            : potProgress.Retries == 1 ? 0 : 90;
                        var (a, b) = DirectionKeys(angle + offset);
                        movement.Hold(a, b, false);
                        if (potProgress.Retries == 1 && node.Mode != "jump") _game.Press("SPACE");
                        await Task.Delay(node.Mode == "jump" ? 340 : 180, _ct);
                        movement.Stop();
                    }
                    await Task.Delay(220, _ct);
                    continue;
                }
            }
            else if (distance < best - 0.8)
            {
                best = distance;
                lastProgress.Restart();
            }
            else if (lastProgress.Elapsed > TimeSpan.FromSeconds(12))
                throw new NavigationFailure($"移动无进展，距目标 {distance:F1}", stuck: true);

            if (climbing)
            {
                // Horizontal distance stops changing on a vertical wall. Do not
                // turn away or accept the next point while the climb HUD is active.
                movement.Hold("W", null, false);
                potProgress?.Held(Environment.TickCount64);
                JumpIfDue();
                continue;
            }
            if (!IsPotRoute)
            {
                // The camera is an input reference only. At a turn in the path
                // choose movement keys in that frame, never steer the mouse.
                double bearing = TargetHeading(pose.Point, node.Point);
                if (scriptedJump && OnResortPlatform(node, pose.Point) &&
                    (pose.Arrow ?? pose.Forward) is double axisAtLanding)
                {
                    scriptedJump = false;
                    crossedResort = true;
                    travelDirection = null;
                    _bearing.Reset(axisAtLanding);
                    seatCamera = axisAtLanding;
                    Shots?.Stage("resort-platform");
                }
                else seatCamera = pose.Forward ?? seatCamera;
                if (!scriptedJump && !seatCamera.HasValue) continue;
                if (movement.Moving && pose.Arrow is double arrow && !reportedKeys && distance > 4 &&
                    watch.ElapsedMilliseconds >= 250)
                {
                    double error = SeatVision.AngleDifference(bearing, arrow);
                    if (Math.Abs(error) > 30 && ++offCourse >= 2)
                    {
                        SoloProgress?.Invoke($"节点 {node.Id} · 角色箭头偏差 {error:F0}°，保持路线视角");
                        reportedKeys = true;
                    }
                    else if (Math.Abs(error) <= 30) offCourse = 0;
                }
                travelDirection = scriptedJump ? 0 : TravelDirection(
                    SeatVision.AngleDifference(bearing, seatCamera!.Value), distance, arrivalRadius, travelDirection);
                var (primary, secondary) = DirectionKeys(travelDirection.Value);
                _ct.ThrowIfCancellationRequested();
                movement.HoldTravel(primary, secondary, node.Mode, distance, Environment.TickCount64);
                if (node.Mode == "fly" && pose.Motion == SeatMotion.Normal && impulse.ElapsedMilliseconds >= 300)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
                else JumpIfDue();
                continue;
            }
            // Approach the opening squarely before turning toward the far side.
            string? plannedPace = _routeMap?.Pace(node.Point,distance);
            string groundMode = plannedPace switch { "sprint"=>"continuous", "dash"=>"dash", "run" or "precise"=>"walk", _=>node.Mode };
            WorldPoint? mapAim = snowDoor && pose.Point.X < 2968.6 ? SnowDoor : lineAim;
            if (lineAim == null && !guidedRoad && _routeMap != null && _routeMap.HasGround(node.Point) && pose.Motion == SeatMotion.Normal &&
                pose.Arrow is double courseArrow && pose.Forward.HasValue)
            {
                if (lastGroundFix is WorldPoint previousFix)
                    mapAim = _routeMap.Guide(pose.Point, previousFix, courseArrow, node.Point);
                if (lastGroundFix == null || lastGroundFix.Value.DistanceTo(pose.Point) >= 1.5) lastGroundFix = pose.Point;
                if (mapAim != null) { leg = null; Overlay?.Log("偏离主路，往前回到路线"); }
            }
            if (reverseStart && (!(snowStart || northeastLanding || lane != null || westTurn || stairTop || stairEntry || platformWalk || doorEntry || eastExit || eastTurn) || distance > 3.2) && pose.Motion == SeatMotion.Normal && pose.Forward is double axis)
            {
                if ((keyCorner || gateGuide) && movement.Moving && chordOrigin is WorldPoint origin && travelDirection is double held &&
                    origin.DistanceTo(pose.Point) >= 2.5)
                {
                    axis = MeasuredAxis(origin, pose.Point, pose.Arrow, held, axis);
                    _bearing.Reset(axis);
                    chordOrigin = pose.Point;
                }
                bool outside = false;
                var steer = snowStart && pose.Point.Y > 9410 ?
                    new WorldPoint(3061 + Math.Max(0, pose.Point.Y - 9412) * .4, pose.Point.Y - 10) :
                    (gateTurn || gateGuide) && pose.Point.X > 2733.5 && pose.Point.Y > 9488.6 ?
                        new WorldPoint(2736.1, 9485.0) :
                    gateGuide && pose.Point.X > 2726 ? new WorldPoint(2722, 9484.6) :
                    gateGuide && pose.Point.Y > 9487.0 ? new WorldPoint(pose.Point.X - 6, 9484.8) :
                    node.Point == EastStairEntry ? StairApproachAim(pose.Point) :
                    enteringDoor && pose.Point.X > 2667.8 ? new WorldPoint(2665.6, 9457.3) :
                    directRoof && node.Point == RoofFlight && pose.Point.X < 2678.0 ? new WorldPoint(2685.8, 9454.8) :
                    snowFlight && pose.Point.X > 3046 ? new WorldPoint(3041.1, 9396.8) :
                    node.Point == RailExit && pose.Point.Y < 9453.7 ? new WorldPoint(2665.2, 9455.2) :
                    inspectionRack && node.Point == RackPlatform && firstJump && pose.Point.Y > 9326.25 ? RackInner :
                    inspectionRack && node.Point == RackPlatform && !firstJump ? RackSafeCenter :
                    InspectBundledPots && platformWalk && BeforePillar(pose.Point) ? SnowBypass :
                    inspectionIce ? InspectionIceAim(pose.Point) :
                    icePass ? IcePassAim(pose.Point, node.Point) :
                    pastRack && !InspectBundledPots && pose.Point.X > 2678 ? new WorldPoint(2676, 9331.8) :
                    lane != null ? lane.Aim(pose.Point, out outside) :
                    stairTop || aboveStairs ? StairBearingPoint(node, pose.Point) : mapAim ?? node.Point;
                double relative = SeatVision.AngleDifference(TargetHeading(pose.Point, steer), axis);
                double chosen = TravelDirection(relative, distance, arrivalRadius, lane != null ? (outside ? null : travelDirection) : steer == node.Point ? travelDirection : null);
                if (directRoof && node.Point == RoofFlight && pose.Point.X < 2671) chosen = 0;
                if (node.Point == EastStairEntry && steer == StairOpening && pose.Point.X > 2657 &&
                    travelDirection is double across && pose.Arrow is double diagonal &&
                    Math.Abs(SeatVision.AngleDifference(diagonal,315)) < 10 &&
                    Math.Abs(SeatVision.AngleDifference(relative,across)) < 31)
                    chosen = across;
                if (InspectBundledPots && (pastRack || lamp || lane != null && node.Id is 8 or 9 or 13 or 27) &&
                    distance >= 6 && pose.Arrow is double heldHeading && travelDirection is double previousChord &&
                    !outside && Math.Abs(SeatVision.AngleDifference(heldHeading,TargetHeading(pose.Point,node.Point))) < 22 &&
                    Math.Abs(Math.Sin(SeatVision.AngleDifference(heldHeading,TargetHeading(pose.Point,node.Point)) * Math.PI/180)) *
                        Math.Min(distance,12) <= (pastRack ? 1.7 : 2.1) &&
                    Math.Abs(SeatVision.AngleDifference(relative,previousChord)) < 37)
                    chosen = previousChord;
                // While clearing the high board the old WA chord can slide
                // sideways into the seam even after two good planar fixes.
                if (inspectionRack && node.Point == RackPlatform && !firstJump &&
                    pose.Point.X <= 2689.7 && pose.Point.Y >= 9324.25 &&
                    SeatVision.AngleDifference(axis + chosen,0) < -4)
                    chosen = 45 * Math.Round(SeatVision.AngleDifference(23,axis)/45);
                bool jumpBoard = false;
                if (inspectionRack && node.Point == RackCrate)
                {
                    // Align before the run-up. A late WA chord previously slid
                    // into the left slot while the first jump was in progress.
                    if (!crateAligned)
                    {
                        movement.Stop();
                        double aim = Math.Clamp(TargetHeading(pose.Point,RackCrate),-11,23);
                        double turn = SeatVision.AngleDifference(aim,axis);
                        if (Math.Abs(turn)>4) await TurnAsync(turn,opening:true);
                        Shots?.Stage("board-straight");
                        crateAligned = true;
                        movement.Hold("W",null,false);
                        await Task.Delay(270,_ct);
                        continue;
                    }
                    chosen = 0;
                    if (firstJump)
                    {
                        var rackEntry = PlanRackEntry(pose.Point,pose.Arrow);
                        if (rackEntry is RackEntry.Stop or RackEntry.Realign)
                        {
                            StopForHeading(movement);
                            if (rackEntry == RackEntry.Stop || ++rackRealignments > 2)
                                throw new NavigationFailure("木架起跳位置或方向未确认，已停止",stuck:true);
                            crateAligned = false;
                            checkpoint = true;
                            continue;
                        }
                        jumpBoard = rackEntry == RackEntry.Jump;
                    }
                }
                if (!movement.Moving || chosen != travelDirection) chordOrigin = pose.Point;
                travelDirection = chosen;
                var (primary, secondary) = DirectionKeys(travelDirection.Value);
                // End a sprint before the turn, including one sample of input latency.
                bool straightRun = plannedPace is null or "sprint" && (snowStart || iceExit || lane != null && !outside) && distance > 21 &&
                    Math.Abs(SeatVision.AngleDifference(relative, chosen)) <= 13 && (chosen == 0 || snowStart);
                bool clearSprint = plannedPace is null or "sprint" && InspectBundledPots && pose.Motion == SeatMotion.Normal &&
                    (lamp && pose.Point.X < 3019 && distance > 26 && Math.Abs(pose.Point.Y - 9375.5) <= 4 ||
                     snowStart && distance > 14 || plannedPace == "sprint" && !outside &&
                        (pastRack || lane != null && node.Id is 8 or 9 or 13 or 27)) &&
                    Math.Abs(SeatVision.AngleDifference(relative, chosen)) <= 22 &&
                    pose.Arrow is double running && Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, steer), running)) < 24;
                if (clearSprint)
                    await HoldPacedAsync(movement,node.Point,primary,secondary,true);
                else if (straightRun)
                    movement.HoldTravel(primary, secondary, groundMode == "continuous" ? "walk" : groundMode, distance, Environment.TickCount64);
                else movement.Hold(primary, secondary, false);
                potProgress?.Held(Environment.TickCount64);
                if (airCorner && (!directRoof || pose.Motion == SeatMotion.Normal && node.Point == RoofFlight && pose.Point.X > 2666.0) && impulse.ElapsedMilliseconds > 360)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
                if (!innerRecovery && node.Point == EastStairEntry && pose.Point.X is >= 2663.3 and <= 2667.8 &&
                    pose.Point.Y < 9445.6 && pose.Arrow is double atRail &&
                    Math.Abs(SeatVision.AngleDifference(atRail,335)) < 28 && movement.Moving)
                {
                    innerRecovery = true;
                    Shots?.Stage("inside-cross");
                    _game.Press("SPACE");
                    await Task.Delay(380,_ct);
                }
                if (!steppedUp && node.Point == EastStairEntry && pose.Point.X is >= 2653.3 and <= 2655.7 &&
                    pose.Point.Y is >= 9450.5 and <= 9452.8 && pose.Arrow is double lip &&
                    Math.Abs(SeatVision.AngleDifference(lip,335)) <= 28 &&
                    Math.Abs(SeatVision.AngleDifference(axis + chosen,0)) <= 26)
                {
                    steppedUp = true;
                    _game.Press("SPACE");
                    Shots?.Stage("step-over");
                    await Task.Delay(370,_ct);
                }
                if (!innerRecovery && node.Point == EastStairEntry && pose.Point.X is >= 2660.2 and <= 2663.2 &&
                    pose.Point.Y >= 9452.4 && pose.Arrow is double blocked && Math.Abs(SeatVision.AngleDifference(blocked,0)) < 24)
                {
                    innerRecovery = true;
                    Shots?.Stage("inner-lamp");
                    _game.Press("SPACE");
                    await Task.Delay(380,_ct);
                }
                if (icePass && firstJump && pose.Point.X >= 2689.8 && pose.Point.Y <= 9393.2 &&
                    pose.Point.X + pose.Point.Y < 12083.4 && Math.Abs(SeatVision.AngleDifference(relative, chosen)) <= 14)
                    JumpIfDue(inspectionAligned: true);
                if (inspectionRack && node.Point == RackPlatform && firstJump &&
                    pose.Point.X < 2688.85 && pose.Point.Y >= 9326.45)
                    throw new NavigationFailure("木箱落脚过深，取消第二跳");
                if (inspectionRack && firstJump && (node.Point == RackCrate
                    ? jumpBoard : RackJumpDue(pose.Point, node.Point, pose.Arrow)))
                {
                    Shots?.MarkJump(node.Point == RackCrate ? "board" : "platform");
                    JumpIfDue(inspectionAligned: true);
                    if (node.Point == RackCrate && !firstJump)
                    {
                        movement.Hold(primary,secondary,false);
                        await Task.Delay(365,_ct);
                        Shots?.Stage("board-reacquire");
                    }
                    if (node.Point == RackPlatform && !firstJump)
                    {
                        // Finish the diagonal across the gap, then release the
                        // lateral key before checking the measured landing.
                        movement.Hold(primary,secondary,false);
                        await Task.Delay(440, _ct);
                        await HoldStraightAsync(movement,255);
                        Shots?.Stage("rack-reacquire");
                    }
                }
                if ((ridgeJump && pose.Point.X < 2680.7 || rackCrossing) && (firstJump || distance > 4)) JumpIfDue();
                continue;
            }
            if (mapAim == null && lane == null && (leg != null || pose.OnBearing) && !(westLedge && distance <= westCreepDistance || stairEntry && distance <= 3.2))
            {
                if (pose.OnBearing && !movement.Moving && pose.Arrow is double forward)
                    leg = new StraightLeg(pose.Point, node.Point, forward, Environment.TickCount64);
                // Before a dash-to-walk turn, a small bearing error can place
                // the runner on the wrong side of a stair rail. Retain W.
                if (corner?.SideStep(pose.Point, pose.Arrow, pose.Motion, Environment.TickCount64, 1.1) is { } side)
                {
                    movement.Hold("W", side, false);
                    course?.Reset();
                    await Task.Delay(220, _ct);
                }
                if (groundMode == "continuous") await HoldPacedAsync(movement,node.Point,"W",null,true);
                else movement.HoldForward(groundMode, distance, Environment.TickCount64);
                potProgress?.Held(Environment.TickCount64);
                continue;
            }
            if (pose.Forward is not double heading)
            {
                movement.Stop();
                checkpoint = true;
                leg = null;
                _bearing.Reset();
                if (distance <= arrivalRadius)
                    await ReadPositionAsync(true,checkpoint:true);
                continue;
            }
            var diff = SeatVision.AngleDifference(TargetHeading(pose.Point, mapAim ?? node.Point), heading);
            // Climb targets need uninterrupted contact with the ledge. Short
            // taps can keep stopping a character who is still making progress.
            bool continuousClimb = precise && node.Mode == "climb" && distance <= 3.2 && pose.Motion == SeatMotion.Normal;
            if (precise && !continuousClimb && distance <= (westLedge ? westCreepDistance : 3.2) && pose.Motion == SeatMotion.Normal)
            {
                // BGI uses short taps for the last part of a precise target.
                // Keep W continuous if already lined up. Bound any final nudges.
                if (stairEntry || westLedge && !InspectBundledPots || !movement.Advancing || Math.Abs(diff) > 22)
                {
                    if (distance < nudgeBest - 0.5)
                    {
                        nudgeBest = distance;
                        shortSteps = 0;
                    }
                    if (++shortSteps > 10)
                    {
                        if (!fight || ++approaches > 3)
                            throw new NavigationFailure($"移动无进展，距目标 {distance:F1}", stuck: true);
                        movement.Stop();
                        settling = true;
                        settledAt = null;
                        continue;
                    }
                    // A 60 ms tap can end before the first walking frame.
                    // Re-anchor once if the heading has gone stale after strafing.
                    if (shortSteps == 4)
                    {
                        movement.Stop();
                        _bearing.Reset();
                        checkpoint = true;
                        continue;
                    }
                    var (primary, secondary) = DirectionKeys(diff);
                    movement.Hold(primary, secondary, false);
                    int holdMs = Math.Clamp((int)((distance - arrivalRadius) * 130) + 65, 95, 210);
                    try { await Task.Delay(westLedge ? Math.Min(holdMs, 145) : holdMs, _ct); }
                    finally { movement.Stop(); }
                    await Task.Delay(60, _ct);
                    continue;
                }
            }
            // At short pot waypoints a few lateral steps can finish the approach without
            // stopping for a camera turn. Still require measured arrival on two frames.
            bool directional = mapAim != null || westFace || node.Point == WestRail || doorEntry || eastTurn || continuousClimb || _bearing.NeedsConfirmation || pose.Motion == SeatMotion.Flying ||
                (approach && distance <= 10 ||
                IsPotRoute && distance <= (SoloPots ? 8 : 6) && pose.Motion == SeatMotion.Normal) &&
                node.Type == "path" && node.Action is "" or "stop_flying" or "combat_script" &&
                node.Commands.Count == 0 && node.SyncPoint.Length == 0 && pose.Motion != SeatMotion.Climbing;
            bool keepJump = node.Mode == "jump" && movement.Advancing && JumpAligned(diff, distance);
            double turnThreshold = launching && distance > 8 ? 4 : SoloPots && movement.Advancing ? 17 : 12;
            if (!directional && !keepJump && Math.Abs(diff) > turnThreshold)
            {
                if (!launching && movement.Advancing && distance > 6 &&
                    Math.Abs(diff) <= 32 &&
                    pose.Motion == SeatMotion.Normal)
                {
                    movement.Hold("W", null, false);
                    potProgress?.Held(Environment.TickCount64);
                }
                else
                    movement.Stop();
                await TurnAsync(diff);
                continue;
            }

            _ct.ThrowIfCancellationRequested();
            if (!snowDoor && mapAim != null && Math.Abs(diff) is >= 9 and <= 36)
            {
                movement.Hold("W", diff > 0 ? "D" : "A", false);
                await Task.Delay(180, _ct);
                movement.Hold("W", null, false);
                potProgress?.Held(Environment.TickCount64);
                continue;
            }
            var (first, second) = DirectionKeys(directional ? diff : 0);
            if (directional && !reportedKeys)
            {
                SoloProgress?.Invoke($"节点 {node.Id} · 按 {first}{second} 移动并核对位置");
                reportedKeys = true;
            }
            if (first == "W" && second == null && node.Mode is "walk" or "run" or "dash" &&
                pose.Motion == SeatMotion.Normal && Math.Abs(diff) <= 12)
            {
                if (groundMode == "continuous") await HoldPacedAsync(movement,node.Point,"W",null,Math.Abs(diff)<=8);
                else movement.HoldForward(groundMode, distance, Environment.TickCount64);
                leg = new StraightLeg(pose.Point, node.Point, heading, Environment.TickCount64);
            }
            else movement.Hold(first, second, false);
            potProgress?.Held(Environment.TickCount64);
            if (node.Mode == "fly")
            {
                launching = false;
                if (pose.Motion == SeatMotion.Normal && impulse.ElapsedMilliseconds > 360)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
            }
            else if (alignJump && firstJump)
            {
                // The approach can also be a strafe. Use the actor's
                // direction through the opening, not the key name.
                if (movement.Moving)
                {
                    doorRunAt ??= Environment.TickCount64;
                    if (Environment.TickCount64 - doorRunAt.Value >= 140 &&
                        (!westFace || distance <= 4.9) &&
                        (snowDoor ? pose.Point.Y is >= 9401.5 and <= 9403.8 && pose.Arrow is double facingDoor &&
                            Math.Abs(SeatVision.AngleDifference(180,facingDoor)) <= 21 :
                            DoorJumpAligned(previous!.Point, node.Point, pose.Point, pose.Arrow)))
                    {
                        Shots?.Stage(westFace || node.Point == WestRail ? "rail-jump" : "door-jump");
                        JumpIfDue();
                    }
                }
            }
            else JumpIfDue();
            // The next movement capture waits for a fresh window frame.
        }

        void JumpIfDue(bool inspectionAligned = false)
        {
            if ((inspectionRack || inspectionIce) && (!firstJump || !inspectionAligned)) return;
            if (!firstJump && (ridgeJump || rackCrossing) &&
                impulse.ElapsedMilliseconds < (ridgeJump ? 850 : 1400)) return;
            if (crossedResort || node.Mode != "jump" || climbedOnJump && !movement.Advancing ||
                !firstJump && impulse.ElapsedMilliseconds < 200) return;
            _ct.ThrowIfCancellationRequested();
            _game.Press("SPACE");
            firstJump = false;
            impulse.Restart();
        }
        if (potProgress != null) throw new NavigationFailure("路线节点移动时间已用完", stuck: true);
        throw new TimeoutException($"未确认到达路线坐标 ({node.Point.X:F1}, {node.Point.Y:F1})。");
    }

    private async Task LandAsync(SeatWaypoint node)
    {
        // The glider and landing action can change the relation between the
        // character and W. Establish a new reference on the ground.
        _bearing.Reset();
        var pose = await ReadPositionAsync();
        if (node.DirectGlide && pose.Point.DistanceTo(node.Point) > 4)
            throw new NavigationFailure("直飞未到路线落点，取消强制落地");
        var landing = _routeMap?.LandingAt(node.Id,node.Point);
        if (landing == null && pose.Motion != SeatMotion.Flying) return;
        if (landing != null)
        {
            _game.ReleaseAll();
            var start = Environment.TickCount64;
            WorldPoint? lastSafe = null;
            while (pose.Motion == SeatMotion.Flying && Environment.TickCount64-start <= landing.WindowMs)
            {
                bool safe = landing.Contains(pose.Point);
                Shots?.Stage(safe ? "drop-inside" : "drop-outside");
                Shots?.Pose(pose.Point,pose.Arrow,pose.Point.DistanceTo(landing.Center),"stop");
                if (lastSafe is WorldPoint prior && landing.Stable(prior,pose.Point))
                {
                    _ct.ThrowIfCancellationRequested();
                    Shots?.Stage("snow-plunge");
                    await HoldMouseAsync("left",65);
                    await Task.Delay(680,_ct);
                    break;
                }
                lastSafe = safe ? pose.Point : null;
                await Task.Delay(150,_ct);
                pose = await ReadPositionAsync(false,destination:node.Point);
            }
            if (pose.Motion == SeatMotion.Flying && Environment.TickCount64-start>landing.WindowMs)
                Shots?.Stage("snow-glide-down");
        }
        else if (GuardedSolo)
        {
            _game.Press("SPACE");
            await Task.Delay(Math.Max(650, node.LandingDelay), _ct);
        }
        else
        {
            if (node.LandingDelay > 0)
            {
                _game.Press("SPACE");
                await Task.Delay(node.LandingDelay, _ct);
                _game.Press("SPACE");
                await Task.Delay(300, _ct);
            }
            await HoldMouseAsync("left", 65);
        }
        var watch = Stopwatch.StartNew();
        bool retried = false;
        int landed = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(24))
        {
            await Task.Delay(240, _ct);
            pose = await ReadPositionAsync();
            if (pose.Motion != SeatMotion.Flying)
            {
                if (landing != null && pose.Motion == SeatMotion.Climbing)
                    throw new NavigationFailure("雪地着陆碰墙，未确认落地");
                if (++landed >= (landing != null ? 5 : 2))
                {
                    if (pose.Point.DistanceTo(node.Point) > 4)
                        throw new InvalidOperationException("落地后偏离路线目标。");
                    if (landing != null) Shots?.Stage("snow-landed");
                    return;
                }
                continue;
            }
            landed = 0;
            if (landing == null && !retried && watch.Elapsed >= TimeSpan.FromSeconds(2))
            {
                retried = true;
                if (node.DirectGlide && pose.Point.DistanceTo(node.Point) > 4)
                    throw new NavigationFailure("直飞未到路线落点，取消强制落地");
                if (GuardedSolo) _game.Press("SPACE");
                else await HoldMouseAsync("left", 65);
            }
        }
        throw new TimeoutException("未确认结束飞行。");
    }

    // The triangle describes travel, not the camera. Use it only to keep an
    // existing W press when a recent baseline confirms forward progress.
    private sealed class ForwardCourse(WorldPoint goal)
    {
        private WorldPoint? origin;
        private long since, confirmed;
        private double? course;
        internal void Reset()
        {
            origin = null;
            course = null;
        }

        internal bool Aligned(WorldPoint point, long now, double? arrow)
        {
            if (origin is not { } start || now - since > 900 || start.DistanceTo(point) > 8)
            {
                Reset();
                origin = point;
                since = now;
                return false;
            }
            double distance = point.DistanceTo(goal);
            if (start.DistanceTo(point) >= 2.5)
            {
                origin = point;
                since = now;
                course = start.DistanceTo(goal) - distance >= 2 ? TargetHeading(start, point) : null;
                confirmed = now;
            }
            if (course is not double travel || arrow is not double facing || now - confirmed > 400 ||
                distance <= 6 || distance > origin.Value.DistanceTo(goal) + 0.8) return false;
            double bearing = TargetHeading(point, goal);
            return Math.Abs(SeatVision.AngleDifference(travel, facing)) <= 18 &&
                Math.Abs(SeatVision.AngleDifference(travel, bearing)) <= 18 &&
                Math.Abs(SeatVision.AngleDifference(facing, bearing)) <= 12;
        }
    }

    // Require two consistent fixes after a gap or at a stationary checkpoint.
    private sealed class SeatRetry
    {
        private WorldPoint? position;
        private double? facing;
        private long stamp;

        internal void Miss() => position = null;

        internal bool Confirm(WorldPoint point, double? heading, long now)
        {
            bool stable = position is { } last && now - stamp is >= 45 and <= 850 &&
                last.DistanceTo(point) <= 1.5 &&
                (heading == null && facing == null || heading is double current && facing is double prior &&
                    Math.Abs(SeatVision.AngleDifference(current, prior)) <= 10);
            position = point;
            facing = heading;
            stamp = now;
            return stable;
        }
    }

    private async Task<Pose> ReadPositionAsync(bool heading = false, SeatMovement? movement = null,
        WorldPoint? destination = null, double radius = 0, ForwardCourse? course = null, bool checkpoint = false, bool snowLip = false)
    {
        var expected = _lastPosition ?? throw new InvalidOperationException("当前尚无可验证的传送落点，无法进行局部小地图定位。");
        bool recovered = false;
        bool located = false;
        long? hudMissingSince = null;
        SeatRetry? retry = null;
        long notifyAt = 750;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 30000)
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game, movement != null || heading || retry != null);
            if (frame != null && _pendingShield.HasValue) ObserveNextShieldFrame(frame);
            if (movement?.RecoverFromStall() == true)
            {
                retry = new SeatRetry();
                continue;
            }
            bool world = frame is not null && _vision.IsMain(frame);
            if (!world) _weatherMap?.Interrupt();
            long now = Environment.TickCount64;
            hudMissingSince = world ? null : hudMissingSince ?? now;
            var locatedAt = world ? Locate(frame!, expected) : null;
            if (world && snowLip && locatedAt == null && watch.ElapsedMilliseconds >= 480 &&
                expected.DistanceTo(SnowLaunch) < 14 &&
                _weatherMap?.Find(frame!, SnowLaunch, [5d / 3], 0, 13) is
                    { Layer: "MapBack_07", Score: >= .60 } snow && snow.Point.DistanceTo(expected) <= 10)
            {
                // The normal zoom estimate can drift against the cliff texture.
                // Require the same two fresh fixes as other position recovery.
                retry ??= new SeatRetry();
                locatedAt = (snow.Point, snow.Rotation);
                _mapScale = snow.Scale;
                _mapRotation = snow.Rotation;
                _lastMapFix = now;
            }
            if (locatedAt is { } estimate && estimate.Point.DistanceTo(expected) <= 28)
            {
                if (movement?.RecoverFromStall() == true)
                {
                    retry = new SeatRetry();
                    continue;
                }
                located = true;
                var motion = _vision.Motion(frame!);
                bool needDirection = heading && !(destination is { } end && estimate.Point.DistanceTo(end) <= radius &&
                    motion != SeatMotion.Climbing);
                // A scripted straight glide supplies neither heading nor a destination.
                double? arrow = heading || destination.HasValue
                    ? SeatArrow.Heading(frame!) + estimate.MapRotation : null;
                bool straight = movement is { Moving: true, Advancing: true } &&
                    motion == SeatMotion.Normal && retry == null;
                bool aligned = false, recenter = false, verified = false;
                if (straight && destination.HasValue)
                {
                    var reference = _bearing.Forward;
                    verified = _bearing.Observe(estimate.Point, arrow, now);
                    recenter = verified && course != null && reference is double planned &&
                        arrow is double actual && Math.Abs(SeatVision.AngleDifference(actual, planned)) > 35 &&
                        Math.Abs(SeatVision.AngleDifference(actual, TargetHeading(estimate.Point, destination.Value))) > 30;
                    aligned = course?.Aligned(estimate.Point, now, arrow) == true;
                }
                else
                {
                    _bearing.Interrupt();
                    course?.Reset();
                }
                bool start = needDirection && movement?.Moving != true;
                bool anchor = needDirection && _bearing.Forward == null;
                bool check = start && motion == SeatMotion.Normal && (checkpoint || anchor);
                if (!needDirection || arrow.HasValue || !check && !anchor && retry == null &&
                    straight && _bearing.Forward.HasValue)
                {
                    if ((retry != null || check) && !(retry ??= new SeatRetry()).Confirm(estimate.Point, needDirection ? arrow : null, now))
                    {
                        movement?.Stop();
                        await Task.Delay(70, _ct);
                        continue;
                    }
                    if (anchor && arrow is double facing)
                    {
                        if (motion == SeatMotion.Normal && movement?.Moving != true)
                            await CenterAsync(facing);
                        else
                            _bearing.Reset(facing);
                    }
                    _lastPosition = estimate.Point;
                    if (_routeMap != null && _mapScale is >= .34 and <= 1.72)
                        _routeMap.Observe(Overlay, estimate.Point, _mapScale.Value, estimate.MapRotation);
                    if (notifyAt > 750) Diagnostic?.Invoke("seat-fix-restored");
                    return new Pose(estimate.Point, _bearing.Forward, motion, arrow,
                        WaitMs: retry != null ? watch.ElapsedMilliseconds : 0, OnBearing: aligned, Recenter: recenter, VerifiedForward: verified);
                }
            }
            else
            {
                located = false;
                Overlay?.ClearPath();
            }
            _bearing.Interrupt();
            course?.Reset();
            movement?.Stop();
            movement?.RecoverFromStall();
            // Pot navigation already filters brief weather gaps. If the gap
            // persists, require the same fresh fixes before resuming movement.
            if (retry != null || !IsPotRoute || watch.ElapsedMilliseconds >= 750)
            {
                (retry ??= new SeatRetry()).Miss();
                if (watch.ElapsedMilliseconds >= notifyAt)
                {
                    Diagnostic?.Invoke(located ? "seat-heading-retry" : "seat-position-retry");
                    if (!located)
                    {
                        _weatherMap?.Interrupt();
                        _mapScale = null;
                    }
                    notifyAt = notifyAt == 750 ? 10000 : notifyAt + 10000;
                }
            }
            if (!recovered && frame != null && hudMissingSince is long missing && now - missing >= 1_000)
            {
                // Never advance the route using the old coordinates. Only a new local match can resume it.
                _game.ReleaseAll();
                await _game.ReturnMainAsync(_ct, TimeSpan.FromSeconds(45));
                _bearing.Reset();
                if (SoloPots && _game is GameWindow { RevivedNearby: true })
                    throw new NavigationFailure("已就近复苏，重新开始当前路线");
                _recoveries++;
                recovered = true;
                hudMissingSince = null;
                watch.Restart();
                continue;
            }
            await Task.Delay(
                retry != null ? (watch.ElapsedMilliseconds < 1200 ? 95 : 300) :
                SoloPots && located && watch.ElapsedMilliseconds < 850 ? 55 : SeatTeleport.PollInterval(watch.Elapsed), _ct);
        }
        throw new NavigationFailure(located ? "已定位，无法确认小地图角色三角箭头" : "小地图定位失败或坐标跳变");
    }

    private (WorldPoint Point, double MapRotation)? Locate(Mat frame, WorldPoint expected, string? arrivalLayer = null)
    {
        var now = Environment.TickCount64;
        double limit = _lastPosition == null ? 12 : _lastMapFix == 0 ? 24 :
            Math.Clamp(7 + (now - _lastMapFix) * 0.016, 7, 28);
        if (IsPotRoute || _mapLayer != null)
        {
            _weatherMap ??= new PotMinimapWeather(AppContext.BaseDirectory, _mapLayer?.Area ?? "snow");
            if (_weatherMap.Observe(frame, expected, _mapScale, _mapRotation, limit, now) is { } local)
            {
                if (arrivalLayer != null && local.Layer != arrivalLayer) return null;
                _mapScale = local.Scale;
                _lastMapFix = now;
                return (local.Point, local.Rotation);
            }
            // A new layer or scale must be confirmed before moving. A pending match
            // must not be overridden by SIFT on that same frame.
            if (_mapLayer != null || !_weatherMap.CanTryFeatures) return null;
        }
        if (_vision.LocateMinimap(MiniMap, frame, expected) is { } fit)
        {
            var center = fit.ToMap(SeatVision.MiniMap.Width / 2.0, SeatVision.MiniMap.Height / 2.0);
            var point = SeatMapFeatures.WorldPosition(center, 2048);
            if (!IsPotRoute) return (point, fit.Rotation);
            if (point.DistanceTo(expected) <= limit && _weatherMap!.Plausible(frame, point, fit.Scale / 2, fit.Rotation, now))
            {
                _mapScale = fit.Scale / 2;
                _mapRotation = fit.Rotation;
                _lastMapFix = now;
                return (point, fit.Rotation);
            }
        }
        return null;
    }

    private static double TargetHeading(WorldPoint current, WorldPoint target)
        => Math.Atan2(current.Y - target.Y, current.X - target.X) * 180 / Math.PI;

    // The marker follows the actor. A stationary mouse turn does not rotate it.
    // Re-anchor with middle click, then verify the predicted W direction only
    // against a fresh stretch of map travel and two consistent triangle readings.
    private sealed class ArrowReference
    {
        public double? Forward { get; private set; }
        private WorldPoint? origin;
        private double? prior;
        private long since;
        private int pendingMove;
        private double before;
        private double units = 4.8;
        public bool NeedsConfirmation => pendingMove != 0;

        public void Reset(double? bearing = null)
        {
            Forward = bearing;
            pendingMove = 0;
            Interrupt();
        }

        public void Interrupt()
        {
            origin = null;
            prior = null;
        }

        internal int Plan(double difference, bool hall = false)
        {
            if (Forward is not double start || NeedsConfirmation) return 0;
            before = start;
            // Grounded hall turns measured 30 degrees for 326 counts and
            // 55 for 582. Keep this initial scale local to the hall.
            double scale = hall ? 10.65 : units;
            pendingMove = (int)Math.Round(Math.Clamp(difference * scale, -1440, 1440));
            Forward = start + pendingMove / scale;
            Interrupt();
            return pendingMove;
        }

        internal bool Observe(WorldPoint point, double? arrow, long now)
        {
            if (arrow is not double facing) { Interrupt(); return false; }
            if (origin is not { } start || now - since > 950 || start.DistanceTo(point) > 9)
            {
                origin = point;
                since = now;
                prior = facing;
                return false;
            }
            bool stable = prior is double last && Math.Abs(SeatVision.AngleDifference(facing, last)) <= 10;
            prior = facing;
            if (!stable || now - since < 85 || start.DistanceTo(point) < 1.9) return false;
            origin = point;
            since = now;
            if (Math.Abs(SeatVision.AngleDifference(TargetHeading(start, point), facing)) > 23) return false;
            double delta = SeatVision.AngleDifference(facing, before);
            if (NeedsConfirmation && Math.Abs(delta) is >= 25 and <= 145 &&
                pendingMove / delta is >= 0.5 and <= 16 && Math.Abs(pendingMove / units) < 150 &&
                Math.Abs(SeatVision.AngleDifference(facing, Forward!.Value)) <= 20)
                units = 0.35 * units + 0.65 * pendingMove / delta;
            pendingMove = 0;
            Forward = facing;
            return true;
        }
    }

    private readonly ArrowReference _bearing = new();

    private async Task CenterAsync(double arrow)
    {
        _ct.ThrowIfCancellationRequested();
        Shots?.Stage("camera-recenter");
        await HoldMouseAsync("middle", 65);
        await Task.Delay(235, _ct);
        _bearing.Reset(arrow);
    }

    // Movement orders predict the camera. Only an observed arrow can
    // authorize speed. Keep large errors independent of the lane snap limit.
    private static bool CanAccelerate(double? arrow, double desired) =>
        arrow is double a && Math.Abs(SeatVision.AngleDifference(desired,a)) <= 18;
    private static bool BrakeForHeading(double? arrow, double desired) =>
        arrow is double a && Math.Abs(SeatVision.AngleDifference(desired,a)) > 35;

    private void StopForHeading(SeatMovement movement)
    {
        movement.Stop();
        _game.ReleaseAll();
        _bearing.Reset();
        _weatherMap?.Interrupt();
        Shots?.Stage("heading-brake");
        Overlay?.Log("严重偏航，已停止，重新确认朝向");
    }

    private static bool NeedsCourseAdjustment(double difference, double distance) =>
        distance > 8 && Math.Abs(difference) is > 7 and <= 35 &&
        distance * Math.Abs(Math.Sin(difference * Math.PI / 180)) > 2.1;

    private async Task TurnAsync(double difference, bool opening = false, bool hall = false)
    {
        _ct.ThrowIfCancellationRequested();
        int delta = _bearing.Plan(difference, hall);
        if (delta == 0) return;
        _game.Move(delta, 0);
        // Give a large spawn turn time to settle before the first W. A
        // stationary triangle cannot confirm the turn and must not be polled.
        await Task.Delay(opening && Math.Abs(difference) > 45 ? 260 : 110, _ct);
    }

    private async Task ExecuteAsync(IReadOnlyList<SeatCommand> commands, SeatMovement? forward)
    {
        bool transferred = false;
        try
        {
            foreach (var command in commands)
            {
                _ct.ThrowIfCancellationRequested();
                switch (command.Name)
                {
                    case "wait":
                        // Sample inside a long scripted wait. A minimap match after the
                        // delay would add recognition latency to every timed key sequence.
                        long due = Environment.TickCount64 + command.A;
                        if (_liftPickup != null)
                        {
                            while (due - Environment.TickCount64 > 40)
                            {
                                _liftPickup.Poll(_ct);
                                if (due - Environment.TickCount64 > 40) await Task.Delay(32, _ct);
                            }
                        }
                        else await Task.Delay(command.A >= 300 ? command.A - 100 : command.A, _ct);
                        if (command.A >= 300 && _lastPosition is { } expected)
                        {
                            using var frame = GameVision.CaptureIfAvailable(_game);
                            if (frame != null && _vision.IsMain(frame) && Locate(frame, expected) is { } estimate && estimate.Point.DistanceTo(expected) <= 28)
                                _lastPosition = estimate.Point;
                        }
                        if (due > Environment.TickCount64)
                            await Task.Delay((int)Math.Max(0, due - Environment.TickCount64), _ct);
                        break;
                    case "keydown": _game.KeyDown(command.Key); break;
                    case "keyup":
                        _game.KeyUp(command.Key);
                        if (command.Key == "E" && IsPotRoute)
                        {
                            Shots?.Stage("skill-e-released");
                            _liftPickup?.Start();
                        }
                        break;
                    case "keypress": _game.Press(command.Key); break;
                    case "click": await HoldMouseAsync(command.Key, ScriptClickMs); break;
                    case "attack": await HoldMouseAsync("left", Math.Max(20, command.A)); break;
                    case "moveby":
                        _game.Move(command.A, command.B);
                        _bearing.Reset();
                        break;
                    case "hold":
                        _game.KeyDown(command.Key);
                        try { await Task.Delay(command.A, _ct); }
                        finally { _game.KeyUp(command.Key); }
                        break;
                    default: throw new NotSupportedException($"路线动作 {command.Name} 不受支持。");
                }
            }
            if (IsPotRoute && commands.Any(c => c.Name is "click" or "attack" || c.Key is "E" or "Q"))
                _bearing.Reset();
            if (forward != null)
            {
                _ct.ThrowIfCancellationRequested();
                forward.Hold("W", null, false);
                transferred = true;
            }
        }
        finally
        {
            if (!transferred) _game.ReleaseAll();
        }
    }

    private async Task HoldMouseAsync(string button, int milliseconds)
    {
        _ct.ThrowIfCancellationRequested();
        _game.MouseDown(button);
        try { await Task.Delay(milliseconds, _ct); }
        finally { _game.MouseUp(button); }
    }

    private void RequireActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ct.ThrowIfCancellationRequested();
    }

    public void ReleaseMaps()
    {
        _miniMap?.Dispose();
        _miniMap = null;
        _weatherMap?.Dispose();
        _weatherMap = null;
        _teleport.ReleaseMap();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _miniMap?.Dispose();
        _miniMap = null;
        _weatherMap?.Dispose();
        _weatherMap = null;
        _teleport.Dispose();
        _vision.Dispose();
    }

    private readonly record struct Pose(WorldPoint Point, double? Forward, SeatMotion Motion, double? Arrow = null, long WaitMs = 0, bool OnBearing = false, bool Recenter = false, bool VerifiedForward = false);
}
