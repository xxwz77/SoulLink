using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Only controlled navigation messages can cross the worker boundary.
internal sealed class NavigationFailure(string detail) : InvalidOperationException(detail);

internal sealed partial class SeatNavigation : IDisposable
{
    private readonly string _bgiRoot;
    private readonly IGameWindow _game;
    private readonly CancellationToken _ct;
    private readonly SeatVision _vision;
    private readonly SeatTeleport _teleport;
    private SeatTeleportCatalog? _catalog;
    private SeatMapFeatures? _miniMap;
    private WorldPoint? _lastPosition;
    private double _mouseUnitsPerDegree = 2.4;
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
    public Func<string, Task>? Rendezvous { get; set; }
    public Func<CancellationToken, Task>? CollectArtifacts { get; set; }

    internal static bool LootPoint(SeatWaypoint[] nodes, int i) =>
        nodes[i].SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        (i + 1 == nodes.Length || nodes[i + 1].SyncPoint.Length == 0 || nodes[i + 1].Point != nodes[i].Point);
    public Action<string>? SoloProgress { get; set; }

    public async Task RunAsync(string absoluteJsonPath)
    {
        RequireActive();
        var nodes = SeatRoute.Read(absoluteJsonPath, Avatar);
        var rendezvous = Rendezvous;
        if (rendezvous is null && SoloProgress is null && nodes.Any(node => node.SyncPoint.Length > 0))
            throw new InvalidOperationException("此路线需要联机同步回调。");
        var teleportPoints = nodes.Where(node => node.Type == "teleport")
            .ToDictionary(node => node.Id, node => Catalog.Resolve(node.Point, node.Action == "force_tp"));

        try
        {
            int index = 0;
            foreach (var node in nodes)
            {
                _ct.ThrowIfCancellationRequested();
                index++;
                var action = node.Type == "teleport" ? "传送" : node.Type == "orientation" ? "调整朝向" :
                    node.Mode == "fly" ? "飞行" : "移动";
                SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · {action}");
                try
                {
                    if (node.Type == "teleport")
                    {
                        await TeleportAsync(teleportPoints[node.Id], SoloProgress is { } report
                            ? stage => report($"节点 {index}/{nodes.Length} · {stage}") : null);
                        if (rendezvous is not null)
                            await rendezvous($"tp_{node.Id}").WaitAsync(_ct);
                        continue;
                    }

                    if (index < nodes.Length && IsApproachHint(node, nodes[index]))
                        continue; // The next path step steers to and verifies this exact point.
                    if (node.Type == "orientation")
                        await FaceAsync(node.Point);
                    else
                        await MoveAsync(node, index > 1 && IsApproachHint(nodes[index - 2], node));

                    if (rendezvous is not null && node.SyncPoint.Length > 0)
                        await rendezvous(node.SyncPoint).WaitAsync(_ct);

                    if (node.Action == "stop_flying")
                        await LandAsync(node);
                    else if (node.Commands.Count > 0)
                    {
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 执行动作");
                        await ExecuteAsync(node.Commands);
                    }
                    if (CollectArtifacts is { } collect && LootPoint(nodes, index - 1))
                    {
                        SoloProgress?.Invoke($"节点 {index}/{nodes.Length} · 拾取圣遗物");
                        await collect(_ct);
                        if (rendezvous != null) await rendezvous("loot_" + node.SyncPoint[6..]).WaitAsync(_ct);
                    }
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
        await Task.Delay(115, _ct);
        var verified = await ReadPositionAsync();
        if (position.Point.DistanceTo(verified.Point) > 5)
            throw new InvalidOperationException("连续两帧的小地图坐标差异过大。");
        return (verified.Point.X, verified.Point.Y);
    }

    private SeatTeleportCatalog Catalog => _catalog ??= new SeatTeleportCatalog(_bgiRoot);
    private SeatMapFeatures MiniMap => _miniMap ??= new SeatMapFeatures(_bgiRoot, 2048);

    private async Task TeleportAsync(SeatTeleportPoint point, Action<string>? progress = null)
    {
        if (!MiniMap.ContainsFeatures(point.Arrival))
            throw new InvalidDataException("传送落点缺少局部小地图特征。");
        var previous = _lastPosition;
        _lastPosition = null;
        try { await _teleport.SelectAsync(point, progress); }
        finally { _teleport.ReleaseMap(); }
        progress?.Invoke("等待传送落点校验");
        var watch = Stopwatch.StartNew();
        var loadingFrames = 0;
        WorldPoint? accepted = null;
        long nextRecovery = 2000;
        bool revived = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(45))
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = _game.Capture();
            if (!_vision.IsMain(frame))
            {
                if (_vision.Slider(frame) is null)
                    loadingFrames++;
                accepted = null;
            }
            else if (Locate(frame, point.Arrival) is { } estimate && estimate.Point.DistanceTo(point.Arrival) <= 12)
            {
                // A teleport to the current anchor must observe loading to distinguish it from a closed map.
                var changedFromPrevious = previous is { } before && before.DistanceTo(estimate.Point) >= 18;
                if ((loadingFrames >= 2 || changedFromPrevious) && accepted is { } prior && prior.DistanceTo(estimate.Point) <= 4)
                {
                    _lastPosition = estimate.Point;
                    return;
                }
                accepted = estimate.Point;
            }
            else
            {
                accepted = null;
            }
            if (!revived && accepted == null && watch.ElapsedMilliseconds >= nextRecovery)
            {
                nextRecovery = watch.ElapsedMilliseconds + 2000;
                if (Revival.Find(_game, frame) is { } button &&
                    await Revival.TryAsync(_game, button, progress, _ct))
                {
                    revived = true;
                    watch.Restart();
                }
            }
            await Task.Delay(125, _ct);
        }
        throw new TimeoutException($"未确认传送到预期落点 ({point.Arrival.X:F1}, {point.Arrival.Y:F1})。");
    }

    private async Task FaceAsync(WorldPoint target)
    {
        var watch = Stopwatch.StartNew();
        var stable = 0;
        var turn = new CameraTurn();
        int initial = _recoveries;
        while (watch.Elapsed < TimeSpan.FromSeconds(7))
        {
            int before = _recoveries;
            var pose = await ReadPositionAsync(heading: true);
            if (before != _recoveries)
            {
                if (_recoveries - initial > 2) throw new TimeoutException("调整朝向期间多次丢失主界面。");
                watch.Restart();
                stable = 0;
                turn = new CameraTurn();
            }
            if (pose.Point.DistanceTo(target) <= 1.3)
                throw new NavigationFailure("朝向点与当前位置重合");
            var heading = pose.Heading!.Value;
            turn.Observe(heading, ref _mouseUnitsPerDegree);
            var diff = SeatVision.AngleDifference(TargetHeading(pose.Point, target), heading);
            if (Math.Abs(diff) < 7)
            {
                if (++stable >= 2)
                    return;
            }
            else
            {
                stable = 0;
                if (turn.Stalled)
                    throw new NavigationFailure($"镜头未响应，朝向 {heading:F0}°，还需转 {diff:F0}°");
                await RotateAsync(turn, heading, diff);
            }
            await Task.Delay(150, _ct);
        }
        throw new NavigationFailure("镜头多次调整后仍未对准路线");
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

    private async Task MoveAsync(SeatWaypoint node, bool approach)
    {
        var watch = Stopwatch.StartNew();
        var lastProgress = Stopwatch.StartNew();
        var impulse = Stopwatch.StartNew();
        var best = double.PositiveInfinity;
        int recovery = _recoveries, initial = _recoveries;
        var inRange = 0;
        var turn = new CameraTurn();
        bool reportedKeys = false;
        using var movement = new SeatMovement(_game);
        double arrivalRadius = node.Type == "target" || node.Action.Length > 0 ? 2.6 : 3.0;
        while (watch.Elapsed < TimeSpan.FromSeconds(40))
        {
            var pose = await ReadPositionAsync(heading: true, movement, node.Point, arrivalRadius);
            movement.CheckDeadline();
            if (recovery != _recoveries)
            {
                if (_recoveries - initial > 2) throw new TimeoutException("移动期间多次丢失主界面。");
                recovery = _recoveries;
                watch.Restart();
                lastProgress.Restart();
                best = double.PositiveInfinity;
                inRange = 0;
                turn = new CameraTurn();
            }
            var distance = pose.Point.DistanceTo(node.Point);
            if (distance < best - 0.8)
            {
                best = distance;
                lastProgress.Restart();
            }
            else if (lastProgress.Elapsed > TimeSpan.FromSeconds(7))
            {
                throw new NavigationFailure($"移动无进展，距目标 {distance:F1}");
            }

            if (distance <= arrivalRadius)
            {
                movement.Stop();
                if (++inRange >= 2)
                    return;
                await Task.Delay(110, _ct);
                continue;
            }
            inRange = 0;

            var heading = pose.Heading!.Value;
            turn.Observe(heading, ref _mouseUnitsPerDegree);
            var diff = SeatVision.AngleDifference(TargetHeading(pose.Point, node.Point), heading);
            // The short post-teleport approach has no camera-dependent action. For longer
            // paths use directional keys only after repeated, measured non-response.
            bool directional = (approach && distance <= 10 || turn.Stalled) &&
                node.Type == "path" && node.Action is "" or "stop_flying" &&
                node.Commands.Count == 0 && node.SyncPoint.Length == 0 && pose.Motion != SeatMotion.Climbing;
            if (!directional && Math.Abs(diff) > 12)
            {
                if (turn.Stalled)
                    throw new NavigationFailure($"镜头未响应，朝向 {heading:F0}°，还需转 {diff:F0}°");
                if (movement.Forward && distance > 8 && Math.Abs(diff) <= 25 && !turn.NeedsSettle)
                    movement.Hold("W", null, false);
                else
                    movement.Stop();
                await RotateAsync(turn, heading, diff);
                await Task.Delay(150, _ct);
                continue;
            }

            _ct.ThrowIfCancellationRequested();
            var (first, second) = DirectionKeys(directional ? diff : 0);
            if (directional && !reportedKeys)
            {
                SoloProgress?.Invoke($"节点 {node.Id} · {(turn.Stalled ? "镜头未转动" : "短距靠近")} · 按 {first}{second} 移动并核对位置");
                reportedKeys = true;
            }
            bool sprint = !directional && node.Mode == "run" && distance > 13 && pose.Motion == SeatMotion.Normal;
            movement.Hold(first, second, sprint);
            if (node.Mode == "fly")
            {
                if (pose.Motion == SeatMotion.Normal && impulse.ElapsedMilliseconds > 360)
                {
                    _game.Press("SPACE");
                    impulse.Restart();
                }
            }
            else if (node.Mode == "jump" && impulse.ElapsedMilliseconds > 440)
            {
                _game.Press("SPACE");
                impulse.Restart();
            }
            else if (!directional && node.Mode == "dash" && distance > 12 && pose.Motion == SeatMotion.Normal && impulse.ElapsedMilliseconds > 1050)
            {
                await HoldMouseAsync("right", 85);
                impulse.Restart();
            }
            // Keep unchanged keys down during capture and localization. Sample more
            // frequently near the arrival radius to limit overshoot.
            await Task.Delay(distance > 10 ? 110 : 75, _ct);
        }
        throw new TimeoutException($"未确认到达路线坐标 ({node.Point.X:F1}, {node.Point.Y:F1})。");
    }

    private async Task LandAsync(SeatWaypoint node)
    {
        var pose = await ReadPositionAsync();
        if (pose.Motion != SeatMotion.Flying)
            return;
        if (node.LandingDelay > 0)
        {
            _game.Press("SPACE");
            await Task.Delay(node.LandingDelay, _ct);
            _game.Press("SPACE");
            await Task.Delay(300, _ct);
        }
        await HoldMouseAsync("left", 65);
        for (int retry = 0; retry < 25; retry++)
        {
            await Task.Delay(240, _ct);
            pose = await ReadPositionAsync();
            if (pose.Motion != SeatMotion.Flying)
            {
                if (pose.Point.DistanceTo(node.Point) > 4)
                    throw new InvalidOperationException("落地后偏离路线目标。");
                return;
            }
            if (retry < 2)
                await HoldMouseAsync("left", 65);
        }
        throw new TimeoutException("未确认结束飞行。");
    }

    private async Task<Pose> ReadPositionAsync(bool heading = false, SeatMovement? movement = null,
        WorldPoint? destination = null, double radius = 0)
    {
        var expected = _lastPosition ?? throw new InvalidOperationException("当前尚无可验证的传送落点，无法进行局部小地图定位。");
        bool recovered = false;
        bool located = false;
        long? hudMissingSince = null;
        for (int retry = 0; retry < 14; retry++)
        {
            _ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            bool world = frame is not null && _vision.IsMain(frame);
            long now = Environment.TickCount64;
            hudMissingSince = world ? null : hudMissingSince ?? now;
            if (world && Locate(frame!, expected) is { } estimate && estimate.Point.DistanceTo(expected) <= 28)
            {
                _lastPosition = estimate.Point;
                located = true;
                bool needDirection = heading && !(destination is { } end && estimate.Point.DistanceTo(end) <= radius);
                var orientation = needDirection ? SeatVision.CameraHeading(frame!) : null;
                if (!needDirection || orientation.HasValue)
                    return new Pose(estimate.Point, orientation + estimate.MapRotation, _vision.Motion(frame!));
            }
            movement?.Stop();
            movement?.CheckDeadline();
            if (!recovered && hudMissingSince is long missing && now - missing >= 1_000)
            {
                // Never advance the route using the old coordinates. Only a new local match can resume it.
                _game.ReleaseAll();
                await _game.ReturnMainAsync(_ct);
                _recoveries++;
                recovered = true;
                hudMissingSince = null;
                retry = -1;
                continue;
            }
            await Task.Delay(100, _ct);
        }
        throw new NavigationFailure(located ? "已定位，无法识别小地图视野扇形" : "小地图定位失败或坐标跳变");
    }

    private (WorldPoint Point, double MapRotation)? Locate(Mat frame, WorldPoint expected)
    {
        if (_vision.LocateMinimap(MiniMap, frame, expected) is not { } fit)
            return null;
        var center = fit.ToMap(SeatVision.MiniMap.Width / 2.0, SeatVision.MiniMap.Height / 2.0);
        return (SeatMapFeatures.WorldPosition(center, 2048), fit.Rotation);
    }

    private static double TargetHeading(WorldPoint current, WorldPoint target)
        => Math.Atan2(current.Y - target.Y, current.X - target.X) * 180 / Math.PI;

    private sealed class CameraTurn
    {
        private double _before;
        private int _move;
        private int _stalled;
        public bool Stalled => _stalled >= 6;
        public bool NeedsSettle => _stalled is 2 or 4;

        public int Plan(double heading, double difference, double units)
        {
            _before = heading;
            _move = (int)Math.Round(Math.Clamp(difference * units * 0.8, -160, 160));
            return _move;
        }

        public void Observe(double heading, ref double units)
        {
            if (_move == 0) return;
            int move = _move;
            _move = 0;
            double delta = SeatVision.AngleDifference(heading, _before);
            if (Math.Abs(delta) < 2)
            {
                _stalled++;
                return;
            }
            _stalled = 0;
            // Only learn from measurable turns in the requested direction. Ignore wrap
            // ambiguity, small jitter, and implausible sensitivity jumps.
            if (Math.Abs(delta) is >= 5 and < 150 && move / delta is >= 0.5 and <= 16)
                units = 0.35 * units + 0.65 * (move / delta);
        }
    }

    private async Task RotateAsync(CameraTurn turn, double heading, double difference)
    {
        _ct.ThrowIfCancellationRequested();
        _game.Move(turn.Plan(heading, difference, _mouseUnitsPerDegree), 0);
        // A visible HUD can precede camera control at the end of a teleport.
        if (turn.NeedsSettle) await Task.Delay(450, _ct);
    }

    private async Task ExecuteAsync(IReadOnlyList<SeatCommand> commands)
    {
        try
        {
            foreach (var command in commands)
            {
                _ct.ThrowIfCancellationRequested();
                switch (command.Name)
                {
                    case "wait":
                        await Task.Delay(command.A, _ct);
                        if (command.A >= 300 && _lastPosition is { } expected)
                        {
                            using var frame = _game.Capture();
                            if (_vision.IsMain(frame) && Locate(frame, expected) is { } estimate && estimate.Point.DistanceTo(expected) <= 28)
                                _lastPosition = estimate.Point;
                        }
                        break;
                    case "keydown": _game.KeyDown(command.Key); break;
                    case "keyup": _game.KeyUp(command.Key); break;
                    case "keypress": _game.Press(command.Key); break;
                    case "click": await HoldMouseAsync(command.Key, 65); break;
                    case "attack": await HoldMouseAsync("left", Math.Max(20, command.A)); break;
                    case "moveby": _game.Move(command.A, command.B); break;
                    case "hold":
                        _game.KeyDown(command.Key);
                        try { await Task.Delay(command.A, _ct); }
                        finally { _game.KeyUp(command.Key); }
                        break;
                    default: throw new NotSupportedException($"路线动作 {command.Name} 不受支持。");
                }
            }
        }
        finally
        {
            // Some source scripts rely on an implicit release after their final command.
            _game.ReleaseAll();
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
        _teleport.ReleaseMap();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _miniMap?.Dispose();
        _miniMap = null;
        _teleport.Dispose();
        _vision.Dispose();
    }

    private readonly record struct Pose(WorldPoint Point, double? Heading, SeatMotion Motion);
}
