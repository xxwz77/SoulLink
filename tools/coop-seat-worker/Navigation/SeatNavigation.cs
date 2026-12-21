using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Only controlled navigation messages can cross the worker boundary.
internal sealed class NavigationFailure(string detail, bool stuck = false) : InvalidOperationException(detail)
{
    internal bool Stuck { get; } = stuck;
    internal bool RetryMotion { get; init; }
    // A missing camera observation does not invalidate a navigation checkpoint.
    internal bool CameraUnconfirmed { get; init; }
    internal bool WorldTimeout { get; init; }
    private bool Revived { get; init; }
    internal static NavigationFailure AfterRevival() => new("已就近复苏，重新开始当前路线") { Revived = true };
    internal static bool CanRetryAfterRevival(Exception error) =>
        error.GetBaseException() is NavigationFailure { Revived: true };
    internal string? ReasonCode { get; init; }
}

internal sealed partial class SeatNavigation : IDisposable
{
    private readonly string _bgiRoot;
    private readonly IGameWindow _game;
    private readonly CancellationToken _ct;
    private readonly SeatVision _vision;
    private readonly SeatTeleport _teleport;
    private SeatTeleportCatalog? _catalog;
    // Keep the same verified snapshot across map releases and subsequent teleports.
    internal MapPack? FileMap { get; init; }
    internal IMapFeatures? PreflightMap { init => _miniMap = value; }
    private IMapFeatures? _miniMap;
    private PotMinimapWeather? _weatherMap;
    private SeatMapLayer? _mapLayer;
    private string? _confirmedMapLayer, _lastMeasuredLayer;
    private double? _mapScale, _confirmedScale;
    private double _mapRotation;
    private long _lastMapFix, _lastMapCalibration = -60_000;
    private WorldPoint? _lastPosition;
    private int _recoveries;
    private bool _disposed;

    public SeatNavigation(string bgiRoot, IGameWindow game, CancellationToken ct)
    {
        _bgiRoot = bgiRoot;
        _game = game;
        _ct = ct;
        _vision = new SeatVision(bgiRoot);
        _teleport = new SeatTeleport(bgiRoot, game, _vision, ct, () => Catalog)
        {
            MiniFeatures = () => _miniMap
        };
    }

    // Optional, display-only projection. Control and map recognition never read it.
    internal IReadOnlyDictionary<int, GameWindow.NavigationOverlay.Backdrop>? DisplayMap { get; set; }
    internal string? DisplayTitle { get; set; }
    private RouteSurfaceReview? _surfaceReview;
    private int _reviewNode;
    internal double? ReviewZ(WorldPoint fix, SeatMotion motion) => _surfaceReview?.GroundZ(_reviewNode, fix, motion);

    public string Avatar { get; set; } = "";
    internal string? TravelAvatar { get; private set; }
    internal Func<string, CancellationToken, Task<string>>? VerifyStrategyAvatar { get; set; }
    public Func<string, Task>? Rendezvous { get; set; }
    internal bool FullPotSync { get; set; }
    public Func<CancellationToken, Func<Task>?, Task>? CollectArtifacts { get; set; }
    internal PotParty? StrategyParty { get; set; }
    internal Func<PotParty.LiftPickup>? BeginLiftPickup { get; set; }
    private PotParty.LiftPickup? _liftPickup;
    internal bool MoreSoloRoutes { get; set; }
    internal DebugShots? Shots { get; set; }
    internal Action<string>? Diagnostic
    {
        get => _teleport.Diagnostic;
        set => _teleport.Diagnostic = code =>
        {
            if (Overlay != null && ExecutionDiagnostics.Phase(code) is { } text) Overlay.Log(text);
            value?.Invoke(code);
        };
    }

    // A scripted wait can be at a separate, authored destination. Keep its
    // movement and second barrier, but don't start another scan on the way.
    private static bool SamePickup(SeatWaypoint first, SeatWaypoint second) =>
        first.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        second.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (first.Point == second.Point ||
         first is { Type: "target", Strategy: not null } &&
         second is { Type: "target", Strategy: null, Action: "combat_script", Commands: [{ Name: "wait" }] });

    internal static bool LootPoint(SeatWaypoint[] nodes, int i) =>
        nodes[i].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (i + 1 == nodes.Length || !SamePickup(nodes[i], nodes[i + 1]));
    internal static bool LootArrival(SeatWaypoint[] nodes, int i) =>
        nodes[i].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (i == 0 || !SamePickup(nodes[i - 1], nodes[i]));

    // i is zero based. replayThrough counts nodes already completed before
    // recovering at the last teleport. Local groups use one meeting per pot.
    private static string? PotMeeting(SeatWaypoint[] nodes, int i, bool full, int replayThrough)
    {
        if (i < replayThrough) return null;
        var node = nodes[i];
        if (node.Type == "teleport") return full ? $"tp_{node.Id}" : null;
        if (!node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal)) return null;
        return full || LootArrival(nodes, i) ? node.SyncPoint : null;
    }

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
    internal Action<string>? FileRouteMessage { get; set; }

    public async Task RunAsync(string absoluteJsonPath, bool soloRider = false)
    {
        RequireActive();
        var nodes = SeatRoute.Read(absoluteJsonPath, Avatar);
        await RunNodesAsync(nodes, Path.GetFileName(absoluteJsonPath),
            soloRider && ExecutionData.Route(absoluteJsonPath) == null && nodes[0].TravelInterrupt == null);
    }

    internal Task RunFileAsync(SeatWaypoint[] nodes)
    {
        RequireActive();
        return RunNodesAsync(nodes, "BGI");
    }

    private bool _retryMapOnMiss;
    private async Task RunNodesAsync(SeatWaypoint[] nodes, string name, bool soloRider = false)
    {
        // The caller supplies optional synchronization and pickup hooks.
        // Motion, camera, map selection and timings depend only on the file
        // and measured game state. No task ID or account affects steering.
        var authored = nodes;
        var rendezvous = Rendezvous;
        bool pickup = CollectArtifacts != null || BeginLiftPickup != null;
        bool useRider = (nodes[0].MavuikaTravel || soloRider) && StrategyParty != null;
        if (rendezvous is null && SoloProgress is null && nodes.Any(node => node.SyncPoint.Length > 0))
            throw new InvalidOperationException("此路线需要联机同步回调。");
        var teleportPoints = nodes.Where(node => node.Type == "teleport")
            .ToDictionary(node => node.Id, node => Catalog.Resolve(node.Point, node.Action == "force_tp"));
        var preflight = new NavigationMap(nodes, teleportPoints);
        var navigationMap = preflight;
        // The executor owns the lifetime of the overlay for every map run.
        // Saving debug images is independent of positioning and presentation.
        using var display = _game is GameWindow window ? new GameWindow.NavigationOverlay(window) : null;
        try
        {
            Overlay = display;
            using var sensor = display == null ? null : new SceneSensor(display);
            _scene = sensor;
            display?.Begin(DisplayTitle ?? Path.GetFileNameWithoutExtension(name));
            Diagnostic?.Invoke("navigation-start");
            using var movement = new SeatMovement(_game);
            using var releaseOnCancel = pickup ? _ct.Register(_game.ReleaseAll) : default;
            movement.OnResume = ms =>
            {
                if (ms < 150) return;
                Shots?.Resume(ms);
                Diagnostic?.Invoke(FormattableString.Invariant($"resume-{ms}"));
            };
            _bgiRouteStarted = Environment.TickCount64;
            _skillTimes = null;
            var interrupt = nodes[0].TravelInterrupt is { } profile ? new TravelInterruptSession(profile) : null;
            MavuikaTravel? travel = null;
            int index = 0;
            var recovery = pickup && VerifyPotRestart != null ? new PotRouteRecovery() : null;
            WorldPoint? hintArrival = null;
            WorldPoint? liftTarget = null;
            bool hallPlatform = false;
            bool? movedByOrientation = null;
            SeatWaypoint? lastOrientation = null;

            async Task<IReadOnlyList<SeatCommand>> TeamCommandsAsync(SeatWaypoint action)
            {
                var lineup = await StrategyParty!.StrategyPartyAsync(_ct);
                Avatar = lineup.Active;
                var team = lineup.Members.Select(PotRoutes.AvatarKey).ToHashSet(StringComparer.Ordinal);
                var result = SeatRoute.Compile(action.Strategy!, Avatar, file: true, team: team);
                if (result.Length == 0)
                    SoloProgress?.Invoke($"节点 {action.Id} · 队内无匹配角色，跳过本段策略");
                return result;
            }

            while (index < nodes.Length)
            {
                _ct.ThrowIfCancellationRequested();
                var node = nodes[index++];
                var previousNode = lastOrientation ?? (index > 1 ? nodes[index - 2] : null);
                lastOrientation = null;
                movement.BeginLeg();
                movement.LimitSprint = false;
                bool traversing = false;
                if (node.Type == "teleport")
                {
                    _routeMap = null;
                    hintArrival = null;
                    _scene?.Reset();
                }
                if (node.Type == "teleport" || index == 1)
                    _surfaceReview = DisplayMap?.GetValueOrDefault(node.Id)?.Review;
                _reviewNode = node.Id;
                _groundReleases = 0;
                display?.SelectPoint(nodes, index - 1, DisplayMap);
                _scene?.Select(nodes, index - 1, hintArrival);
                _routeMap?.Advance(index);
                _retryMapOnMiss = node.RetryMapOnMiss;
                Diagnostic?.Invoke("node-" + node.Id);
                var action = node.Type == "teleport" ? "传送" : node.Type == "orientation" ? "调整朝向" :
                    node.Mode == "fly" ? "飞行" : "移动";
                SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · {action}");
                try
                {
                    // A previous leg can finish before the rider's normal braking window.
                    if ((node.Curve != null || node.Corridor != null) && travel?.Engaged == true)
                        await travel.LeaveAsync(movement);
                    var walking = soloRider && pickup && travel != null
                        ? WalkingLeg.Plan(node, index < nodes.Length ? nodes[index] : null,
                            movedByOrientation == true, _liftPickup != null) : default;
                    if (walking.Walk && previousNode?.Mode != "fly" && travel!.CanResumeWalk)
                    {
                        await travel.SelectAsync(movement);
                        if (travel.Selected) Diagnostic?.Invoke("walk-resume");
                    }
                    // A solo guest may execute generic actions as the rider.
                    // Pot skills and named strategies keep their original actor.
                    bool keepActor = soloRider && (!pickup || WalkingLeg.MovementOnly(node)) && travel?.Engaged == false &&
                        node.Type != "teleport" && node.Strategy == null && node.SyncPoint.Length == 0;
                    if (!keepActor && !walking.ActionAtEnd && travel?.Selected == true && (node.Type is "teleport" or "orientation" ||
                        node.Commands.Count > 0 || node.SyncPoint.Length > 0 || node.Strategy != null ||
                        node.Action is not ("" or "stop_flying")))
                        await travel.RestoreAsync(movement);
                    if (node.Type == "teleport")
                    {
                        hallPlatform = false;
                        movedByOrientation = null;
                        await TeleportAsync(teleportPoints[node.Id], SoloProgress is { } report
                            ? stage => report($"节点 {index}/{nodes.Length} · {stage}") : null);
                        hintArrival = teleportPoints[node.Id].Arrival;
                        if (_lastPosition is { } measuredLanding)
                            navigationMap = preflight.WithLanding(index - 1, measuredLanding);
                        if (useRider)
                        {
                            travel = new MavuikaTravel(this, StrategyParty!, soloRider);
                            await travel.InspectAsync();
                            if (soloRider && travel.CanSelect) await travel.SelectAsync(movement);
                        }
                        _routeMap = new RouteProjection(nodes, index, false, navigationMap.Arrival(index - 1),
                            reviewed: false, navigationMap: navigationMap);
                        if (_lastPosition is { } landing && _mapScale is >= .34 and <= 1.72)
                            _routeMap.Observe(landing);
                        // V2 has a real arrival barrier for every teleport. A
                        // checkpoint recovery must not advance the team again.
                        if (rendezvous != null)
                        {
                            string? point = pickup ? PotMeeting(authored, index - 1, FullPotSync, recovery?.ReplayThrough ?? 0) : $"tp_{node.Id}";
                            if (point != null) await rendezvous(point).WaitAsync(_ct);
                        }
                        if (recovery != null) recovery.Checkpoint = index;
                        continue;
                    }

                    if (node.RouteLog is { } message)
                    {
                        // Route-authored text is not a diagnostic code or a failure stage.
                        if (FileRouteMessage != null) FileRouteMessage.Invoke($"节点 {node.Id} · {message}");
                        else if (SoloProgress is { } report) report($"节点 {node.Id} · {message}");
                        else Diagnostic?.Invoke("route-log-" + node.Id);
                    }
                    // Named movement may be absent from the initial parse. Resolve
                    // it once before facing, and carry only the executed commands
                    // into the following leg. Keep synchronized actions behind their barrier.
                    bool teamScript = node.Strategy != null && StrategyParty != null;
                    bool resolved = teamScript && node.Type == "orientation" && node.SyncPoint.Length == 0;
                    if (resolved) node = node with { Commands = await TeamCommandsAsync(node) };
                    if (node.Type == "orientation") lastOrientation = node;
                    if (index < nodes.Length && IsApproachHint(node, nodes[index]) &&
                        _lastPosition is { } here && here.DistanceTo(node.Point) <= 1.3)
                        continue; // No bearing exists when the orientation point coincides with the player.
                    if (!resolved && index < nodes.Length && IsTransform(node, nodes[index]))
                    {
                        await TransformAsync(node, previousNode is { Type: "path" } ? previousNode.Point : null);
                        // The confirmed transformation now owns the controls.
                        // A character switch at its endpoint is invalid.
                        if (soloRider && !pickup) travel = null;
                        continue;
                    }
                    if (node.Type == "orientation" && index < nodes.Length &&
                        nodes[index].DirectGlide && nodes[index].Point == node.Point &&
                        node.Commands is [{ Name: "wait", A: var launchWait }] && node.SyncPoint.Length == 0)
                    {
                        // Respect a launch wait while the camera is locked after loading.
                        await Task.Delay(launchWait, _ct);
                        _bearing.Reset();
                        await FaceAsync(node.Point, scripted: true);
                        continue;
                    }
                    if (node.Action == "up_down_grab_leaf")
                    {
                        movement.Stop();
                        using var leafFrames = ObserveActionFrames(node, false);
                        await GrabLeafAsync(node);
                        _routeMap?.ConfirmArrival(index);
                        movedByOrientation = true;
                        lastOrientation = null;
                        continue;
                    }
                    traversing = true;
                    var controller = navigationMap.Controller(index - 1, movedByOrientation);
                    if (node.Type != "orientation") movedByOrientation = null;
                    if (node.Type == "orientation")
                    {
                        Task FaceNodeAsync() => FaceAsync(node.Point, groundOnly: hallPlatform,
                            scripted: node.Action == "combat_script" && MovesCamera(node.Commands));
                        if (pickup && _liftPickup == null)
                            await RunPotMotionAsync(node, movement, null, travel, FaceNodeAsync);
                        else await FaceNodeAsync();
                        if (node.Action == "combat_script")
                            await Task.Delay(OrientationSettleMs, _ct);
                    }
                    else if (node.DirectGlide)
                        await GlideAsync(node, movement, controller?.Segment ??
                            throw new NavigationFailure("飞行节点缺少导航线。"));
                    else if (hallPlatform && node.Curve == null && node.Corridor == null && node.Mode is "dash" or "run")
                        await WalkPlatformAsync(nodes[index - 2], node, movement, soloRider ? travel : null);
                    else
                    {
                        Task MoveNodeAsync() => MoveAsync(node, movement, index < nodes.Length ? nodes[index] : null, previousNode,
                            preview: PreviewDistance(nodes, index - 1),
                            horizon: RouteHorizon.Read(nodes, index - 1, controller is { ScriptedEntry: false } ? controller.Segment.Start : null), interrupt: interrupt,
                            route: controller, travel: travel != null && (travel.Engaged || walking.Ride ||
                                MavuikaTravel.Eligible(node, controller, travel.ReturningRider)) ? travel : null,
                            stayMounted: walking.StayMounted,
                            continuation: walking.Ride ? walking.RidingDistance(nodes, index - 1) :
                                travel != null ? MavuikaTravel.LookAhead(nodes, index - 1, controller,
                                travel.ReturningRider) : 0,
                            straightRun: travel != null ? MavuikaTravel.StraightRun(nodes, index - 1, controller) : 0);
                        if (pickup && _liftPickup == null && interrupt == null && CanCorrectPotLeg(node, controller))
                            await RunPotMotionAsync(node, movement, controller, travel, MoveNodeAsync, index < nodes.Length ? nodes[index] : null);
                        else await MoveNodeAsync();
                    }

                    traversing = false;
                    if (walking.ActionAtEnd && travel?.Selected == true)
                        await travel.HandOffAsync(movement);
                    else if (walking.StayMounted && travel?.Engaged == true)
                        Diagnostic?.Invoke("travel-continue");
                    if (node.Action != "stop_flying") _routeMap?.ConfirmArrival(index);
                    // AdditionalPassed covers only measured, action-free, same-layer
                    // transit nodes. The first stop is always executed normally.
                    if (controller is { AdditionalPassed: > 0 })
                    {
                        for (int n = 0; n < controller.AdditionalPassed; n++)
                        {
                            _routeMap?.Advance(++index);
                            _routeMap?.ConfirmArrival(index);
                            Diagnostic?.Invoke("route-crossed-" + nodes[index-1].Id);
                        }
                        liftTarget = null;
                        continue;
                    }
                    bool pot = pickup && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);
                    using var actionFrames = ObserveActionFrames(node, pot);
                    if (pot && LootArrival(authored, index - 1))
                    {
                        Overlay?.Log("到达拾取点，开始扫描");
                        _liftPickup = BeginLiftPickup?.Invoke();
                        if (_liftPickup != null)
                        {
                            Shots?.Stage("loot-arrival");
                            _liftPickup.Start();
                            _liftPickup.Poll(_ct);
                        }
                    }
                    if (pot && rendezvous != null && PotMeeting(authored, index - 1, FullPotSync, recovery?.ReplayThrough ?? 0) is { } meeting)
                    {
                        // A second action at the same coordinates has its own
                        // barrier. Keep scanning while waiting, do not act early.
                        await WaitAtPotAsync(rendezvous(meeting), _liftPickup);
                    }
                    else if (!pickup && rendezvous != null && node.SyncPoint.Length > 0)
                        await rendezvous(node.SyncPoint).WaitAsync(_ct);

                    if (liftTarget != node.Point) liftTarget = null;
                    var commands = teamScript && !resolved ? await TeamCommandsAsync(node) : node.Commands;
                    if (node.Type == "orientation")
                    {
                        lastOrientation = node with { Commands = commands };
                        movedByOrientation = movedByOrientation == true || RouteCourse.MovesOrigin(lastOrientation);
                    }
                    if (node.Action == "stop_flying")
                    {
                        traversing = !pot;
                        await LandAsync(node, controller, index < nodes.Length ? nodes[index] : null);
                        traversing = false;
                        if (travel?.Engaged == true) await travel.LeaveAsync(movement);
                        _routeMap?.ConfirmArrival(index);
                        hallPlatform = node.DirectGlide;
                    }
                    else if (node.Action == "fight")
                    {
                        movement.Stop();
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 战斗");
                        await FightAsync();
                    }
                    else if (commands.Count > 0 && commands[0].Name == "bgi-gather")
                    {
                        movement.Stop();
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 采集");
                        await GatherAsync(commands);
                    }
                    else if (commands.Count > 0)
                    {
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 执行动作");
                        // Keep scripted keys down through the configured tail. Transfer W
                        // to the movement watchdog only after the last scripted wait.
                        bool lift = !teamScript && pickup && UsesPotLift(Avatar, node, commands);
                        if (lift) await HoldPotAsync(node.Point, movement, false);
                        bool carryW = index < nodes.Length && TransfersForward(node with { Commands = commands }, nodes[index]);
                        await ExecuteAsync(ExecutionCommands(commands, carryW), carryW ? movement : null,
                            verifyLift: previousNode != null && IsTransform(previousNode, node) &&
                                commands.Any(c => c is { Name: "keypress", Key: "E" }));
                        if (lift)
                        {
                            liftTarget = node.Point;
                            await ConfirmLiftAsync(node.Point, movement, commands);
                            await HoldPotAsync(node.Point, movement, true);
                            Shots?.Stage("skill-hold-complete");
                        }
                    }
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
                        else if (CollectArtifacts is { } collect)
                        {
                            Func<Task>? returnToPot = liftTarget == node.Point && rendezvous != null
                                ? () => HoldPotAsync(node.Point, movement, false) : null;
                            await collect(_ct, returnToPot);
                            if (rendezvous != null) await rendezvous("loot_" + node.SyncPoint[6..]).WaitAsync(_ct);
                        }
                        liftTarget = null;
                    }
                }
                catch (Exception ex) when (recovery != null &&
                    recovery.CanRestart(ex, traversing, _liftPickup != null, _ct,
                        soloTeleport: rendezvous == null && node.Type == "teleport"))
                {
                    movement.Stop();
                    _game.ReleaseAll();
                    movement.RecoverFromStall();
                    _bearing.Reset();
                    _ct.ThrowIfCancellationRequested();
                    int restart = node.Type == "teleport" ? index : recovery.Checkpoint;
                    Diagnostic?.Invoke("pot-replay");
                    var goal = authored[Math.Max(index - 1, recovery.ReplayThrough)];
                    var message = $"节点 {node.Id} · 核对身份后从传送点 {nodes[restart - 1].Id} 重试 " +
                        $"{recovery.Attempts + 1}/{PotRouteRecovery.MaxAttempts}，沿路线赶往节点 {goal.Id}";
                    PotRestartProgress?.Invoke(message);
                    Overlay?.Log(message);
                    index = await recovery.RestartAsync(VerifyPotRestart!, _ct, restart, index);
                    nodes = recovery.TravelNodes(authored, index);
                    // Teleport builds a new projection from the verified landing.
                    // Do not inherit a scripted heading or a previous measured start.
                    navigationMap = preflight;
                    lastOrientation = null;
                    movedByOrientation = null;
                    liftTarget = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException($"{name} · 节点 {node.Id} 执行失败。{ex.Message}", ex);
                }
            }
            if (travel?.Selected == true) await travel.RestoreAsync(movement);
            if (display != null)
                Diagnostic?.Invoke(display.PathRendered ? "navigation-rendered" : "navigation-no-frame");
        }
        finally
        {
            _retryMapOnMiss = false;
            _scene = null;
            Overlay = null;
            _routeMap = null;
            _bgiRouteStarted = null;
            fightSettings = null;
            fightScript = null;
            fightMembers = null;
            TravelAvatar = null;
            _skillTimes = null;
            _game.ReleaseAll();
            _liftPickup?.Dispose();
            _liftPickup = null;
        }
    }

    internal static readonly WorldPoint Mingyun = new(-256.0605, 628.7695);

    internal async Task RecoverAtMingyunAsync()
    {
        RequireActive();
        var target = Catalog.Resolve(Mingyun, false);
        if (target is not { Type: "Goddess", Country: "璃月" }) throw new InvalidDataException();
        try
        {
            await TeleportAsync(target);
            await Task.Delay(2200, _ct);
        }
        finally
        {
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

    private SeatTeleportCatalog Catalog => _catalog ??= FileMap?.Teleports ?? new SeatTeleportCatalog(_bgiRoot);
    private IMapFeatures MiniMap => _miniMap ??= FileMap?.OpenRouteMatcher(_bgiRoot)
        ?? ExecutionData.SharedMap(2048) ?? new SeatMapFeatures(_bgiRoot, 2048);

    private async Task TeleportAsync(SeatTeleportPoint point, Action<string>? progress = null)
    {
        WorldPoint? mapHint = _mapLayer == null && _lastMapFix > 0 &&
            Environment.TickCount64 - _lastMapFix is >= 0 and <= 10000 ? _lastPosition : null;
        if (_mapLayer != point.Layer)
        {
            _weatherMap?.Dispose();
            _weatherMap = null;
        }
        _mapLayer = point.Layer;
        _confirmedMapLayer = null;
        groundPace.ForgetSpeed();
        flightPace.ForgetSpeed();
        if (point.Layer is { } layer)
        {
            _weatherMap ??= new PotMinimapWeather(AppContext.BaseDirectory, layer.Area);
            if (!_weatherMap.HasLayer(point.Arrival, layer.Arrival))
                throw new InvalidDataException("传送落点缺少已签名的目标层小地图资源。");
        }
        else
        {
            _weatherMap ??= new PotMinimapWeather(AppContext.BaseDirectory);
            if (!_weatherMap.CoversPosition(point.Arrival) && !MiniMap.ContainsFeatures(point.Arrival))
                throw new InvalidDataException("传送落点缺少局部小地图特征。");
        }
        _lastPosition = null;
        _weatherMap?.Interrupt();
        _mapScale = _confirmedScale = null;
        _mapRotation = 0;
        _lastMapFix = 0;
        _bearing.Reset();
        _teleport.Shots = Shots;
        try { await _teleport.SelectAsync(point, progress, mapHint); }
        // Reuse the immutable SIFT index only inside this job. Never reuse a frame or projection.
        finally { if (!MoreSoloRoutes) _teleport.ReleaseMap(); }
        Diagnostic?.Invoke("teleport-loading");
        progress?.Invoke("已发起传送 · 等待游戏画面返回");
        var watch = Stopwatch.StartNew();
        // A previous leg can hint the map search, but only this opening can prove displacement.
        // SelectAsync returns only after the verified panel was submitted and a
        // transition was observed. A fast return at the same anchor needs no long
        // loading page. Still require two fresh, localised fixes before walking.
        var arrival = new TeleportArrival(point.Arrival, _teleport.OpeningPosition, _teleport.TransitionObserved);

        await Task.Delay(1200, _ct);
        long nextRecovery = 3000;
        bool foundWorld = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game, fresh: true);
            bool world = frame != null && _vision.IsMain(frame);
            if (!world) _weatherMap?.Interrupt();
            if (world && !foundWorld)
            {
                foundWorld = true;
                Diagnostic?.Invoke("teleport-position");
                progress?.Invoke("游戏画面已返回 · 等待落点坐标稳定");
            }
            WorldPoint? estimate = world ? Locate(frame!, point.Arrival, point.Layer?.Arrival)?.Point : null;
            bool loading = frame != null && !world && _teleport.LoadingScreen(frame);
            if (!world && !loading) arrival.CaptureGap(watch.ElapsedMilliseconds);
            if (arrival.Observe(loading, estimate, watch.ElapsedMilliseconds))
            {
                _lastPosition = estimate;
                if (estimate is { } landed) Overlay?.Measure(landed, Environment.TickCount64, null);
                return;
            }
            if (arrival.UnconfirmedWorld(world, watch.ElapsedMilliseconds))
                throw new NavigationFailure("已回到游戏但未确认传送落点，停止移动和重复传送") { ReasonCode = arrival.UnconfirmedReason };
            // Keep polling through capture gaps and loading. Do not issue another
            // teleport action even if the transition is slow.
            if (frame != null && !world && !loading && watch.ElapsedMilliseconds >= nextRecovery)
            {
                nextRecovery = watch.ElapsedMilliseconds + 3500;
                if (Revival.Find(_game, frame) is { } button &&
                    await Revival.TryAsync(_game, button, progress, _ct))
                {
                    if (Rendezvous == null) throw NavigationFailure.AfterRevival();
                    throw new NavigationFailure("传送期间已就近复苏，无法确认本次联机落点");
                }
            }
            await Task.Delay(arrival.PollMs, _ct);
        }
        _ct.ThrowIfCancellationRequested();
        throw new NavigationFailure(foundWorld ? "传送后主界面已出现，但未能核实预期落点" : "触发传送后未等到游戏主界面")
            { ReasonCode = foundWorld ? "tp-arrival-timeout" : "tp-world-timeout" };
    }

    internal sealed class TeleportArrival(WorldPoint target, WorldPoint? origin, bool transitionObserved = false)
    {
        private long? loadingSince;
        private long lastLoadingFrame;
        private bool loadingSeen;
        private WorldPoint? previous;
        private long? worldSince;
        private int worldFrames;

        internal void Interrupt()
        {
            loadingSeen = false;
            loadingSince = null;
            worldFrames = 0;
            worldSince = null;
            previous = null;
        }

        // A fade to the 3D scene often hides both the loading screen and
        // the HUD briefly. Break coordinate continuity immediately, but
        // keep a confirmed load through this short gap only.
        internal void CaptureGap(long ms)
        {
            if (!loadingSeen || ms - lastLoadingFrame > 2000) { Interrupt(); return; }
            loadingSince = null;
            previous = null;
            worldSince = null;
            worldFrames = 0;
        }

        // A closed map can reveal the original position without ever starting
        // a teleport. Keep the long deadline for actual loading or capture
        // gaps, not for a continuously visible, unconfirmed world.
        internal string UnconfirmedReason => previous.HasValue
            ? (loadingSeen || transitionObserved ? "tp-unstable" : "tp-no-transition")
            : "tp-target-unseen";

        internal bool UnconfirmedWorld(bool visible, long ms)
        {
            if (!visible)
            {
                worldSince = null;
                worldFrames = 0;
                return false;
            }
            worldSince ??= ms;
            int limit = !loadingSeen && !transitionObserved && previous.HasValue ? 3500 : 8000;
            return ++worldFrames >= 4 && ms - worldSince.Value >= limit;
        }

        internal int PollMs => loadingSince.HasValue && !loadingSeen ? 280 : previous.HasValue ? 80 : 200;

        internal bool Observe(bool loading, WorldPoint? position, long ms)
        {
            if (loading)
            {
                // Two quick panel-fade frames stop input, but cannot prove a same-anchor teleport.
                loadingSince ??= ms;
                lastLoadingFrame = ms;
                loadingSeen |= ms - loadingSince.Value >= 200;
                previous = null;
                return false;
            }
            loadingSince = null;
            if (position is not { } hit || !(hit.DistanceTo(target) <= 12))
            {
                previous = null;
                return false;
            }
            // At the same anchor, merely closing the map would yield the same coordinates.
            bool changed = origin is { } before && before.DistanceTo(hit) >= 18;
            bool verified = (loadingSeen || changed || (transitionObserved && ms >= 1200)) &&
                previous is { } prior && prior.DistanceTo(hit) <= 4;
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

    private sealed class TransformProgress(WorldPoint target)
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

        private long? readySince;

        // A new minimap position can precede the end of the transformation.
        // Neither a vanished T prompt nor the destination alone means Space is usable.
        internal bool Ready(WorldPoint? fix, bool controls, bool activeT, long now)
        {
            if (fix is not { } point || !controls || activeT || point.DistanceTo(target) > 4)
            {
                readySince = null;
                return false;
            }
            readySince ??= now;
            return now - readySince >= 650;
        }
    }

    // A released movement key can leave the last measured fix behind the
    // player. Re-anchor only after a stable stop at the authored approach.
    private static bool TransformOrigin(WorldPoint origin, WorldPoint? approach, WorldPoint stopped) =>
        stopped.DistanceTo(origin) <= 1.5 ||
        approach is { } end && stopped.DistanceTo(origin) <= 3.5 &&
        stopped.DistanceTo(end) <= 1.5 && stopped.DistanceTo(end) < origin.DistanceTo(end);

    private sealed class TransformPrompt(WorldPoint anchor, long aimedAt)
    {
        private long lastActive;
        internal bool Confirm(WorldPoint? fix, bool active, SeatMotion motion, long captured, long now)
        {
            if (fix is not { } point || point.DistanceTo(anchor) > 1 || !active ||
                motion != SeatMotion.Normal || captured <= aimedAt || now - captured is < 0 or > 250)
            {
                lastActive = 0;
                return false;
            }
            bool confirmed = lastActive > 0 && captured - lastActive is > 0 and <= 500 &&
                captured - aimedAt >= OrientationSettleMs;
            lastActive = captured;
            return confirmed;
        }
    }

    private async Task TransformAsync(SeatWaypoint node, WorldPoint? approach)
    {
        var origin = _lastPosition ?? throw new NavigationFailure("小地图定位失败或坐标跳变");
        var progress = new TransformProgress(node.Point);
        TransformPrompt? prompt = null;
        bool sent = false;
        long tailUntil = 0, lastFrame = 0, deadline = Environment.TickCount64 + 9000, reportAt = 0;
        string status = "等待新画面";
        SoloProgress?.Invoke($"节点 {node.Id} · 等待落地稳定");
        Shots?.Stage("transform-settle");
        bool rechecked = false;
        while (true)
        {
            if (Environment.TickCount64 >= deadline)
            {
                if (rechecked) break;
                rechecked = true;
                _game.ReleaseAll();
                SoloProgress?.Invoke($"节点 {node.Id} · {status} · 重新定位复核");
                // Reacquire from a measured position. Never replay the T sequence.
                if (!sent) prompt = null;
                deadline = Environment.TickCount64 + 4500;
                reportAt = 0;
            }
            await Task.Delay(80, _ct);
            using var frame = NavigationFrame(true, out long captured);
            if (_game is not GameWindow) captured = Environment.TickCount64;
            bool main = frame != null && captured > lastFrame && _vision.IsMain(frame);
            var fix = main ? Locate(frame!, origin)?.Point : null;
            var key = main ? SeatVision.ReadTransformKey(frame!) : SeatVision.TransformKey.Missing;
            bool active = key == SeatVision.TransformKey.Active;
            bool controls = main && _vision.CanLaunch(frame!);
            var motion = active ? _vision.Motion(frame!) : SeatMotion.Normal;
            long now = Environment.TickCount64;
            bool fresh = frame != null && captured > lastFrame && now - captured is >= 0 and <= 250;
            if (!fresh) fix = null;
            if (captured - lastFrame > 500)
            {
                progress.Stable(null, now, 0);
                progress.Ready(null, false, false, now);
            }
            lastFrame = Math.Max(captured, lastFrame);
            bool stable = progress.Stable(fix, now, prompt == null ? 650 : 130);
            bool ready = progress.Ready(fix, controls, active, now);
            bool confirmed = !sent && prompt?.Confirm(fix, active, motion, captured, now) == true;
            if (SoloProgress != null)
            {
                string pose;
                if (!fresh) pose = "没有新画面";
                else if (!main) pose = "未见主界面";
                else if (fix is not { } position) pose = "小地图未定位";
                else if (!stable) pose = "位置未稳定";
                else if (sent) pose = position.DistanceTo(node.Point) <= 4 ? "已到起跳点" : "未到起跳点";
                else if (prompt == null) pose = TransformOrigin(origin, approach, position) ? "已停稳" : "偏离落点";
                else pose = position.DistanceTo(origin) > 1 ? "转向后位置偏移" : "已转向并停稳";
                string label = !fresh || !main ? "待核对" : key switch
                {
                    SeatVision.TransformKey.Missing => "未见键帽",
                    SeatVision.TransformKey.Inactive => "图标未亮",
                    _ => motion != SeatMotion.Normal ? "未处于地面" : "已亮"
                };
                status = $"{pose} · T {label} · 起跳动作栏{(fresh && controls ? "就绪" : "未就绪")}";
                if (now >= reportAt && !confirmed && !ready)
                {
                    SoloProgress($"节点 {node.Id} · {status}");
                    reportAt = now + 2000;
                }
            }
            if (fix is not { } point) continue;
            _lastPosition = point;
            Shots?.Pose(point, null, point.DistanceTo(node.Point), active ? "T" : "wait");
            if (!stable || now >= deadline) continue;

            if (ready && now >= tailUntil)
            {
                Shots?.Stage("transform-ready");
                SoloProgress?.Invoke($"节点 {node.Id} · 已确认附身位置和起跳动作栏");
                // The actor may rotate independently during T. Preserve the
                // last camera axis for the next authored orientation.
                _bearing.Reset(_bearing.Forward);
                return;
            }
            if (sent) continue;
            if (prompt == null)
            {
                if (!TransformOrigin(origin, approach, point)) continue;
                Shots?.Stage("transform-aim");
                await FaceAsync(node.Point, scripted: true);
                origin = point;
                prompt = new TransformPrompt(point, Environment.TickCount64);
                progress.Stable(null, Environment.TickCount64, 0);
                SoloProgress?.Invoke($"节点 {node.Id} · 已转向，核对 T 提示和位置");
                continue;
            }
            if (!confirmed) continue;
            _ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 - captured > 250) continue;
            Shots?.Stage("transform-T");
            // The two presses and waits form one authored BGI sequence. Gate
            // the sequence, retain its timing, then verify control separately.
            await ExecuteAsync(node.Commands, null);
            SoloProgress?.Invoke($"节点 {node.Id} · 已执行 T 脚本，核对起跳位置和动作栏");
            sent = true;
            rechecked = false;
            tailUntil = Environment.TickCount64 + CombatScriptTailMs;
            deadline = Environment.TickCount64 + 9000;
            progress.Stable(null, Environment.TickCount64, 0);
            Shots?.Stage("transform-controls");
        }
        SoloProgress?.Invoke($"节点 {node.Id} · {(sent ? "附身后" : "按 T 前")}核验超时 · {status}");
        throw new NavigationFailure(!sent ? "落地后未等到稳定位置和可用的 T 提示" :
            "附身后未确认起跳位置和动作栏就绪，已停止起跳");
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

    // Release the transferred W only when the remaining direction is
    // predominantly transverse to the launch axis. No world-space boundary.
    private static bool CrossedLaunch(WorldPoint goal, WorldPoint point, double heading) =>
        Math.Abs(SeatVision.AngleDifference(TargetHeading(point, goal), heading)) >= 75;

    private static bool MovesCamera(IReadOnlyList<SeatCommand> commands) =>
        commands.Any(c => c.Name is "keydown" or "hold" or "keypress" && c.Key is "W" or "A" or "S" or "D");

    // BGI FaceTo settles after rotation. The script tail is separate from
    // authored waits and can overlap the observation of a changing action bar.
    private const int OrientationSettleMs = 500;
    private const int CombatScriptTailMs = 900;
    private const int ScriptClickMs = 65;
    private const int AttackIntervalMs = 200;

    // A held forward key belongs to the script through BGI's end delay.
    // Do not let the next jump interrupt a movement skill still in flight.
    private static IReadOnlyList<SeatCommand> ExecutionCommands(IReadOnlyList<SeatCommand> commands, bool carryForward = false)
    {
        if (carryForward) commands = [.. commands, new SeatCommand("wait", A: CombatScriptTailMs)];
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

    private async Task FaceAsync(WorldPoint target, bool groundOnly = false, bool scripted = false)
    {
        // A scripted orientation can follow a glide or a non-W script. Do
        // not reuse an unverified turn from the preceding action.
        if (_bearing.NeedsConfirmation) _bearing.Reset();
        var pose = await ReadPositionAsync(heading: true, checkpoint: true);
        if (groundOnly && pose.Motion != SeatMotion.Normal)
            throw new NavigationFailure("权杖厅落点未稳定，已停止前进");
        if (pose.Point.DistanceTo(target) <= 1.3)
            throw new NavigationFailure("朝向点与当前位置重合") { RetryMotion = true };
        if (pose.Forward is not double facing || !double.IsFinite(facing))
            throw new NavigationFailure("已定位，无法确认小地图角色三角箭头") { RetryMotion = true };
        var diff = SeatVision.AngleDifference(TargetHeading(pose.Point, target), facing);
        if (Math.Abs(diff) > 2)
        {
            // A mouse delta sent during the middle-button animation can
            // be overwritten by the end of that same animation.
            await Task.Delay(310, _ct);
            // A scripted W run has no steering loop to fix an under-turn.
            // Calibrate to the grounded camera, independently of walking trims.
            if (scripted) Shots?.Stage($"face-{pose.Forward:F0}-to-{TargetHeading(pose.Point, target):F0}");
            if ((groundOnly || scripted) && pose.Motion == SeatMotion.Normal && Math.Abs(diff) > 120)
            {
                await FaceLargeTurnAsync(pose.Point, target, diff);
                return;
            }
            await TurnAsync(diff, opening: true, hall: groundOnly || scripted);
        }
    }

    // One stroke saturates at 1440 counts. A stationary actor can keep the old
    // heading, so require a measured camera sector before issuing the next stroke.
    private async Task FaceLargeTurnAsync(WorldPoint origin, WorldPoint target, double difference)
    {
        SeatCameraChange? change = null;
        using (var baseline = NavigationFrame(true, out long captured))
        {
            if (baseline != null && (captured == 0 || Environment.TickCount64 - captured <= 250) &&
                _vision.IsMain(baseline) && _vision.Motion(baseline) == SeatMotion.Normal &&
                Locate(baseline, origin) is { } initial && initial.Point.DistanceTo(origin) <= 1.5)
                change = new SeatCameraChange(baseline);
        }
        double original = TargetHeading(origin, target) - difference - _mapRotation;
        double rotation = _mapRotation;
        double? scale = _mapScale;
        for (int stroke = 0; stroke < 4; stroke++)
        {
            double turn = LargeTurnStroke(difference);
            await TurnAsync(turn, opening: true, hall: true);
            var start = Environment.TickCount64;
            double? previous = null;
            double? measured = null;
            long previousAt = 0;
            int confirmations = 0;
            bool partial = false;
            while (Environment.TickCount64 - start < 1400)
            {
                await Task.Delay(80, _ct);
                using var frame = NavigationFrame(true, out long at);
                if (frame == null || at != 0 && (at < start || Environment.TickCount64 - at > 250) || !_vision.IsMain(frame) ||
                    _vision.Motion(frame) != SeatMotion.Normal ||
                    Locate(frame, origin) is not { } fix || fix.Point.DistanceTo(origin) > 1.5)
                {
                    previous = null;
                    continue;
                }
                double? sector = SeatCameraSector.Heading(frame);
                bool fallback = sector == null;
                bool singleEdge = false;
                if (fallback && change != null && _bearing.Forward is double expected &&
                    scale is > 0 && _mapScale is > 0 && !ZoomChanged(scale, _mapScale, .035) &&
                    Math.Abs(SeatVision.AngleDifference(fix.MapRotation, rotation)) <= 2)
                    sector = change.Heading(frame, original, expected - fix.MapRotation, out singleEdge);
                if (sector is not double detected)
                {
                    previous = null;
                    continue;
                }
                double axis = detected + fix.MapRotation;
                long sampleAt = at == 0 ? Environment.TickCount64 : at;
                if (previous is not double first || sampleAt - previousAt is < 40 or > 500 ||
                    Math.Abs(SeatVision.AngleDifference(axis, first)) > 5)
                {
                    confirmations = 0;
                    partial = false;
                }
                partial |= singleEdge;
                if (++confirmations >= (partial ? 3 : 2))
                {
                    if (partial) Diagnostic?.Invoke("camera-edge");
                    else if (fallback) Diagnostic?.Invoke("camera-difference");
                    measured = axis;
                    break;
                }
                previous = axis;
                previousAt = sampleAt;
            }
            if (measured is not double heading) break;
            _bearing.Reset(heading);
            double remaining = SeatVision.AngleDifference(TargetHeading(origin, target), heading);
            if (Math.Abs(remaining) <= 7) return;
            if (LargeTurnStroke(remaining, difference) == 0) break;
            difference = remaining;
        }
        _bearing.Reset();
        throw new NavigationFailure("大角度转向后未能确认镜头方向，已停止后续动作")
            { RetryMotion = true, CameraUnconfirmed = true };
    }

    private static double LargeTurnStroke(double remaining, double previous = double.PositiveInfinity) =>
        Math.Abs(remaining) <= 7 || Math.Abs(remaining) >= Math.Abs(previous) - 2
            ? 0 : Math.Clamp(remaining, -100, 100);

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
            next is not { Type: "path" or "target", Mode: "walk" or "run" or "dash" or "fly" } ||
            next.Mode != node.Mode ||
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

    // The launch bearing is prescribed. Once airborne, follow the same
    // segment controller as any other fly waypoint.
    private async Task GlideAsync(SeatWaypoint node, SeatMovement movement, RouteSegment segment)
    {
        var watch = Stopwatch.StartNew();
        long nextJump = 0, advanced = 0;
        var air = new AirTrack(segment.Start, segment.End, alignForward: true);
        var water = WaterLeg(segment.End, 2.6, SeatMotion.Flying, segment.Start);
        var prediction = new MotionPrior(node.Point, 2.6, flightPace);
        double best = double.PositiveInfinity;
        int inside = 0, climbing = 0;
        try
        {
            long paused = 0;
            while (watch.ElapsedMilliseconds < 30000 + paused)
            {
                var pose = await ReadPositionAsync(heading: false, movement: movement, destination: node.Point,
                    water: water, prediction: prediction);
                paused = Math.Min(30000, paused + pose.WaitMs);
                if (movement.RecoverFromStall()) { air.Interrupt(); inside = 0; continue; }
                double distance = pose.Point.DistanceTo(node.Point);
                Shots?.Pose(pose.Point, pose.Arrow, distance, movement.Keys);
                climbing = pose.Motion == SeatMotion.Climbing ? climbing + 1 : 0;
                if (climbing >= 2)
                    throw new NavigationFailure("直飞途中碰到墙面，已停止前进") { RetryMotion = true };
                if (pose.Motion == SeatMotion.Flying && await BrakeAsync(prediction, pose, movement, node.Point, 2.6))
                {
                    air.Interrupt();
                    inside = 0;
                    continue;
                }
                if (distance <= 2.6)
                {
                    air.Interrupt();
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
                if (!SteerFlight(air, pose, 2.6, movement)) movement.Hold("W", null, false);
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

        internal void Rejoined(WorldPoint point)
        {
            // Reset the old strikes, never replace the surveyed centerline with the drifted lane.
            best = point.DistanceTo(end);
            deviating = climbing = pendingSide = 0;
        }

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

    private async Task WalkPlatformAsync(SeatWaypoint previous, SeatWaypoint node, SeatMovement movement,
        MavuikaTravel? travel)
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
            if (!longHall || travel?.Selected != true) travel = null;
            bool boarded = false;
            bool passedPost = false;
            double? inputAxis = null, chord = null;
            WorldPoint chordStart = start;
            var elapsed = Stopwatch.StartNew();
            double best = start.DistanceTo(node.Point);
            long progress = 0;
            int inside = 0;
            double radius = Transit(node) ? 3 : 2.6;
            var track = new GroundTrack(new(longHall ? previous.Point : start, node.Point, 1.45));
            var prediction = new MotionPrior(node.Point, radius, SelectGroundPace(node.Mode));
            long paused = 0;
            while (elapsed.ElapsedMilliseconds < 30000 + paused)
            {
                var pose = await ReadPositionAsync(false, movement, node.Point, radius, prediction: prediction, travel: travel);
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
                bool onTrack = guard.OnPlatform(pose.Point, inputAxis != null ||
                    longHall && distance > 58 && Math.Abs(pose.Point.X - node.Point.X) < 2.4
                        ? null : pose.Arrow, pose.Motion);
                if (pose.WaitMs > 0 || pose.Motion != SeatMotion.Normal) track.ResetSamples();
                // Keep the platform controller in charge. Ride only after a
                // measured run-up, never boost or jump on a narrow ledge.
                if (travel != null && pose.Motion == SeatMotion.Normal)
                {
                    if (travel.Engaged && (!onTrack || distance <= Math.Max(22, prediction.Lead(Environment.TickCount64) + 12) ||
                        travel.ShouldLeave(pose, prediction, distance, new(previous.Point, node.Point, 1.45))))
                    {
                        await travel.LeaveAsync(movement);
                        prediction.Reset();
                        groundPace.ForgetSpeed();
                        progress = elapsed.ElapsedMilliseconds;
                        continue;
                    }
                    if (!boarded && launchChecked && distance >= 46 && onTrack && pose.WaitMs == 0 &&
                        movement.Advancing && travel.CanBoard && MavuikaTravel.Aligned(pose, node.Point) &&
                        await travel.TryBoardAsync(movement, pose.Point, node.Point, rolling: true, inspectLaunch: false))
                    {
                        boarded = true;
                        prediction.Reset();
                        progress = elapsed.ElapsedMilliseconds;
                        continue;
                    }
                }
                if (node.Type == "target" && pose.Motion == SeatMotion.Normal &&
                    GroundTarget.ShouldSettle(track.Segment, pose.Point, distance, movement.Moving))
                {
                    if (inputAxis != null) _bearing.Reset();
                    await SettleTargetAsync(track.Segment, movement);
                    return;
                }
                if (!onTrack || inside > 0 && distance > radius + 0.8 ||
                    pose.Motion == SeatMotion.Normal && distance > radius &&
                    track.NeedsCorrection(pose.Point, Environment.TickCount64))
                {
                    var recovered = await CorrectGroundAsync(track, movement);
                    leg.Rejoined(recovered);
                    lane?.Rejoined(recovered);
                    if (recovered.DistanceTo(node.Point) > radius)
                        await FaceAsync(node.Point, groundOnly: true);
                    inputAxis = chord = null;
                    chordStart = recovered;
                    launchChecked = true;
                    inside = 0;
                    prediction.Reset();
                    groundPace.ForgetSpeed();
                    best = recovered.DistanceTo(node.Point);
                    progress = elapsed.ElapsedMilliseconds;
                    continue;
                }
                if (pose.Motion == SeatMotion.Normal &&
                    await BrakeAsync(prediction, pose, movement, node.Point, radius, precise: node.Type == "target"))
                {
                    inside = 0;
                    continue;
                }
                if (node.Type != "target" && distance <= radius && pose.Motion == SeatMotion.Normal)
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
                    await Task.Delay(110, _ct);
                    movement.Hold("W", null, false);
                    continue;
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

    private async Task MoveAsync(SeatWaypoint node, SeatMovement movement, SeatWaypoint? next,
        SeatWaypoint? previous = null, double preview = 0, RouteHorizon? horizon = null,
        TravelInterruptSession? interrupt = null, RouteCourse? route = null, MavuikaTravel? travel = null,
        double continuation = 0, double straightRun = 0, bool stayMounted = false)
    {
        if (SoloGround && travel == null && interrupt == null && !stayMounted &&
            route is { ScriptedEntry: false, Segment.Length: 0 } && WaitAtSamePoint(previous, node))
        {
            await SettleTargetAsync(route.Segment, movement, waitOnly: true);
            return;
        }
        var watch = Stopwatch.StartNew();
        var lastProgress = Stopwatch.StartNew();
        var groundStall = node.Type is "path" or "target" && node.Mode is "walk" or "run" or "dash"
            ? new GroundStall() : null;
        var impulse = Stopwatch.StartNew();
        // An orientation macro may release W already over the edge. Apply
        // the first fly input at the mode transition, before map reacquisition.
        // The preceding macro has finished including its trailing wait.
        if (route != null && node.Mode == "fly" &&
            previous is { Type: "orientation", Action: "combat_script" } &&
            previous.Commands.Any(c => c is { Name: "keydown", Key: "W" }))
        {
            Shots?.Stage("flight-entry");
            using var entryFrame = GameVision.CaptureIfAvailable(_game, fresh: true);
            if (entryFrame != null && _vision.IsMain(entryFrame) && _vision.Motion(entryFrame) == SeatMotion.Normal)
            {
                _ct.ThrowIfCancellationRequested();
                _game.Press("SPACE");
                impulse.Restart();
                Diagnostic?.Invoke("flight-first-input");
            }
        }
        long? launchRun = null, climbRun = null;
        bool groundLaunch = route != null && node.Mode == "fly" &&
            previous is { Type: "teleport" } or { Type: "path", Mode: "walk" or "run" or "dash" } && !movement.Moving;
        bool firstJump = true;
        var jumpApproach = new RouteCourse.JumpApproach();
        var best = double.PositiveInfinity;
        int recovery = _recoveries, initial = _recoveries;
        var inRange = 0;
        bool checkpoint = true;
        bool reportedKeys = false;
        double? seatCamera = null, travelDirection = null;
        bool scriptedJump = node.Mode == "jump" && movement.Advancing;
        bool crossedLaunch = false;
        int offCourse = 0;
        GroundTrack? groundTrack = null;
        var flightStart = route != null ? route.Segment.Start : previous is { Mode: "fly", Type: "path" or "target", Commands.Count: 0 }
            ? previous.Point : _lastPosition;
        var air = node.Mode == "fly" ? new AirTrack(flightStart, node.Point,
            direct: route?.ScriptedEntry == true, landing: route != null && node.Action == "stop_flying" &&
                previous is { Mode: "fly", Action: "combat_script" }, alignForward: groundLaunch) : null;
        var traversal = route != null && !scriptedJump && (air != null || node.Mode is "jump" or "climb")
            ? new RouteCourse.WallTraversal() : null;
        if (node.Mode is "walk" or "run" or "dash" && _lastPosition is WorldPoint actualStart)
        {
            var startPoint = previous is { Type: "path" or "target", Mode: "walk" or "run" or "dash" }
                ? previous.Point : actualStart;
            var segment = route?.Segment ?? (_routeMap?.ActiveSegment is { } active && active.End == node.Point
                ? active : new RouteSegment(startPoint, node.Point, 1.8));
            if (route?.ScriptedEntry != true && segment.Start.DistanceTo(segment.End) > 1.3)
                groundTrack = new GroundTrack(segment, followFile: route != null,
                    allowRelease: Rendezvous == null && !FullPotSync && CanCorrectPotLeg(node, route) && node.LandingDelay == 0 &&
                        travel?.Engaged != true && interrupt == null && !stayMounted);
        }
        int detachments = 0;
        bool faceApproach = !scriptedJump && (node.Mode == "climb" || node.Mode == "jump" && next?.Mode == "climb");
        bool faceWall = true;
        long? lostIcons = null;
        double arrivalRadius = Transit(node) ? 3.0 : 2.6;
        bool straightThrough = route?.Straight(node, next) == true;
        bool precise = node is { Type: "target", Mode: "walk" or "run" or "dash" };
        RouteSegment? targetLine = precise ? route?.Segment ?? groundTrack?.Segment : null;
        bool smoothJoin = route?.SmoothJoin(node, next) == true;
        bool rollingCorner = route?.RollingCorner(node, next) == true || smoothJoin;
        bool mayBoard = travel is { Engaged: false };
        int launchAlignment = 0;
        bool triedPivot = false;
        WorldPoint? brakeContact = null;
        RouteCourse.StoppedStep? stoppedStep = null;
        bool previousWalkPulse = false;
        WorldPoint? shortContact = null;
        if (route != null && !scriptedJump)
        {
            arrivalRadius = Math.Min(arrivalRadius, straightThrough ? 1.6 : 1.35);
            preview = straightThrough ? node.Point.DistanceTo(next!.Point) : 0;
        }
        var water = air != null ? WaterLeg(node.Point, arrivalRadius, SeatMotion.Flying, flightStart)
            : groundTrack != null ? WaterLeg(node.Point, arrivalRadius, SeatMotion.Normal, groundTrack.Segment.Start) : null;
        var prediction = node.Mode is "walk" or "run" or "dash" or "fly"
            ? new MotionPrior(node.Point, arrivalRadius, air == null ? SelectGroundPace(node.Mode) : flightPace) : null;
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            bool needBearing = !scriptedJump && seatCamera == null && traversal?.Attached != true;
            // A completed short step can cross a vertex even though its keys are up.
            bool wasMoving = movement.Moving || previousWalkPulse;
            previousWalkPulse = false;
            var priorPoint = _lastPosition;
            long priorAt = _lastMapFix;
            var coast = stoppedStep;
            stoppedStep = null;
            // Passing close to a curve's destination midway must not suppress
            // heading acquisition or point the optical flow down the end chord.
            var sight = route?.Segment.Curve != null && priorPoint is WorldPoint onCurve
                ? route.Segment.Ahead(onCurve, 12) : node.Point;
            var pose = await ReadPositionAsync(needBearing, movement, sight,
                route?.Segment.Curve == null ? arrivalRadius : 0, null, checkpoint,
                water, prediction, route != null && !scriptedJump && (air == null || traversal?.Cleared == true),
                travel?.Selected == true ? travel : null);
            if (pose.Motion != SeatMotion.Flying || pose.WaitMs > 0 || !movement.Moving) air?.Interrupt();
            checkpoint = false;
            // Time spent stopped waiting for terrain to reappear is not a movement stall.
            // Keep the overall timeout for this node even with recurring weather.
            if (pose.WaitMs > 0)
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
                if (_recoveries - initial > 2) throw new NavigationFailure("移动期间多次丢失主界面。") { RetryMotion = true };
                recovery = _recoveries;
                seatCamera = travelDirection = null;
                _bearing.Interrupt();
                watch.Restart();
                lastProgress.Restart();
                best = double.PositiveInfinity;
                inRange = 0;
                checkpoint = true;
            }
            if (route != null && pose is { Motion: SeatMotion.Normal, WaitMs: 0 })
                route.Segment.Progress?.Observe(route.Segment, pose.Point);
            var distance = route?.Segment.Remaining(pose.Point) ?? pose.Point.DistanceTo(node.Point);
            Shots?.Pose(pose.Point, pose.Arrow, distance, movement.Keys);
            if (route?.Segment.Corridor is { } boundary &&
                (pose.Motion != SeatMotion.Normal || !boundary.AvoidsHoles(pose.Point, pose.Point) ||
                 priorPoint is { } measured && !boundary.AvoidsHoles(measured, pose.Point)))
            {
                movement.Stop();
                throw new NavigationFailure($"节点 {node.Id} 的位置或移动轨迹无法确认避开禁行区，已停止。");
            }
            if (travel != null && prediction != null && route != null)
            {
                bool switched = false;
                if (air != null && travel.Engaged) travel.CheckLaunchTimeout();
                if ((mayBoard || air == null) && !travel.Engaged && pose.Motion == SeatMotion.Normal &&
                    travel.ShouldBoard(distance, continuation,
                        groundPace.Recent(Environment.TickCount64), air == null) &&
                    route.Segment.Offset(pose.Point) <= route.Segment.Tolerance)
                {
                    if (travel.CanSelect)
                    {
                        await travel.SelectAsync(movement);
                        switched = true;
                    }
                    else if ((travel.CanBoard || groundLaunch && travel.CanInspectLaunch) &&
                        MavuikaTravel.Aligned(pose, node.Point))
                    {
                        mayBoard = false;
                        if (air != null)
                        {
                            await CenterAsync(pose.Arrow);
                            groundLaunch = false;
                            launchRun = null;
                        }
                        // VerifiedForward is an edge (each new 1.9-unit
                        // baseline), not the validity of the current chord.
                        bool rolling = air == null && movement.Moving && pose.WaitMs == 0 &&
                            !_bearing.NeedsConfirmation && pose.Forward is double axis &&
                            movement.Chord is double currentChord && pose.Arrow is double facing &&
                            Math.Abs(SeatVision.AngleDifference(axis + currentChord, facing)) <= 15;
                        // During a bend let the active route finish its trim
                        // instead of stopping to acquire a second camera axis.
                        if (rolling || air != null || !movement.Moving)
                            switched = await travel.TryBoardAsync(movement, pose.Point, node.Point, rolling, air != null);
                    }
                }
                else if (travel.Engaged && air == null && travel.ShouldLeave(pose, prediction,
                    distance + continuation, route.Segment, stayMounted))
                {
                    await travel.LeaveAsync(movement);
                    switched = true;
                }
                else if (travel.Engaged && distance + continuation > 24)
                    travel.CompleteBoard(pose, node.Point);
                if (switched)
                {
                    // A confirmed chord can run through E or natural expiry.
                    // A switch or explicit dismount already stopped the keys.
                    bool movingThrough = movement.Moving && (air == null || travel.OwnsLaunch);
                    if (!movingThrough) movement.Stop();
                    prediction.Reset();
                    prediction.Memory.ForgetSpeed();
                    if (!movingThrough && (air == null || !travel.Engaged)) _bearing.Reset();
                    groundTrack?.ResetSamples();
                    water?.Reset();
                    seatCamera = travelDirection = null;
                    checkpoint = !movingThrough;
                    lastProgress.Restart();
                    continue;
                }
            }
            // A ground leg may brush a side wall under an overhang. Climbing
            // there turns a horizontal input into vertical travel. Confirm the
            // side contact and move tangentially toward the actual waypoint.
            if (groundTrack != null && route != null && pose.Motion == SeatMotion.Climbing &&
                pose.Arrow is double sideWall && Math.Abs(SeatVision.AngleDifference(route.Bearing(pose.Point, 0), sideWall)) >= 42)
            {
                movement.Stop();
                await Task.Delay(100, _ct);
                var check = await ReadPositionAsync(destination: node.Point);
                if (check.Motion == SeatMotion.Climbing && check.Arrow is double normal)
                {
                    if (++detachments > 3) throw new NavigationFailure("地面段反复贴墙，未能沿原线通过", stuck: true);
                    Shots?.Stage("ground-wall");
                    _ct.ThrowIfCancellationRequested();
                    _game.Press("X");
                    await Task.Delay(340, _ct);
                    var foot = await ReadPositionAsync(destination: node.Point);
                    if (foot.Motion == SeatMotion.Normal && route.Segment.Remaining(foot.Point) > arrivalRadius)
                    {
                        await CenterAsync(normal);
                        double delta = SeatVision.AngleDifference(route.Bearing(foot.Point, 0), normal);
                        movement.Hold(delta < 0 ? "A" : "D", null, false);
                        await Task.Delay(240, _ct);
                    }
                }
                if (!movement.Moving) _bearing.Reset();
                prediction?.Reset();
                groundTrack.ResetSamples();
                checkpoint = true;
                continue;
            }
            // A wall can follow any input, including a glide or ordinary
            // ground travel. Drop the old chord immediately on confirmed
            // contact. Recenter once on the actual wall normal, even if the
            // actor arrow is obscured. Re-read the HUD before any jump.
            bool attached = traversal?.Attached == true;
            if (pose.Motion == SeatMotion.Climbing)
            {
                lostIcons = null;
                if (faceWall)
                {
                    faceWall = false;
                    faceApproach = false;
                    movement.Hold("W", null, false);
                    Shots?.Stage("climb-icons");
                    Diagnostic?.Invoke("climb-icons");
                    traversal?.HoldUp(pose, Environment.TickCount64);
                    prediction?.Reset();
                    seatCamera = travelDirection = null;
                    await CenterAsync(pose.Arrow);
                    Shots?.Stage("climb-front");
                    Diagnostic?.Invoke("climb-front");
                    lastProgress.Restart();
                    inRange = 0;
                    continue;
                }
            }
            else if (!faceWall)
            {
                lostIcons ??= Environment.TickCount64;
                if (pose.Motion == SeatMotion.Flying || Environment.TickCount64 - lostIcons >= 260)
                    faceWall = true;
            }
            if (traversal?.HoldUp(pose, Environment.TickCount64) == true)
            {
                if (!attached)
                {
                    Diagnostic?.Invoke(air != null ? "flight-wall" : "climb-wall");
                    prediction?.Reset();
                    _bearing.Reset();
                    seatCamera = travelDirection = null;
                }
                string? wallKey = air != null && route is { ScriptedEntry: false }
                    ? traversal.TrimWall(pose, route.Segment, Environment.TickCount64, node.Action == "stop_flying") : null;
                if (wallKey != null && movement.Keys == "W") Diagnostic?.Invoke("wall-trim-" + wallKey);
                movement.Hold("W", wallKey, false);
                if (pose.Motion == SeatMotion.Climbing) JumpIfDue();
                lastProgress.Restart();
                inRange = 0;
                continue;
            }
            if (route != null && !scriptedJump && (attached || route.Landed(pose.Motion) ||
                wasMoving && pose.WaitMs > 0 && pose.Motion == SeatMotion.Normal && !movement.Moving))
            {
                if (attached) faceWall = true;
                if (!attached && pose is { Motion: SeatMotion.Normal, WaitMs: > 0 } && wasMoving &&
                    priorPoint is WorldPoint beforeGap && priorAt > 0 && _lastMapFix - priorAt is > 0 and <= 650)
                    stoppedStep = new(beforeGap, pose.Point, _lastMapFix);
                // The camera may have rotated to the wall while W was held.
                // Reacquire it before choosing any direction on the platform.
                movement.Stop();
                _bearing.Reset();
                seatCamera = travelDirection = null;
                groundTrack?.ResetSamples();
                prediction?.Reset();
                checkpoint = true;
                inRange = 0;
                Diagnostic?.Invoke("line-reanchor");
                continue;
            }
            bool climbing = pose.Motion == SeatMotion.Climbing &&
                (node.Mode is "jump" or "climb" || route != null && node.Mode != "fly");
            if (precise) targetLine ??= new RouteSegment(flightStart ?? pose.Point, node.Point, 1.6);
            if (targetLine is { } line && pose.Motion == SeatMotion.Normal &&
                GroundTarget.ShouldSettle(line, pose.Point, distance, movement.Moving))
            {
                bool soloLanding = SoloGround &&
                    route is { ScriptedEntry: false } && travel?.Engaged != true && interrupt == null &&
                    AllowTapLanding(node, next, line);
                await SettleTargetAsync(line, movement, soloLanding,
                    follow: node.Mode is "walk" or "run" or "dash" && route is { ScriptedEntry: false } &&
                        travel?.Engaged != true && interrupt == null && water?.NearWater != true);
                return;
            }
            if (!precise && route != null && pose is { Motion: SeatMotion.Normal, WaitMs: 0 } &&
                route.CanContinueFrom(node, next, pose.Point))
            {
                if (!straightThrough)
                {
                    movement.Stop();
                    if (_bearing.NeedsConfirmation) _bearing.Reset();
                }
                Diagnostic?.Invoke("route-handoff");
                return;
            }
            bool nearTarget = !precise && distance <= arrivalRadius;
            if (!precise && !nearTarget && distance <= 1.75 && route != null && movement.Moving &&
                pose is { Motion: SeatMotion.Normal, WaitMs: 0 } && !_bearing.NeedsConfirmation &&
                lastProgress.ElapsedMilliseconds >= 550)
            {
                if (shortContact is WorldPoint prior && route.AtShortCorner(node, next, pose.Point, prior))
                {
                    movement.Stop();
                    Diagnostic?.Invoke("short-corner");
                    return;
                }
                shortContact = pose.Point;
            }
            else shortContact = null;
            // A measured entry followed by a verified stop can straddle a
            // quantized minimap cell. Do not reverse for the last half cell.
            if (!precise && brakeContact is WorldPoint contact && pose.Motion == SeatMotion.Normal &&
                !movement.Moving && pose.WaitMs == 0 && contact.DistanceTo(pose.Point) <= 1.5 &&
                distance <= arrivalRadius + .5) nearTarget = true;
            else brakeContact = null;
            // Both a flight script and stop_flying must run on contact.
            // Waiting for ground-style braking can carry the glider across
            // the entire target and start an orbit around the action point.
            bool flightAction = route != null && pose.Motion == SeatMotion.Flying &&
                node is { Mode: "fly", Action: "stop_flying" or "combat_script" };
            bool closing = flightAction && node.Action == "stop_flying" && movement.Moving &&
                air?.ClosingOnLanding(pose, _lastMapFix) == true;
            if (flightAction && pose.WaitMs == 0 && (distance <= arrivalRadius || closing))
            {
                movement.Stop();
                if (node.Action == "stop_flying")
                {
                    route!.FlightArrival = (pose, _lastMapFix);
                    Shots?.Stage("glide-release");
                    Shots?.Pose(pose.Point, pose.Arrow, distance, "stop");
                }
                return;
            }
            bool carry = movement.Moving &&
                (movement.Advancing || straightThrough && movement.Chord.HasValue && !_bearing.NeedsConfirmation) &&
                (pose.Motion == SeatMotion.Normal || node.Mode == "fly" && pose.Motion == SeatMotion.Flying) &&
                CanCarryForward(node, next, pose.Point, pose.Arrow) &&
                (route != null ? straightThrough : horizon?.AllowsCarry != false);
            bool measuredGround = movement.Moving && pose.Motion == SeatMotion.Normal &&
                pose.WaitMs == 0 && pose.Forward.HasValue && !_bearing.NeedsConfirmation &&
                movement.Chord.HasValue && pose.Arrow.HasValue;
            bool roll = rollingCorner && measuredGround && route != null && next != null && prediction != null &&
                route.RoomToRoll(next, distance, prediction, Environment.TickCount64);
            // A short next leg can require stopping even after a valid crossing.
            // Do not reverse back to the previous point in that case.
            // A turn can reset the speed model. A brake can also coast over a
            // vertex while keys are up. Both require a fresh measured pair.
            WorldPoint? stepStart = prediction?.GroundStepStart;
            if (stepStart == null && wasMoving && priorPoint is WorldPoint previousFix && priorAt > 0 &&
                _lastMapFix - priorAt is > 0 and <= 450)
                stepStart = previousFix;
            if (!wasMoving && coast is { } release && release.Matches(pose, _lastMapFix))
            {
                if (pose.WaitMs > 0)
                {
                    stoppedStep = release;
                    continue;
                }
                stepStart = release.From;
            }
            if (!nearTarget && pose is { Motion: SeatMotion.Normal, WaitMs: 0, Arrow: double arrowAtStep } &&
                stepStart is WorldPoint from && route != null && next != null && prediction != null &&
                (route.AdvanceMeasured(from, pose.Point, arrowAtStep) ||
                 route.OnNextLeg(node, next, from, pose.Point, arrowAtStep)))
            {
                if (!measuredGround || node.Mode != next.Mode || route.AdditionalPassed > 0 ||
                    next.Corridor != null || !route.RoomToRoll(next, 0, prediction, Environment.TickCount64) ||
                    route.NextRemaining(pose.Point, next) <= Math.Max(3, prediction.Lead(Environment.TickCount64)))
                    movement.Stop();
                Diagnostic?.Invoke("route-advance");
                return;
            }
            bool targetEase = false;
            if (route != null && prediction != null && !route.ScriptedEntry && node.Mode is "walk" or "run" or "dash" &&
                pose.Motion == SeatMotion.Normal && pose.WaitMs == 0)
            {
                if (!nearTarget && straightThrough && movement.Moving && !_bearing.NeedsConfirmation &&
                    prediction.PassedStraight(route.Segment) && route.NextRemaining(pose.Point, next!) > 0 &&
                    pose.Point.DistanceTo(node.Point) < node.Point.DistanceTo(next!.Point))
                {
                    if (!carry || prediction.Lead(Environment.TickCount64) >= pose.Point.DistanceTo(next.Point))
                        movement.Stop();
                    return;
                }
                if (!precise && !nearTarget && route.PastUnconfirmed(pose.Point))
                {
                    movement.Stop();
                    throw new NavigationFailure($"越过节点 {node.Id} 后无法确认前方路段，已停止移动。") { RetryMotion = true };
                }
                if (route.UpcomingTarget(distance) is double remaining)
                {
                    var approach = PlanApproach(prediction, Environment.TickCount64, remaining, GroundTarget.Radius, 0,
                        movement.Moving, precise: true);
                    targetEase = approach.Ease;
                    if (approach.Release) roll = carry = false;
                }
            }
            if (roll && nearTarget && !straightThrough) return;
            bool adjustCurve = horizon != null;
            if (adjustCurve && route == null) preview = horizon!.StopCredit;
            long approachTime = Environment.TickCount64;
            string obstaclePace = route?.Segment.Corridor?.PaceAt(pose.Point,
                Math.Clamp((prediction?.Lead(approachTime) ?? 0) + 2, 5, 28)) ?? "auto";
            var nearby = groundStall != null && pose.Motion == SeatMotion.Normal && pose.WaitMs == 0
                ? _scene?.Get(pose.Point, TargetHeading(pose.Point, node.Point), approachTime) : null;
            bool nearBlock = nearby is { Action: not Passage.ClearView };
            if (nearBlock && obstaclePace == "auto") obstaclePace = "run";
            bool stopAhead = distance <= 20 && route?.StopAhead(node, next) == true;
            if (stopAhead) roll = carry = false;
            bool easeForBend = stopAhead || obstaclePace != "auto" || prediction != null &&
                (adjustCurve && horizon!.SlowForBend(distance, arrivalRadius, prediction, approachTime) ||
                groundTrack != null && route?.EaseAhead(pose.Point, prediction, approachTime) == true);
            // Rolling corners skip stationary braking but still need the speed cap.
            if (roll) movement.LimitSprint = targetEase || easeForBend || smoothJoin && distance < 7;
            if (interrupt != null && prediction != null && air == null && pose is { Motion: SeatMotion.Normal, WaitMs: 0 } &&
                movement.Moving && node.Mode is "walk" or "run" or "dash" &&
                (easeForBend || PlanApproach(prediction, approachTime, distance, arrivalRadius, carry ? preview : 0, true).Ease) &&
                await InterruptTravelAsync(interrupt, movement, approachTime))
            {
                prediction.Reset();
                travelDirection = null;
                checkpoint = true;
                continue;
            }
            if (carry && preview > 0 && prediction != null)
            {
                if (node is { Action: "", LandingDelay: 0, DirectGlide: false } &&
                    (route == null || node.Mode == "fly") && prediction.CrossedGoal) nearTarget = true;
                if (nearTarget &&
                    prediction.Lead(Environment.TickCount64) >= pose.Point.DistanceTo(next!.Point))
                {
                    await BrakeAsync(prediction, pose, movement, node.Point, arrivalRadius, allowPulse: false);
                    movement.Stop();
                    return;
                }
            }
            long beforeBrake = _lastMapFix;
            if (prediction != null && !roll &&
                !flightAction &&
                pose.Motion == (air == null ? SeatMotion.Normal : SeatMotion.Flying) &&
                !(nearTarget && carry && preview > 0) &&
                await BrakeAsync(prediction, pose, movement, node.Point, arrivalRadius, carry ? preview : 0,
                    allowPulse: !nearTarget &&
                        (route == null || air != null || !_bearing.NeedsConfirmation &&
                            CanAccelerate(pose.Forward, route.Bearing(pose.Point, 0))),
                    easeForBend: easeForBend, course: route, precise: precise, stopAhead: stopAhead))
            {
                if (measuredGround && route?.ConfirmedReversal == true)
                {
                    Diagnostic?.Invoke("turn-contact");
                    return;
                }
                if (measuredGround && route != null && _lastPosition is WorldPoint stopped &&
                    beforeBrake > 0 && _lastMapFix - beforeBrake is > 0 and <= 900)
                    stoppedStep = new(pose.Point, stopped, _lastMapFix);
                if (route != null && groundTrack != null && distance <= arrivalRadius)
                    brakeContact = pose.Point;
                air?.Interrupt();
                inRange = 0;
                travelDirection = null;
                continue;
            }
            if (!climbing && nearTarget)
            {
                if (carry) return;
                if (route != null && (groundTrack != null || traversal?.Cleared == true) && movement.Moving && distance <= arrivalRadius)
                    brakeContact = pose.Point;
                movement.Stop();
                if (++inRange >= 2)
                {
                    // Climbing turns the character into the wall. The outgoing
                    // dash needs a fresh W reference, not the wall normal.
                    if (route != null && _bearing.NeedsConfirmation) _bearing.Reset();
                    return;
                }
                await Task.Delay(90, _ct);
                continue;
            }
            inRange = 0;
            // Timing is local to the current ground segment. An off-line
            // recovery never uses the generic random side-step near a drop.
            WorldPoint? lineAim = null;
            if (groundTrack != null && pose.Motion == SeatMotion.Normal && pose.WaitMs == 0 &&
                distance > Math.Max(2.7,arrivalRadius))
            {
                var segment = groundTrack.Segment;
                long groundNow = Environment.TickCount64;
                bool overdue = groundTrack.NeedsCorrection(pose.Point, groundNow,
                    prediction?.ApproachSpeed(groundNow) ?? 0);
                if (segment.Offset(pose.Point) > segment.Tolerance)
                {
                    double speed = prediction?.ApproachSpeed(Environment.TickCount64) ?? 0;
                    lineAim = segment.Ahead(pose.Point, Math.Clamp(2.5 + speed * .16, 2.5, 7));
                    movement.LimitSprint = true;
                    // A small cross-track error is corrected while moving.
                    // Stopping and turning perpendicular here causes a visible
                    // zigzag even on an unobstructed straight.
                    if (overdue && segment.Corridor == null && (route == null || segment.Offset(pose.Point) > RouteCourse.SoftHalfWidth))
                    {
                        double radius = !precise && route != null && segment.Curve == null ? arrivalRadius : 0;
                        var fresh = await CorrectGroundAsync(groundTrack, movement, radius);
                        if (groundTrack.Reached(fresh, radius)) return;
                        prediction?.Reset();
                        groundPace.ForgetSpeed();
                        groundStall = new GroundStall();
                        brakeContact = shortContact = null;
                        seatCamera = null;
                        travelDirection = null;
                        offCourse = 0;
                        best = segment.Remaining(fresh);
                        lastProgress.Restart();
                        checkpoint = true;
                        continue;
                    }
                }
            }
            else groundTrack?.ResetSamples();
            if (groundTrack != null && groundStall != null &&
                groundStall.Observe(pose, (route != null || lineAim == null) && distance >= (route == null ? 6 : 3) ? movement.Keys : "stop",
                    Environment.TickCount64, route?.ContactCorrection(pose.Point) != null) is > 0 and var attempt &&
                (route != null || await TryLocalPathAsync(groundTrack, movement, pose, attempt, nearby)))
            {
                if (route != null && attempt == 1 && nearby is { PassageVisible: true })
                {
                    // An approaching door can open while the old image is
                    // still occluded. Retain the route and get a fresh fix.
                    movement.Stop();
                    groundTrack.ResetSamples();
                    await Task.Delay(240, _ct);
                    Diagnostic?.Invoke("line-passage-recheck");
                }
                else if (route != null && !await ReleaseGroundContactAsync(groundTrack, movement, pose))
                {
                    bool aligned = route.ContactAligned(pose, movement.Chord);
                    movement.Stop();
                    groundTrack.ResetSamples();
                    if (route.ContactCorrection(pose.Point) is double correction && pose.Forward is double reference &&
                        (!_bearing.NeedsConfirmation || aligned))
                    {
                        var keys = DirectionKeys(SeatVision.AngleDifference(correction, reference));
                        if (!route.TryCorrection(pose.Point, ChordHeading(reference, keys.First, keys.Second)))
                        {
                            _bearing.Reset();
                            prediction?.Reset();
                            checkpoint = true;
                            Diagnostic?.Invoke("line-contact-recheck");
                            continue;
                        }
                        Diagnostic?.Invoke("line-contact");
                        _ct.ThrowIfCancellationRequested();
                        movement.Hold(keys.First, keys.Second, false);
                        try { await Task.Delay(150, _ct); }
                        finally { movement.Stop(); }
                        if (_bearing.NeedsConfirmation) _bearing.Reset();
                    }
                    else
                    {
                        _bearing.Reset();
                        Shots?.Stage("line-recheck");
                    }
                }
                prediction?.Reset();
                groundPace.ForgetSpeed();
                seatCamera = travelDirection = null;
                lastProgress.Restart();
                checkpoint = true;
                continue;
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
                JumpIfDue();
                continue;
            }
            WorldPoint? curveAim = route == null && adjustCurve && pose.WaitMs == 0 && pose.Motion != SeatMotion.Climbing
                ? horizon!.Aim(pose.Point, arrivalRadius, prediction, Environment.TickCount64) : null;
            if (groundLaunch && travel != null && pose.Motion == SeatMotion.Normal && distance > 15 &&
                pose.Arrow is double actorHeading)
            {
                movement.Stop();
                if (!MavuikaTravel.Aligned(pose, node.Point))
                {
                    if (++launchAlignment > 2)
                        throw new NavigationFailure("飞行起点方向未对准，已停止起跳。") { RetryMotion = true };
                    await CenterAsync(actorHeading);
                    var (chord, trim) = RouteCourse.Select(TargetHeading(pose.Point, node.Point),
                        actorHeading, distance, null, false);
                    long wait = _centerReadyAt - Environment.TickCount64;
                    if (wait > 0) await Task.Delay((int)wait, _ct);
                    if (trim != 0) await TurnAsync(trim, hall: true);
                    var keys = DirectionKeys(chord);
                    Diagnostic?.Invoke("launch-align");
                    movement.Hold(keys.First, keys.Second, false);
                    await Task.Delay(165, _ct);
                    movement.Stop();
                    await Task.Delay(120, _ct);
                    _bearing.Reset();
                    checkpoint = true;
                    continue;
                }
                await CenterAsync(actorHeading);
                pose = pose with { Forward = actorHeading };
                groundLaunch = mayBoard = false;
            }
            if (groundLaunch)
            {
                groundLaunch = false;
                // A backward jump can swing the camera as the glider opens.
                // Align while stationary. Never delay an airborne or scripted entry.
                if (pose.Motion == SeatMotion.Normal && pose.Forward is double launchAxis && distance > 6 &&
                    !_bearing.NeedsConfirmation)
                {
                    double launchHeading = TargetHeading(pose.Point, node.Point);
                    double turn = SeatVision.AngleDifference(launchHeading, launchAxis);
                    // A backwards approach may need more than a full mouse
                    // stroke. Use the already aligned character in that case.
                    if (Math.Abs(turn) > 120 && pose.Arrow is double actor &&
                        Math.Abs(SeatVision.AngleDifference(launchHeading, actor)) < 55)
                    {
                        await CenterAsync(actor);
                        pose = pose with { Forward = actor };
                        turn = SeatVision.AngleDifference(launchHeading, actor);
                    }
                    if (Math.Abs(turn) > 4)
                    {
                        long wait = _centerReadyAt - Environment.TickCount64;
                        if (wait > 0) await Task.Delay((int)wait, _ct);
                        Diagnostic?.Invoke("launch-align");
                        await TurnAsync(turn, opening: true, hall: true);
                        pose = pose with { Forward = _bearing.Forward };
                    }
                    if (distance > 15 && Math.Abs(SeatVision.AngleDifference(
                        TargetHeading(pose.Point, node.Point), pose.Forward!.Value)) <= 20)
                    {
                        movement.Hold("W", null, false);
                        launchRun = Environment.TickCount64;
                        continue;
                    }
                }
            }
            if (launchRun is long launchStarted)
            {
                launchRun = null;
                if (pose.Motion == SeatMotion.Normal && movement.Advancing && pose.WaitMs == 0)
                {
                    long elapsed = Environment.TickCount64 - launchStarted;
                    if (pose.VerifiedForward && pose.Arrow is double direction)
                    {
                        // A launch can follow a braking pulse that did not move
                        // far enough to verify the camera. Verify W on the run-up.
                        double trim = SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), direction);
                        if (Math.Abs(trim) is > 4 and <= 38)
                        {
                            Diagnostic?.Invoke("launch-trim");
                            await TurnAsync(trim, hall: true);
                            pose = pose with { Forward = _bearing.Forward };
                        }
                    }
                    else if (elapsed < 540 && distance > 12)
                    {
                        launchRun = launchStarted;
                        movement.Hold("W", null, false);
                        continue;
                    }
                }
            }
            if (air != null && travel?.OwnsLaunch == true && prediction != null &&
                await travel.RepeatAsync(movement, pose, node.Point, prediction, air: true))
            {
                impulse.Restart();
                continue;
            }
            if (route != null && air != null && (node.Action == "stop_flying" ||
                previous is { Type: "path", Mode: "walk" or "dash" or "run" }) && !_bearing.NeedsConfirmation &&
                air.StartTrim(pose) is double airTrim && airTrim != 0)
            {
                int delta = _bearing.Plan(airTrim, now: Environment.TickCount64, routeTrim: true);
                if (delta != 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    _game.Move(delta, 0);
                    pose = pose with { Forward = _bearing.Forward };
                    Shots?.Stage("glide-align");
                }
            }
            if (air != null && (curveAim is WorldPoint glideAim && SteerFlightBend(air, pose, glideAim, distance,
                    arrivalRadius, movement) || SteerFlight(air, pose, arrivalRadius, movement)))
            {
                impulse.Restart();
                continue;
            }
            if (route != null && !scriptedJump && pose.Motion == SeatMotion.Normal &&
                (traversal?.Cleared == true || node.Mode is "walk" or "dash" or "run" or "jump" or "climb"))
            {
                long now = Environment.TickCount64;
                double speedNow = prediction?.ApproachSpeed(now) ?? 0;
                double desired = route.Follow(pose, speedNow, _lastMapFix, movement.Moving,
                    groundTrack != null && !_bearing.NeedsConfirmation);
                bool shortApproach = route.ShortApproach(node) && !crossedLaunch &&
                    traversal is { Attached: false } && pose.WaitMs == 0;
                if (shortApproach && route.MissedApproach(pose.Point, best, arrivalRadius))
                {
                    movement.Stop();
                    throw new NavigationFailure($"节点 {node.Id} 越过短途接近段，未确认到达，已停止移动。") { RetryMotion = true };
                }
                if (shortApproach && distance <= 4 && !route.PastUnconfirmed(pose.Point))
                    desired = TargetHeading(pose.Point, node.Point);
                if (roll) desired = route.CurveBearing(desired, pose, speedNow, arrivalRadius, node, next);
                // After pulling up, a short obstacle can block the remaining
                // walk to a fly waypoint. One tap, then remeasure on foot.
                if (node is { Type: "path", Mode: "fly", Action: "", SyncPoint: "", DirectGlide: false } &&
                    !route.ScriptedEntry && traversal?.Cleared == true && travel?.Engaged != true &&
                    traversal.RetryApproach(pose, distance, arrivalRadius,
                        distance is >= 3.5 and <= 9 && movement.Moving && !_bearing.NeedsConfirmation &&
                        CanAccelerate(pose.Arrow, TargetHeading(pose.Point, node.Point)), now, stepOver: true))
                {
                    movement.MaintainChord();
                    _ct.ThrowIfCancellationRequested();
                    _game.Press("SPACE");
                    Diagnostic?.Invoke("wall-step-over");
                    impulse.Restart();
                    prediction?.Reset();
                    continue;
                }
                if (node.Mode is "jump" or "climb" &&
                    traversal?.RetryApproach(pose, distance, arrivalRadius, movement.Moving, now) == true)
                {
                    faceApproach = firstJump = true;
                    climbRun = null;
                    jumpApproach = new RouteCourse.JumpApproach();
                    Diagnostic?.Invoke("climb-retry");
                }
                var held = movement.Chord;
                // The actor follows the measured chord. Center on that actor
                // once aligned, then drive straight ahead. An in-air script
                // or an already reached waypoint must never be delayed.
                if (faceApproach && !(shortApproach && distance <= 3) &&
                    pose.WaitMs == 0 && (node.Mode == "climb" || distance <= 6 || !firstJump && lastProgress.ElapsedMilliseconds > 900) &&
                    pose.Arrow is double approach &&
                    Math.Abs(SeatVision.AngleDifference(desired, approach)) <= 18)
                {
                    faceApproach = false;
                    movement.Stop();
                    await CenterAsync(approach);
                    Diagnostic?.Invoke("climb-approach");
                    _ct.ThrowIfCancellationRequested();
                    movement.Hold("W", null, false);
                    climbRun = Environment.TickCount64;
                    continue;
                }
                if (pose.Forward is not double routeAxis)
                {
                    StopForHeading(movement);
                    prediction?.Reset();
                    seatCamera = travelDirection = null;
                    groundTrack?.ResetSamples();
                    checkpoint = true;
                    continue;
                }

                // Ordinary travel turns the camera, never the keyboard. Explicit
                // headings, wall contact and timed movement retain their own inputs.
                bool followView = node.Mode is "walk" or "run" or "dash" &&
                    !route.ScriptedEntry && !stayMounted && travel?.Engaged != true &&
                    water?.NearWater != true && traversal?.Attached != true;
                var (chord, trim) = followView
                    ? RouteCourse.FollowCamera(desired, routeAxis, _bearing.NeedsConfirmation)
                    : RouteCourse.Select(desired, routeAxis, distance, held, _bearing.NeedsConfirmation);
                if (followView && Math.Abs(trim) > 20)
                {
                    movement.Stop();
                    prediction?.Reset();
                    groundTrack?.ResetSamples();
                    long delay = _centerReadyAt - Environment.TickCount64;
                    if (delay > 0) await Task.Delay((int)delay, _ct);
                    Diagnostic?.Invoke(FormattableString.Invariant($"follow-turn-{trim:F1}-key0"));
                    if (Math.Abs(trim) > 120 && !triedPivot && _confirmedMapLayer is { } layer &&
                        _lastMapFix > Environment.TickCount64 - 250 && !_bearing.NeedsConfirmation &&
                        await TapAndCenterAsync(route, movement, pose, layer, routeAxis, desired))
                    {
                        // A large stationary turn is often blind during combat.
                        // Face the intended chord first, then use the middle button.
                        triedPivot = true;
                        checkpoint = true;
                        continue;
                    }
                    if (Math.Abs(trim) > 120)
                        await FaceLargeTurnAsync(pose.Point, ProjectMotion(pose.Point, desired, 6), trim);
                    else
                        await TurnAsync(trim, opening: true, hall: true);
                    // No key-down on an old pose after a turn in place.
                    continue;
                }
                if (node.Mode is "walk" or "run" or "dash" && !route.ScriptedEntry)
                {
                    double span = Math.Clamp((speedNow > 0 ? speedNow : 8) *
                        ((prediction?.Cadence ?? .14) + (prediction?.Processing(now) ?? 0)), .6, 12);
                    // A pending trim belongs to the preceding leg. Its forecast
                    // is not a measured heading for the new corner.
                    if (followView && _bearing.NeedsConfirmation &&
                        Math.Abs(SeatVision.AngleDifference(desired, routeAxis)) > 20)
                    {
                        StopForHeading(movement);
                        prediction?.Reset();
                        groundTrack?.ResetSamples();
                        checkpoint = true;
                        continue;
                    }
                    if (!route.SafeChord(pose.Point, routeAxis, desired, span, ref chord, ref trim) || followView && chord != 0)
                    {
                        movement.Stop();
                        throw new NavigationFailure($"节点 {node.Id} 前方没有可用的按键方向，已停止以避免回头、离开走廊或进入禁行区。");
                    }
                }
                bool sameKeys = held == chord;
                bool stalledJump = node is { Mode: "jump", Type: "path", Action: "", Commands.Count: 0, SyncPoint: "" } &&
                    !firstJump && !route.ScriptedEntry && !crossedLaunch && next?.Mode != "climb" &&
                    traversal?.Cleared != true && jumpApproach.RecheckHeading(pose, desired, distance, sameKeys, _lastMapFix);
                if (stalledJump || route.LostHeading(pose, sameKeys, desired, now))
                {
                    StopForHeading(movement);
                    prediction?.Reset();
                    groundTrack?.ResetSamples();
                    checkpoint = true;
                    continue;
                }
                _ct.ThrowIfCancellationRequested();
                var keys = DirectionKeys(chord);
                if (trim != 0)
                {
                    if (held == null)
                    {
                        movement.Stop();
                        long delay = _centerReadyAt - Environment.TickCount64;
                        if (delay > 0) await Task.Delay((int)delay, _ct);
                    }
                    else movement.Hold(keys.First, keys.Second, false);
                    if (followView)
                        Diagnostic?.Invoke(FormattableString.Invariant($"follow-turn-{trim:F1}-key{chord:F0}"));
                    await TurnAsync(trim, routeTrim: true);
                    prediction?.Reset();
                }
                // Never sprint into an unverified heading. Keep the same
                // chord while measuring its effect, including on rear legs.
                _ct.ThrowIfCancellationRequested();
                if (stopAhead || obstaclePace != "auto" || !sameKeys || _bearing.NeedsConfirmation || water?.NearWater == true || !CanAccelerate(pose.Arrow, desired) ||
                    rollingCorner && distance < 7 ||
                    !route.ScriptedEntry && route.Segment.Offset(pose.Point) > .9)
                    movement.Hold(keys.First, keys.Second, false);
                else if (travel?.Engaged == true && trim == 0 && !easeForBend && prediction != null &&
                    pose.Motion == SeatMotion.Normal &&
                    await travel.RepeatAsync(movement, pose, node.Point, prediction, air: false, straight: straightRun))
                    continue;
                else movement.HoldTravel(keys.First, keys.Second, node.Mode, distance, now);
                if (obstaclePace == "walk")
                {
                    // Limit each step near a walk-only zone. Reacquire a real
                    // position before commanding the next step. Never toggle
                    // the user's persistent walk/run setting.
                    try { await Task.Delay(RouteCourse.WalkPulse(speedNow), _ct); }
                    finally { movement.Stop(); }
                    previousWalkPulse = true;
                    prediction?.Reset();
                    checkpoint = true;
                    continue;
                }
                if (firstJump && node.Mode == "jump" && next?.Mode == "climb" && !route.ScriptedEntry)
                {
                    long heldSince = Environment.TickCount64;
                    if (held == null || pose.WaitMs != 0) climbRun = heldSince;
                    climbRun ??= heldSince;
                    if (RouteCourse.RunUpToClimb(heldSince - climbRun.Value, distance, desired, pose.Arrow))
                        continue;
                }
                if (node.Mode != "jump" || firstJump ||
                    !jumpApproach.Approaching(distance, pose.WaitMs, now))
                    JumpIfDue();
                continue;
            }
            // Preserve the script's forward input until the crossing ends.
            double bearing = TargetHeading(pose.Point, lineAim ?? curveAim ?? node.Point);
            if (scriptedJump && (pose.Arrow ?? pose.Forward) is double axisAtLanding &&
                CrossedLaunch(node.Point, pose.Point, axisAtLanding))
            {
                scriptedJump = false;
                crossedLaunch = true;
                travelDirection = null;
                _bearing.Reset(axisAtLanding);
                seatCamera = axisAtLanding;
                Shots?.Stage("launch-crossed");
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
            if (nearBlock) movement.Hold(primary, secondary, false);
            else movement.HoldTravel(primary, secondary, node.Mode, distance, Environment.TickCount64);
            if (node.Mode == "fly" && pose.Motion == SeatMotion.Normal && impulse.ElapsedMilliseconds >= 300 &&
                travel?.OwnsLaunch != true)
            {
                _game.Press("SPACE");
                impulse.Restart();
            }
            else JumpIfDue();
        }

        void JumpIfDue()
        {
            // A jump across the lip is already in progress. Spamming Space on
            // the first ground frame launches a second jump past the waypoint.
            if (traversal?.Cleared == true) return;
            if (crossedLaunch || node.Mode != "jump" ||
                !firstJump && impulse.ElapsedMilliseconds < 200) return;
            _ct.ThrowIfCancellationRequested();
            if (firstJump && scriptedJump && _lastForwardSkill is long skill)
            {
                Shots?.MarkJump($"skill-to-jump-{Environment.TickCount64 - skill}ms");
                _lastForwardSkill = null;
            }
            _game.Press("SPACE");
            firstJump = false;
            impulse.Restart();
        }
        throw new NavigationFailure("路线节点移动时间已用完") { RetryMotion = true };
    }

    private async Task LandAsync(SeatWaypoint node, RouteCourse? controller, SeatWaypoint? next)
    {
        var arrival = controller?.FlightArrival;
        bool toGround = controller != null && !node.DirectGlide &&
            next is { Type: "path" or "target", Mode: "dash" or "walk" or "run" };
        // The glider and landing action can change the relation between the
        // character and W. Establish a new reference on the ground.
        _bearing.Reset();
        // An extra capture after reaching stop_flying can carry the glider
        // past a narrow ledge. Reuse only this leg's fresh measured arrival.
        _ct.ThrowIfCancellationRequested();
        var pose = arrival is { } fix && Environment.TickCount64 - fix.At is >= 0 and <= 155
            ? fix.Pose : await ReadPositionAsync();
        if (node.DirectGlide && pose.Point.DistanceTo(node.Point) > 4)
            throw new NavigationFailure("直飞未到路线落点，取消强制落地") { RetryMotion = true };
        // The space icon is also absent during free fall. For a file
        // stop_flying action, do not skip the plunge or start walking in air.
        if (pose.Motion != SeatMotion.Flying &&
            (!toGround || pose.Motion != SeatMotion.Normal)) return;
        if (node.LandingDelaySpecified || node.LandingDelay > 0)
        {
            _game.Press("SPACE");
            await Task.Delay(node.LandingDelay, _ct);
            _game.Press("SPACE");
            await Task.Delay(300, _ct);
        }
        await HoldMouseAsync("left", 65);
        var watch = Stopwatch.StartNew();
        bool retried = false;
        int landed = 0;
        WorldPoint? settledAt = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(24))
        {
            await Task.Delay(240, _ct);
            pose = await ReadPositionAsync();
            if (pose.Motion != SeatMotion.Flying)
            {
                if (toGround)
                {
                    if (pose.Motion != SeatMotion.Normal || pose.WaitMs > 0)
                    {
                        landed = 0;
                        settledAt = null;
                        continue;
                    }
                    if (settledAt is not WorldPoint anchor || anchor.DistanceTo(pose.Point) > .9)
                    {
                        landed = 0;
                        settledAt = pose.Point;
                    }
                }
                if (++landed >= (toGround || arrival != null ? 3 : 2))
                {
                    double reach = toGround ? GroundTrack.ReturnDistance(controller!.Segment.Tolerance, 0) : 4;
                    if (pose.Point.DistanceTo(node.Point) > reach)
                        throw new NavigationFailure("落地后偏离路线目标。") { RetryMotion = true };
                    return;
                }
                continue;
            }
            landed = 0;
            settledAt = null;
            if (!retried && watch.Elapsed >= TimeSpan.FromSeconds(2))
            {
                retried = true;
                if (node.DirectGlide && pose.Point.DistanceTo(node.Point) > 4)
                    throw new NavigationFailure("直飞未到路线落点，取消强制落地") { RetryMotion = true };
                await HoldMouseAsync("left", 65);
            }
        }
        throw new NavigationFailure("未确认结束飞行。") { RetryMotion = true };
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
            if (origin is not { } start || now - since > 900 ||
                start.DistanceTo(point) > (now - since <= 450 ? 28 : 8))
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

    // The map texture can zoom under a fixed HUD marker. Compare the
    // fitted world scale, independently of the size or angle of the arrow.
    private static bool ZoomChanged(double? before, double? after, double tolerance = .06) =>
        before is > 0 && after is > 0 &&
        Math.Abs(after.Value - before.Value) > tolerance * Math.Min(before.Value, after.Value);

    // Require two consistent fixes after a gap or at a stationary checkpoint.
    private sealed class SeatRetry
    {
        private WorldPoint? position;
        private double? facing;
        private double? scale;
        private long stamp;

        internal void Miss() => position = null;

        // Locate narrows its radius after a match. A movement macro can
        // leave the last committed fix outside that window. Centre only
        // the next search on the candidate, never the route or progress.
        internal WorldPoint SearchAnchor(WorldPoint committed, long now) =>
            position is { } candidate && now - stamp is >= 0 and <= 850 &&
            candidate.DistanceTo(committed) <= 28 ? candidate : committed;

        internal bool Confirm(WorldPoint point, double? heading, long now, double? mapScale = null)
        {
            bool stable = position is { } last && now - stamp is >= 45 and <= 850 &&
                !ZoomChanged(scale, mapScale, .035) &&
                last.DistanceTo(point) <= 1.5 &&
                (heading == null && facing == null || heading is double current && facing is double prior &&
                    Math.Abs(SeatVision.AngleDifference(current, prior)) <= 10);
            position = point;
            scale = mapScale;
            facing = heading;
            stamp = now;
            return stable;
        }
    }

    private Mat? NavigationFrame(bool fresh, out long receivedAt)
    {
        receivedAt = 0;
        if (!fresh || _game is not GameWindow window) return GameVision.CaptureIfAvailable(_game, fresh);
        try { return window.Capture(true, true, out receivedAt); }
        catch (TimeoutException) { return null; }
    }

    private async Task<Pose> ReadPositionAsync(bool heading = false, SeatMovement? movement = null,
        WorldPoint? destination = null, double radius = 0, ForwardCourse? course = null, bool checkpoint = false,
        WaterCourse? water = null, MotionPrior? prediction = null, bool routeChords = false, MavuikaTravel? travel = null)
    {
        using var pauseActionFrames = (_game as GameWindow)?.ActionFrames.Pause();
#if SOLO_MAP_REPLAY
        if (_game is SoloCheck && _replayFix != null)
        {
            _ct.ThrowIfCancellationRequested();
            var observed = _replayFix();
            _lastPosition = observed.Point;
            _lastMapFix = Environment.TickCount64;
            return observed;
        }
#endif
        var expected = _lastPosition ?? throw new InvalidOperationException("当前尚无可验证的传送落点，无法进行局部小地图定位。");
        bool recovered = false;
        string? lastMiss = null;
        bool located = false;
        bool retriedSurface = false;
        WorldPoint? tracked = null;
        bool crossing = false;
        bool triedCalibration = false, calibrated = false, obscuredTerrain = false;
        WeakTerrain terrain = WeakTerrain.None;
        double crossingUncertainty = 0;
        long? hudMissingSince = null;
        SeatRetry? retry = null;
        long notifyAt = 750;
        double? lastSector = null;
        double? stationaryAxis = null;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 30000)
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = NavigationFrame(movement != null || heading || retry != null, out long receivedAt);
            if (frame != null && _pendingShield.HasValue) ObserveNextShieldFrame(frame);
            if (movement?.RecoverFromStall() == true)
            {
                water?.Reset();
                prediction?.Reset();
                prediction?.Memory.ForgetSpeed();
                retry = new SeatRetry();
                continue;
            }
            bool world = frame is not null && _vision.IsMain(frame);
            if (!world) _weatherMap?.Interrupt();
            long now = Environment.TickCount64;
            long sampleAt = receivedAt > 0 ? receivedAt : now;
            if (movement is { Moving: true } && now - sampleAt > 250)
            {
                movement.Stop();
                _bearing.Reset();
                prediction?.Reset();
                prediction?.Memory.ForgetSpeed();
                water?.Reset();
                retry = new SeatRetry();
                continue;
            }
            if (world && travel != null)
            {
                travel.Observe(frame!);
                if (movement is { Moving: true } && destination is WorldPoint flightGoal)
                    travel.CheckFlight(frame!, sampleAt, expected.DistanceTo(flightGoal), movement);
            }
            hudMissingSince = world ? null : hudMissingSince ?? now;
            var forecast = world && retry == null && !crossing && movement is { Moving: true }
                ? prediction?.Predict(expected, sampleAt, movement.Keys) : null;
            // Keep a stable reference to catch a gradual zoom too.
            double? priorScale = _confirmedScale ?? _mapScale;
            var previousMap = (_mapScale, _mapRotation, _lastMapFix);
            bool deferRescan = !_retryMapOnMiss && routeChords && forecast.HasValue && prediction?.Memory == groundPace &&
                movement is { Moving: true, Sprinting: false } && !_bearing.NeedsConfirmation &&
                destination is WorldPoint farGoal && expected.DistanceTo(farGoal) > 9 &&
                now - _lastMapFix is > 0 and <= GroundFlow.LimitMs;
            var locatedAt = world ? Locate(frame!, forecast ?? retry?.SearchAnchor(expected, now) ?? expected,
                travelSpeed: prediction?.ApproachSpeed(now) ?? 0, deferRescan: deferRescan, repeated: retriedSurface) : null;
            if (locatedAt != null) _lastMapFix = sampleAt;
            if (locatedAt is { } candidate && (candidate.Point.DistanceTo(expected) > 28 ||
                crossing && !calibrated && !water!.Plausible(expected, candidate.Point, crossingUncertainty)))
            {
                _fixRejection = candidate.Point.DistanceTo(expected) > 28 ? "jump" : "water";
                locatedAt = null;
                (_mapScale, _mapRotation, _lastMapFix) = previousMap;
            }
            if (locatedAt == null) _bearing.ForgetCamera();
            if (!world) _scene?.Reset();
            else if (locatedAt == null && !deferRescan && !crossing)
                _scene?.Sample(frame!, sampleAt, expected, null, _mapRotation, null, null, false);
            // Sparse uncovered terrain can briefly lose SIFT while the map
            // itself still scrolls coherently. This never commits a coordinate.
            if (locatedAt == null && world && retry == null && routeChords && !crossing &&
                !retriedSurface && _mapLayer == null && _weatherMap?.CoversPosition(expected) == false &&
                prediction?.Memory == groundPace && destination is WorldPoint endpoint &&
                movement is { Moving: true, Sprinting: false, Chord: not null } && !_bearing.NeedsConfirmation &&
                _mapScale is double fixedScale && _vision.Motion(frame!) == SeatMotion.Normal &&
                _groundFlow.Track(frame!, prediction, _lastMapFix, sampleAt - _lastMapFix,
                    expected, endpoint, fixedScale, _mapRotation, SeatArrow.Heading(frame!) + _mapRotation) is WorldPoint trace &&
                Environment.TickCount64 - _lastMapFix < GroundFlow.BridgeMs &&
                (tracked == null || trace.DistanceTo(endpoint) <= tracked.Value.DistanceTo(endpoint) + .25))
            {
                movement.LimitHold(_lastMapFix + GroundFlow.BridgeMs);
                if (tracked == null) Diagnostic?.Invoke("ground-flow");
                tracked = trace;
                _scene?.Sample(frame!, sampleAt, trace, _bearing.Forward, _mapRotation, _routeMap, destination, false);
                continue;
            }
            if (tracked is WorldPoint checkFlow)
            {
                tracked = null;
                if (locatedAt is not { } reacquired || reacquired.Point.DistanceTo(checkFlow) > 3)
                {
                    movement?.Stop();
                    prediction?.Reset();
                    _bearing.Interrupt();
                    retry = new SeatRetry();
                }
            }
            if (locatedAt != null && ZoomChanged(priorScale, _mapScale))
            {
                _confirmedScale = null;
                movement?.Stop();
                _bearing.Interrupt();
                _bearing.ForgetCamera();
                course?.Reset();
                water?.Reset();
                prediction?.Reset();
                groundPace.ForgetSpeed();
                flightPace.ForgetSpeed();
                retry ??= new SeatRetry();
                retry.Miss();
                Shots?.Stage("map-zoom");
            }
            if (forecast is WorldPoint predicted && locatedAt is { } observed &&
                MotionPrior.RequiresConfirmation(expected, predicted, observed.Point))
            {
                // A sharp turn or collision can also produce this discrepancy.
                // Recheck from the last real coordinate, without snapping to the route.
                movement!.Stop();
                prediction!.Reset();
                water?.Reset();
                retry = new SeatRetry();
                _fixRejection = "prediction";
                locatedAt = null;
                (_mapScale, _mapRotation, _lastMapFix) = previousMap;
                _weatherMap?.Interrupt();
            }
            // Positive water evidence takes precedence over the brief ground
            // flow retry. Uniform water cannot corroborate a ground flow vector.
            double? waterChord = movement is { Moving: true, Sprinting: false } && water != null
                ? movement.Chord : null;
            bool steadyInput = water?.SameInput(waterChord) == true &&
                (waterChord == 0 || routeChords && !_bearing.NeedsConfirmation);
            bool openWater = world && deferRescan && locatedAt == null && retry == null && steadyInput &&
                _weatherMap is { DeferredSurface: true, AwaitingConfirmation: false } &&
                WaterCourse.Classify(frame!, false, out _) == WeakTerrain.Water;
            // The prior moves the search window, never the confirmed position.
            // Beyond the first weak sample require independent terrain motion.
            if (!openWater && deferRescan && locatedAt == null && world && retry == null && !crossing &&
                forecast is WorldPoint projected && destination is WorldPoint goal &&
                movement is { Moving: true, Sprinting: false } && !_bearing.NeedsConfirmation &&
                _weatherMap?.DeferredSurface == true && _vision.Motion(frame!) == SeatMotion.Normal &&
                _mapScale is double scale)
            {
                var arrowNow = SeatArrow.Heading(frame!) + _mapRotation;
                long age = Environment.TickCount64 - _lastMapFix;
                bool extended = retriedSurface || age > 155;
                if (RouteCourse.CanWaitForFix(expected, projected, goal, age, arrowNow, extended) &&
                    (!extended || _groundFlow.Supports(frame!, prediction, _lastMapFix, expected, projected, scale, _mapRotation)) &&
                    Environment.TickCount64 - _lastMapFix <= GroundFlow.LimitMs)
                {
                    movement.LimitHold(_lastMapFix + GroundFlow.LimitMs);
                    retriedSurface = true;
                    _scene?.Sample(frame!, sampleAt, projected, _bearing.Forward, _mapRotation, _routeMap, destination, false);
                    continue;
                }
            }
            if (!openWater && !crossing && retriedSurface && retry == null && (locatedAt == null ||
                Environment.TickCount64 - previousMap._lastMapFix > GroundFlow.LimitMs))
            {
                movement!.Stop();
                _bearing.Interrupt();
                course?.Reset();
                prediction?.Reset();
                retry = new SeatRetry();
                Diagnostic?.Invoke("ground-recheck");
            }
            bool gap = steadyInput && locatedAt == null && world && retry == null &&
                _weatherMap?.AwaitingConfirmation != true;
            WeakTerrain texture = openWater ? WeakTerrain.Water : WeakTerrain.None;
            if (!openWater && (gap || water != null && world && locatedAt == null && !triedCalibration &&
                !obscuredTerrain && movement is { Moving: true }))
            {
                texture = WaterCourse.Classify(frame!, crossing, out bool veiled);
                obscuredTerrain |= veiled;
            }
            if (texture > terrain) terrain = texture;
            if (gap && waterChord is double held && (held == 0 || texture == WeakTerrain.Water) &&
                texture != WeakTerrain.None && !(terrain >= WeakTerrain.Ice && texture == WeakTerrain.Water) &&
                Environment.TickCount64 - sampleAt <= 250 &&
                water!.Predict(sampleAt, SeatArrow.Heading(frame!), _vision.Motion(frame!), out var prior,
                    ice: terrain == WeakTerrain.Ice, coastSeconds: prediction?.Memory.CoastSeconds ?? 0,
                    snow: terrain == WeakTerrain.Snow,
                    steer: routeChords && terrain == WeakTerrain.Water && !_bearing.NeedsConfirmation))
            {
                if (!crossing)
                {
                    Diagnostic?.Invoke(terrain switch { WeakTerrain.Ice => "ice-predict", WeakTerrain.Snow => "snow-predict", _ => "water-predict" });
                    Overlay?.Log(terrain switch
                    {
                        WeakTerrain.Ice => "冰面浅纹理，短时沿线推算",
                        WeakTerrain.Snow => "雪雾下仍可见地形，短时沿线推算",
                        _ => "水面沿线推算，等待地形匹配"
                    });
                    Overlay?.HoldPath();
                }
                crossing = true;
                crossingUncertainty = water.Uncertainty;
                expected = prior;
                Overlay?.HoldPath();
                _ct.ThrowIfCancellationRequested();
                movement!.ContinueStraight(held);
                if (water.TrimDegrees != 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    _game.Move(_bearing.TrimCounts(water.TrimDegrees), 0);
                    // Do not reuse a camera axis inferred during dead reckoning.
                    _bearing.Reset();
                    Diagnostic?.Invoke("water-trim");
                }
                await Task.Delay(60, _ct);
                continue;
            }
            if (crossing && retry == null)
            {
                movement!.Stop();
                Overlay?.HoldPath();
                course?.Reset();
                _bearing.Interrupt();
                retry = new SeatRetry();
                Diagnostic?.Invoke("water-check");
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
                // Flight steering also uses the arrow to verify measured displacement.
                double? arrow = heading || destination.HasValue
                    ? SeatArrow.Heading(frame!) + estimate.MapRotation : null;
                bool straight = movement is { Moving: true, Advancing: true } &&
                    motion == SeatMotion.Normal && retry == null;
                bool aligned = false, recenter = false, verified = false;
                double? chord = routeChords && motion == SeatMotion.Normal && retry == null ? movement?.Chord : null;
                if ((straight || chord.HasValue) && destination.HasValue)
                {
                    var reference = _bearing.Forward;
                    verified = _bearing.Observe(estimate.Point, arrow, sampleAt, chord ?? 0);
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
                    if (check)
                    {
                        var sector = SeatCameraSector.Heading(frame!) + estimate.MapRotation;
                        stationaryAxis = sector is double angle && lastSector is double previous &&
                            Math.Abs(SeatVision.AngleDifference(angle, previous)) <= 5 &&
                            (_bearing.Forward is not double known || Math.Abs(SeatVision.AngleDifference(angle, known)) <= 15)
                            ? angle : null;
                        lastSector = sector;
                    }
                    if ((retry != null || check) && !(retry ??= new SeatRetry()).Confirm(estimate.Point, needDirection ? arrow : null, now, _mapScale))
                    {
                        movement?.Stop();
                        await Task.Delay(70, _ct);
                        continue;
                    }
                    if (stationaryAxis is double confirmed && check)
                        _bearing.Reset(confirmed);
                    else if (anchor && arrow is double facing)
                    {
                        if (motion == SeatMotion.Normal && movement?.Moving != true)
                        {
                            await CenterAsync(facing);
                            // Location and HUD may change while the view recenters.
                            if (routeChords) { retry = null; checkpoint = false; continue; }
                        }
                        else
                            _bearing.Reset(facing);
                    }
                    if (!anchor && motion == SeatMotion.Normal && (heading || destination.HasValue) && _bearing.WantsCamera(now))
                        _bearing.ObserveCamera(estimate.Point, SeatCameraSector.Heading(frame!), _mapScale, estimate.MapRotation, now);
                    if (_confirmedScale == null || retry != null) _confirmedScale = _mapScale;
                    _lastPosition = estimate.Point;
                    Overlay?.Measure(estimate.Point, sampleAt, arrow, ReviewZ(estimate.Point, motion));
                    if (crossing) Overlay?.Log("已重新确认地图坐标");
                    if (_routeMap != null && _mapScale is >= .34 and <= 1.72)
                        _routeMap.Observe(estimate.Point);
                    bool onFoot = motion == SeatMotion.Normal && !crossing && travel?.Engaged != true;
                    _scene?.Sample(frame!, sampleAt, estimate.Point, _bearing.Forward, estimate.MapRotation,
                        onFoot ? _routeMap : null, onFoot ? destination : null, onFoot && retry == null);
                    if (crossing || notifyAt > 750) Diagnostic?.Invoke("seat-fix-restored");
                    var pose = new Pose(estimate.Point, _bearing.Forward, motion, arrow,
                        WaitMs: retry != null ? watch.ElapsedMilliseconds : 0, OnBearing: aligned, Recenter: recenter, VerifiedForward: verified);
                    if (water != null)
                    {
                        // Ease off sprint while shore features still give real fixes.
                        water.NearWater = routeChords && motion == SeatMotion.Normal &&
                            WaterCourse.OpenWater(frame!, crossing: true);
                        bool steady = movement is { Moving: true, Sprinting: false } &&
                            (waterChord == 0 || routeChords && waterChord.HasValue && !_bearing.NeedsConfirmation);
                        water.Observe(pose, sampleAt, steady, estimate.MapRotation, waterChord ?? 0);
                    }
                    if (prediction != null)
                    {
                        if (motion == SeatMotion.Climbing || (motion == SeatMotion.Flying) != (prediction.Memory == flightPace))
                        {
                            prediction.Reset();
                            prediction.Memory.ForgetSpeed();
                        }
                        else prediction.Observe(pose, sampleAt, movement?.Keys ?? "stop");
                    }
                    if (routeChords && motion == SeatMotion.Normal && prediction?.Memory == groundPace &&
                        movement is { Moving: true, Sprinting: false } &&
                        destination is WorldPoint far && estimate.Point.DistanceTo(far) > 9)
                        _groundFlow.Remember(frame!, prediction, _lastMapFix);
                    return pose;
                }
            }
            else
            {
                located = false;
                if (!world && hudMissingSince is long hiddenSince && now - hiddenSince > 500)
                    Overlay?.ClearPath();
                else Overlay?.HoldPath();
            }
            if (routeChords)
            {
                string miss = !world ? "hud" : locatedAt != null ? "heading" : _fixRejection;
                if (miss != lastMiss)
                {
                    Diagnostic?.Invoke("fix-miss-" + miss);
                    lastMiss = miss;
                }
                if (movement?.Moving == true)
                    Diagnostic?.Invoke(!world ? "hud-miss" : located ? "arrow-miss" : "map-miss");
            }
            water?.Reset();
            prediction?.Reset();
            prediction?.Memory.ForgetSpeed();
            _bearing.Interrupt();
            course?.Reset();
            movement?.Stop();
            movement?.RecoverFromStall();

            if (_retryMapOnMiss && world && !located && retry == null)
            {
                Diagnostic?.Invoke("map-retry-requested");
                retry = new SeatRetry();
                _weatherMap?.Interrupt();
            }
            if (!triedCalibration && world && !located && movement != null && destination.HasValue && (water != null || _retryMapOnMiss) &&
                _mapLayer == null && (_retryMapOnMiss || terrain != WeakTerrain.None || obscuredTerrain) &&
                watch.ElapsedMilliseconds is >= 1350 and <= 19000 && now - _lastMapCalibration >= 12000 &&
                _vision.Motion(frame!) == SeatMotion.Normal)
            {
                triedCalibration = true;
                _lastMapCalibration = now;
                retry = new SeatRetry();
                Diagnostic?.Invoke("map-calibration");
                if (await _teleport.CalibratePlayerAsync(expected, Math.Clamp(crossingUncertainty + 9, 9, 20)) is { } mapFix)
                {
                    // A coordinate on the overview changes the search centre only.
                    // The normal stationary double fix must still authorize movement.
                    expected = mapFix;
                    calibrated = true;
                    _mapScale = _confirmedScale = null;
                    _mapRotation = 0;
                    _lastMapFix = 0;
                    _weatherMap?.Interrupt();
                    Diagnostic?.Invoke("map-calibration-anchor");
                    Overlay?.Log("已校准小地图搜索位置，等待地形确认");
                }
                continue;
            }
            // Terrain tracking already filters brief weather gaps. If the gap
            // persists, require the same fresh fixes before resuming movement.
            if (retry != null || _weatherMap == null || watch.ElapsedMilliseconds >= 750)
            {
                (retry ??= new SeatRetry()).Miss();
                if (watch.ElapsedMilliseconds >= notifyAt)
                {
                    Diagnostic?.Invoke(located ? "seat-heading-retry" : "seat-position-retry");
                    if (!located)
                    {
                        _weatherMap?.Interrupt();
                        _mapScale = _confirmedScale = null;
                    }
                    notifyAt = notifyAt == 750 ? 10000 : notifyAt + 10000;
                }
            }
            if (!recovered && frame != null && hudMissingSince is long missing && now - missing >= 1_000)
            {
                // Never advance the route using the old coordinates. Only a new local match can resume it.
                _game.ReleaseAll();
                if (_game is GameWindow live) live.RevivedNearby = false;
                await _game.ReturnMainAsync(_ct, TimeSpan.FromSeconds(45));
                _bearing.Reset();
                if (Rendezvous == null && _game is GameWindow { RevivedNearby: true })
                    throw NavigationFailure.AfterRevival();
                _recoveries++;
                recovered = true;
                hudMissingSince = null;
                watch.Restart();
                continue;
            }
            await Task.Delay(
                retry != null ? (watch.ElapsedMilliseconds < 1200 ? 95 : 300) :
                located && watch.ElapsedMilliseconds < 850 ? 55 : SeatTeleport.PollInterval(watch.Elapsed), _ct);
        }
        throw new NavigationFailure(located ? "已定位，无法确认小地图角色三角箭头" : "小地图定位失败或坐标跳变") { RetryMotion = true };
    }

    private string _fixRejection = "no-match";
    private (WorldPoint Point, double MapRotation)? Locate(Mat frame, WorldPoint expected, string? arrivalLayer = null,
        double travelSpeed = 0, bool deferRescan = false, bool repeated = false)
    {
        var now = Environment.TickCount64;
        _lastMeasuredLayer = null;
        _fixRejection = "no-match";
        double limit = _lastPosition == null ? 12 : _lastMapFix == 0 ? 24 :
            Math.Clamp(7 + (now - _lastMapFix) * Math.Max(.016, travelSpeed * .0012), 7, 28);
        _weatherMap ??= new PotMinimapWeather(AppContext.BaseDirectory, _mapLayer?.Area ?? "snow");
        bool covered = _mapLayer != null || _weatherMap.CoversPosition(expected);
        if (covered)
        {
            if (_weatherMap.Observe(frame, expected, _mapScale, _mapRotation, limit, now, travelSpeed, deferRescan, repeated) is { } local)
            {
                if (arrivalLayer != null && local.Layer != arrivalLayer)
                {
                    _fixRejection = "wrong-layer";
                    return null;
                }
                if (_confirmedMapLayer == null || !PotMinimapWeather.SamePositionLayer(_confirmedMapLayer, local.Layer))
                {
                    if (_confirmedMapLayer != null) _scene?.ChangeLayer();
                    _confirmedMapLayer = local.Layer;
                    Diagnostic?.Invoke("map-fix-" + local.Layer);
                }
                _lastMeasuredLayer = local.Layer;
                _mapScale = local.Scale;
                _mapRotation = local.Rotation;
                _lastMapFix = now;
                return (local.Point, local.Rotation);
            }
            // A new layer or scale must be confirmed before moving. A pending match
            // must not be overridden by SIFT on that same frame.
            if (_mapLayer != null || !_weatherMap.CanTryFeatures)
            {
                _fixRejection = _weatherMap.AwaitingConfirmation ? "confirm-layer-scale" : "terrain";
                return null;
            }
        }
        if (_vision.LocateMinimap(MiniMap, frame, expected) is { } fit)
        {
            var center = fit.ToMap(SeatVision.MiniMap.Width / 2.0, SeatVision.MiniMap.Height / 2.0);
            var point = SeatMapFeatures.WorldPosition(center, 2048);
            if (point.DistanceTo(expected) <= (covered ? limit : 28) &&
                (!covered || _weatherMap.Plausible(frame, point, fit.Scale / 2, fit.Rotation, now)))
            {
                _mapScale = fit.Scale / 2;
                _mapRotation = fit.Rotation;
                _lastMapFix = now;
                return (point, fit.Rotation);
            }
            _fixRejection = point.DistanceTo(expected) > (covered ? limit : 28) ? "distance" : "terrain-conflict";
        }
        return null;
    }

    private static double TargetHeading(WorldPoint current, WorldPoint target)
        => Math.Atan2(current.Y - target.Y, current.X - target.X) * 180 / Math.PI;

    // The triangle follows the actor. The camera sector can confirm a mouse turn
    // before the actor follows it, when both visual readings agree with the input.
    private sealed class ArrowReference
    {
        private readonly record struct CameraSample(WorldPoint Point, double Heading, double Scale, double Rotation, long At);

        public double? Forward { get; private set; }
        private WorldPoint? origin;
        private double? prior;
        private long since;
        private int pendingMove;
        private double before;
        private double units = 4.8;
        private double sampleChord;
        private double trimUnits = 6.6;
        private bool pendingTrim;
        private bool pendingHall;
        private long turnAt, nextCameraAt;
        private CameraSample? previousCamera, confirmedCamera, turnAnchor;
        public bool NeedsConfirmation => pendingMove != 0;
        internal int TrimCounts(double degrees) => (int)Math.Round(Math.Clamp(degrees, -5, 5) * trimUnits);

        public void Reset(double? bearing = null)
        {
            Forward = bearing;
            pendingMove = 0;
            previousCamera = confirmedCamera = turnAnchor = null;
            nextCameraAt = 0;
            Interrupt();
        }

        public void Interrupt()
        {
            origin = null;
            prior = null;
        }

        internal int Plan(double difference, bool hall = false, long now = 0, bool routeTrim = false)
        {
            if (Forward is not double start || NeedsConfirmation) return 0;
            before = start;
            // Grounded hall turns measured 30 degrees for 326 counts and
            // 55 for 582. Keep this initial scale local to the hall.
            double scale = hall ? 10.65 : routeTrim ? trimUnits : units;
            pendingTrim = routeTrim;
            pendingMove = (int)Math.Round(Math.Clamp(difference * scale, -1440, 1440));
            if (!NeedsConfirmation) return 0;
            if (routeTrim) Interrupt();
            Forward = start + pendingMove / scale;
            turnAt = now;
            turnAnchor = confirmedCamera is { } reference && now - reference.At is >= 0 and <= 650 &&
                Math.Abs(SeatVision.AngleDifference(reference.Heading, start)) <= 12 ? reference : null;
            previousCamera = confirmedCamera = null;
            pendingHall = hall;
            Interrupt();
            return pendingMove;
        }

        internal bool CanFollow(long now) => !NeedsConfirmation && now - turnAt >= 200 &&
            confirmedCamera is { } sample && now - sample.At is >= 0 and <= 320 &&
            Forward is double axis && Math.Abs(SeatVision.AngleDifference(axis, sample.Heading)) <= 8;

        internal bool WantsCamera(long now) => Forward.HasValue && now >= nextCameraAt;

        internal void ObserveCamera(WorldPoint point, double? sector, double? scale, double mapRotation, long now)
        {
            nextCameraAt = now + 110;
            if (sector is not double angle || !double.IsFinite(angle) || !double.IsFinite(mapRotation) ||
                scale is not double zoom || !double.IsFinite(zoom) || zoom <= 0)
            {
                ForgetCamera();
                return;
            }
            var sample = new CameraSample(point, angle + mapRotation, zoom, mapRotation, now);
            bool stable = previousCamera is { } previous && now - previous.At is >= 45 and <= 500 &&
                Comparable(previous, sample, 5) && Math.Abs(SeatVision.AngleDifference(sample.Heading, previous.Heading)) <= 10;
            previousCamera = sample;
            if (!stable || Forward is not double expected) return;

            if (!NeedsConfirmation)
            {
                confirmedCamera = Math.Abs(SeatVision.AngleDifference(sample.Heading, expected)) <= 12 ? sample : null;
                return;
            }
            if (turnAnchor is not { } anchor || now - turnAt is < 100 or > 1050 || !Comparable(anchor, sample, 10)) return;
            double planned = SeatVision.AngleDifference(expected, before);
            double measured = SeatVision.AngleDifference(sample.Heading, anchor.Heading);
            if (Math.Abs(planned) is < 16 or > 145 || Math.Sign(planned) != Math.Sign(measured) ||
                Math.Abs(measured) < 12 || Math.Abs(planned - measured) > 18 ||
                Math.Abs(SeatVision.AngleDifference(sample.Heading, expected)) > 14) return;

            Confirm(sample.Heading);
            confirmedCamera = sample;
        }

        internal void ForgetCamera() => previousCamera = confirmedCamera = turnAnchor = null;

        private static bool Comparable(CameraSample first, CameraSample second, double distance) =>
            first.Point.DistanceTo(second.Point) <= distance && !ZoomChanged(first.Scale, second.Scale) &&
            Math.Abs(SeatVision.AngleDifference(first.Rotation, second.Rotation)) <= 4;

        internal bool Observe(WorldPoint point, double? arrow, long now, double chord = 0)
        {
            if (arrow is not double facing) { Interrupt(); return false; }
            if (origin is not { } start || now - since > 950 || sampleChord != chord ||
                start.DistanceTo(point) > (now - since <= 450 ? 28 : 9))
            {
                origin = point;
                sampleChord = chord;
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
            Confirm(facing - chord);
            return true;
        }

        private void Confirm(double facing)
        {
            double delta = SeatVision.AngleDifference(facing, before);
            if (NeedsConfirmation && pendingTrim && Math.Abs(delta) is >= 8 and <= 35 &&
                pendingMove / delta is >= 3.5 and <= 14 &&
                Math.Abs(SeatVision.AngleDifference(facing, Forward!.Value)) <= 13)
                trimUnits = .5 * trimUnits + .5 * pendingMove / delta;
            if (NeedsConfirmation && !pendingTrim && !pendingHall && Math.Abs(delta) is >= 25 and <= 145 &&
                pendingMove / delta is >= 0.5 and <= 16 && Math.Abs(pendingMove / units) < 150 &&
                Math.Abs(SeatVision.AngleDifference(facing, Forward!.Value)) <= 20)
                units = 0.35 * units + 0.65 * pendingMove / delta;
            pendingMove = 0;
            turnAnchor = null;
            Forward = facing;
        }
    }

    private readonly ArrowReference _bearing = new();
    private long _centerReadyAt;

    private async Task CenterAsync(double? arrow)
    {
        _ct.ThrowIfCancellationRequested();
        Diagnostic?.Invoke("camera-recenter");
        await HoldMouseAsync("middle", 65);
        await Task.Delay(235, _ct);
        _centerReadyAt = Environment.TickCount64 + 310;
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
        Diagnostic?.Invoke("heading-brake");
        Overlay?.Log("严重偏航，已停止，重新确认朝向");
    }

    private static bool NeedsCourseAdjustment(double difference, double distance) =>
        distance > 8 && Math.Abs(difference) is > 7 and <= 35 &&
        distance * Math.Abs(Math.Sin(difference * Math.PI / 180)) > 2.1;

    private async Task TurnAsync(double difference, bool opening = false, bool hall = false, bool routeTrim = false)
    {
        _ct.ThrowIfCancellationRequested();
        int delta = _bearing.Plan(difference, hall, Environment.TickCount64, routeTrim);
        if (delta == 0) return;
        _game.Move(delta, 0);
        // Give a large spawn turn time to settle before the first W. A
        // stationary triangle cannot confirm the turn and must not be polled.
        await Task.Delay(opening && Math.Abs(difference) > 45 ? 260 : 110, _ct);
    }

    private long? _lastForwardSkill;

    private async Task ExecuteAsync(IReadOnlyList<SeatCommand> commands, SeatMovement? forward,
        bool verifyLift = false)
    {
        groundPace.ForgetSpeed();
        flightPace.ForgetSpeed();
        bool transferred = false;
        _lastForwardSkill = null;
        bool trackTravel = MovesCamera(commands);
        int liftSamples = 0;
        bool missedLift = false;
        if (verifyLift)
        {
            Shots?.Stage("script-before-lift");
            using var ready = GameVision.CaptureIfAvailable(_game, true);
            if (ready == null || !_vision.CanLaunch(ready))
                throw new NavigationFailure("转向后未确认附身动作可用，未起跳");
        }
        string trace = "start";
        long launchAt = 0, releasedAt = 0;
        try
        {
            foreach (var command in commands)
            {
                _ct.ThrowIfCancellationRequested();
                switch (command.Name)
                {
                    case "strategy-avatar":
                        var party = StrategyParty ?? throw new NavigationFailure("未核对简易策略队伍。");
                        await party.SelectActiveAvatarAsync(command.Key, code => Diagnostic?.Invoke(code), _ct,
                            retryBlocked: true);
                        Avatar = command.Key;
                        _bearing.Reset();
                        SoloProgress?.Invoke($"按路线切换至{Avatar}");
                        Diagnostic?.Invoke("strategy-switch");
                        break;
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
                        else if (verifyLift)
                        {
                            // Sample inside the authored interval, leaving its absolute end intact.
                            while (due - Environment.TickCount64 > 110)
                            {
                                long remaining = due - Environment.TickCount64;
                                await Task.Delay((int)Math.Clamp(remaining - 100, 1, 200), _ct);
                                if (due - Environment.TickCount64 < 60) break;
                                Shots?.Stage($"script-{trace}-{command.A + Environment.TickCount64 - due}ms");
                                using var sample = GameVision.CaptureIfAvailable(_game, true);
                                if (sample != null && _vision.Lifted(sample)) liftSamples++;
                            }
                        }
                        else if (trackTravel && command.A >= 600)
                        {
                            // Fast skills can cross the entire local search radius
                            // during one wait. Advance the anchor only on real fixes.
                            while (due - Environment.TickCount64 > 450)
                            {
                                await Task.Delay(250, _ct);
                                if (due - Environment.TickCount64 < 140) break;
                                using var sample = GameVision.CaptureIfAvailable(_game);
                                if (_lastPosition is { } anchor && sample != null && _vision.IsMain(sample) &&
                                    Locate(sample, anchor) is { } fix)
                                {
                                    _lastPosition = fix.Point;
                                    Overlay?.Measure(fix.Point, Environment.TickCount64, null, ReviewZ(fix.Point, _vision.Motion(sample)));
                                    if (_mapScale is >= .34 and <= 1.72)
                                        _routeMap?.Observe(fix.Point);
                                    Shots?.Pose(fix.Point, SeatArrow.Heading(sample), fix.Point.DistanceTo(anchor), "script");
                                }
                            }
                            await Task.Delay((int)Math.Max(0, due - Environment.TickCount64 - 100), _ct);
                        }
                        else await Task.Delay(command.A >= 300 ? command.A - 100 : command.A, _ct);
                        if (!verifyLift && command.A >= 300 && due - Environment.TickCount64 >= 50 &&
                            _lastPosition is { } expected)
                        {
                            using var frame = GameVision.CaptureIfAvailable(_game);
                            if (frame != null && _vision.IsMain(frame) && Locate(frame, expected) is { } estimate && estimate.Point.DistanceTo(expected) <= 28)
                            {
                                _lastPosition = estimate.Point;
                                Overlay?.Measure(estimate.Point, Environment.TickCount64, null, ReviewZ(estimate.Point, _vision.Motion(frame)));
                                if (_mapScale is >= .34 and <= 1.72)
                                    _routeMap?.Observe(estimate.Point);
                            }
                        }
                        if (due > Environment.TickCount64)
                            await Task.Delay((int)Math.Max(0, due - Environment.TickCount64), _ct);
                        break;
                    case "keydown":
                        trace = command.Key;
                        _game.KeyDown(command.Key);
                        if (verifyLift && command.Key == "SPACE") launchAt = Environment.TickCount64;
                        break;
                    case "keyup":
                        _game.KeyUp(command.Key);
                        if (verifyLift && command.Key == "SPACE")
                        {
                            releasedAt = Environment.TickCount64;
                            Shots?.MarkJump($"hold-{releasedAt - launchAt}ms");
                        }
                        if (command.Key == "E") BgiSkillInput();
                        if (command.Key == "E" && _liftPickup != null)
                        {
                            Shots?.Stage("skill-e-released");
                            _liftPickup?.Start();
                        }
                        break;
                    case "keypress":
                        trace = command.Key;
                        if (verifyLift && command.Key == "E")
                        {
                            // Record evidence without changing the script's key stream.
                            missedLift = releasedAt == 0 || liftSamples < 2;
                            verifyLift = false;
                            Shots?.MarkJump($"release-to-skill-{Environment.TickCount64 - releasedAt}ms");
                            releasedAt = 0;
                        }
                        if (forward != null && command.Key == "E")
                        {
                            long pressedAt = Environment.TickCount64;
                            if (_lastForwardSkill is long prior)
                                Shots?.MarkJump($"skill-to-skill-{pressedAt - prior}ms");
                            _lastForwardSkill = pressedAt;
                        }
                        if (command.Key == "SPACE") Shots?.Stage("script-jump");
                        _game.Press(command.Key);
                        if (command.Key == "E") BgiSkillInput();
                        break;
                    case "click": await HoldMouseAsync(command.Key, ScriptClickMs); break;
                    case "mousedown": _game.MouseDown(command.Key); break;
                    case "mouseup": _game.MouseUp(command.Key); break;
                    case "mousehold":
                    case "bgi-charge": await HoldMouseAsync(command.Key, command.A); break;
                    case "wheel": _game.Wheel(command.A); break;
                    case "bgi-attack":
                        for (int elapsed = 0; elapsed <= command.A; elapsed += 200)
                        {
                            _ct.ThrowIfCancellationRequested();
                            await HoldMouseAsync("left", ScriptClickMs);
                            await Task.Delay(200 - ScriptClickMs, _ct);
                        }
                        break;
                    case "bgi-check":
                        if (battleFinished = await FightEndedAsync()) return;
                        break;
                    case "bgi-ready": await WaitBgiReadyAsync(); break;
                    case "bgi-fast":
                        if (ReadBgiSkillCooldown() <= 0)
                        {
                            if (command.A == 0) _game.Press("E");
                            else
                            {
                                _game.KeyDown("E");
                                try { await Task.Delay(command.A,_ct); }
                                finally { _game.KeyUp("E"); }
                            }
                            BgiSkillInput();
                        }
                        break;
                    case "bgi-gadget": await WaitGadgetAsync(command.A); break;
                    case "bgi-pick-around": await PickAroundBgiAsync(command.A); break;
                    case "bgi-skill-wait": await WaitAndUseBgiSkillAsync(command.A); break;
                    case "attack": await HoldMouseAsync("left", Math.Max(20, command.A)); break;
                    case "moveby":
                        _game.Move(command.A, command.B);
                        _bearing.Reset();
                        break;
                    case "hold":
                        _game.KeyDown(command.Key);
                        try { await Task.Delay(command.A, _ct); }
                        finally { _game.KeyUp(command.Key); }
                        if (command.Key == "E") BgiSkillInput();
                        break;
                    default: throw new NotSupportedException($"路线动作 {command.Name} 不受支持。");
                }
            }
            if (commands.Any(c => c.Name is "click" or "attack" or "bgi-attack" || c.Key is "E" or "Q"))
                _bearing.Reset();
            if (missedLift)
                throw new NavigationFailure("简易策略已执行，未确认空格抬升");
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
        _groundFlow.Dispose();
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
        _groundFlow.Dispose();
        _miniMap?.Dispose();
        _miniMap = null;
        _weatherMap?.Dispose();
        _weatherMap = null;
        _teleport.Dispose();
        _vision.Dispose();
    }

    private readonly record struct Pose(WorldPoint Point, double? Forward, SeatMotion Motion, double? Arrow = null, long WaitMs = 0, bool OnBearing = false, bool Recenter = false, bool VerifiedForward = false);
}
