namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Local probes do not certify a collision or altitude. Stay in a short strip
    // inside this leg. Never cache inferred obstacles across floors, rides or users.
    private sealed class LocalPath
    {
        internal readonly record struct Cell(int Along, int Side);
        private const double Step = 1.15;
        private readonly WorldPoint origin;
        private readonly double ux, uy;
        private readonly int hand;
        private readonly HashSet<Cell> walls = [new(1, 0)];
        private static readonly Cell Goal = new(3, 0);

        internal LocalPath(WorldPoint start, WorldPoint target, int side)
        {
            double length = start.DistanceTo(target);
            if (length < Step * 3) throw new ArgumentException(nameof(target));
            origin = start;
            ux = (target.X - start.X) / length;
            uy = (target.Y - start.Y) / length;
            hand = side;
        }

        internal WorldPoint Point(Cell cell) => new(origin.X + Step * (ux * cell.Along - uy * cell.Side),
            origin.Y + Step * (uy * cell.Along + ux * cell.Side));

        internal Cell Nearest(WorldPoint p)
        {
            double x = p.X - origin.X, y = p.Y - origin.Y;
            return new((int)Math.Round((x * ux + y * uy) / Step), (int)Math.Round((y * ux - x * uy) / Step));
        }

        internal void Block(Cell cell) => walls.Add(cell);

        // A* with four neighbours prevents diagonal corner cutting. Only return the
        // next step: a probe can slide, overshoot or encounter another obstruction.
        internal Cell? Next(Cell start, bool forwardOnly = false)
        {
            if (start == Goal || !Inside(start)) return null;
            var open = new PriorityQueue<Cell, int>();
            var costs = new Dictionary<Cell, int> { [start] = 0 };
            var first = new Dictionary<Cell, Cell>();
            open.Enqueue(start, 0);
            while (open.TryDequeue(out var at, out _))
            {
                if (at == Goal) return first[at];
                Visit(new(at.Along + 1, at.Side));
                Visit(new(at.Along, at.Side + hand));
                Visit(new(at.Along, at.Side - hand));
                if (!forwardOnly) Visit(new(at.Along - 1, at.Side));

                void Visit(Cell cell)
                {
                    if (!Inside(cell) || walls.Contains(cell)) return;
                    int score = costs[at] + 10 + Math.Abs(cell.Side) + (cell.Side * hand < 0 ? 1 : 0);
                    if (costs.TryGetValue(cell, out var known) && known <= score) return;
                    costs[cell] = score;
                    first[cell] = at == start ? cell : first[at];
                    open.Enqueue(cell, score + 10 * (3 - cell.Along + Math.Abs(cell.Side)));
                }
            }
            return null;
        }

        private static bool Inside(Cell cell) => cell.Along is >= -1 and <= 3 && Math.Abs(cell.Side) <= 2;
    }

    // A still frame alone is not an obstacle. Require uninterrupted ground input,
    // consecutive real fixes and no appreciable translation.
    private sealed class GroundStall
    {
        private WorldPoint origin;
        private long first, last;
        private int attempts;
        private string held = "";
        internal int Observe(Pose pose, string keys, long now, bool contact = false)
        {
            if (pose.WaitMs != 0 || pose.Motion != SeatMotion.Normal || pose.Arrow == null || keys == "stop")
            {
                held = "";
                return 0;
            }
            if (keys != held || now <= last || now - last > 600 || origin.DistanceTo(pose.Point) > 1.1)
            {
                first = now;
                origin = pose.Point;
                held = keys;
            }
            last = now;
            if (now - first < (contact ? 1200 : 2400) || attempts >= 2) return 0;
            held = "";
            return ++attempts;
        }
    }

    private sealed class BlockedSteps
    {
        private int count, heldMs;
        private WorldPoint first;
        internal bool Observe(WorldPoint from, WorldPoint to, int held)
        {
            if (count == 0) first = from;
            if (held <= 0 || from.DistanceTo(to) > .20 || first.DistanceTo(to) > .30 ||
                first.DistanceTo(from) > .30)
            {
                heldMs = count = 0;
                return false;
            }
            heldMs += held;
            if (++count < 3 || heldMs < 240) return false;
            heldMs = count = 0;
            return true;
        }
    }

    // Shared by continuous steering and stop/recheck pulses. The budget belongs
    // to this command, not to the current controller instance or rejoin attempt.
    private int _groundReleases;
    private async Task<bool> ReleaseGroundContactAsync(GroundTrack track, SeatMovement movement, Pose blocked)
    {
        if (_groundReleases >= 2 || !track.CanRelease(blocked) || _liftPickup != null ||
            _confirmedMapLayer is not string layer || !SameMeasuredFloor(layer)) return false;
        var line = track.Segment;
        movement.Stop();
        _game.ReleaseAll();
        _bearing.Reset();
        track.ResetSamples();
        try
        {
            var pose = await StablePotFixAsync(line.End, movement, layer);
            if (!SameMeasuredFloor(layer) || !track.CanRelease(pose) ||
                pose.Point.DistanceTo(blocked.Point) > .35) return true;
            if (_groundReleases++ == 0)
            {
                await CenterAsync(pose.Arrow);
                await Task.Delay(315, _ct);
                var start = await StablePotFixAsync(line.End, movement, layer);
                if (!SameMeasuredFloor(layer) || !track.CanRelease(start) ||
                    start.Point.DistanceTo(pose.Point) > .35 ||
                    Math.Abs(SeatVision.AngleDifference(start.Arrow!.Value, pose.Arrow!.Value)) > 12) return true;
                var chord = track.RejoinChord(start.Point, start.Arrow.Value);
                var keys = DirectionKeys(chord);
                var aim = ProjectMotion(start.Point, start.Arrow.Value + chord, 2);
                if (line.Along(aim) <= line.Along(start.Point) ||
                    line.Offset(aim) > Math.Max(RouteCourse.SoftHalfWidth, line.Offset(start.Point))) return false;
                Diagnostic?.Invoke("route-release-jump");
                SoloProgress?.Invoke("确认地面受阻，沿当前路段起跳脱困");
                _ct.ThrowIfCancellationRequested();
                movement.Hold(keys.First, keys.Second, false);
                try
                {
                    await Task.Delay(95, _ct);
                    _ct.ThrowIfCancellationRequested();
                    _game.Press("SPACE");
                    await Task.Delay(275, _ct);
                }
                finally { movement.Stop(); }
                await Task.Delay(550, _ct);
                var landed = await StablePotFixAsync(line.End, movement, layer);
                if (!SameMeasuredFloor(layer) || !track.CanRelease(landed) ||
                    landed.Point.DistanceTo(start.Point) > .5) return true;
                pose = landed;
                _groundReleases++;
            }
            Diagnostic?.Invoke("route-release-side");
            await TryLocalPathAsync(track, movement, pose, 1, null, layer);
            return true;
        }
        finally { movement.Stop(); _bearing.Reset(); groundPace.ForgetSpeed(); }
    }

    private async Task<bool> TryLocalPathAsync(GroundTrack track, SeatMovement movement, Pose blocked, int attempt, SceneReading? sight,
        string? releaseLayer = null)
    {
        var line = track.Segment;
        bool release = releaseLayer != null;
        bool Inside(Pose fix) => release ? track.CanRelease(fix) && SameMeasuredFloor(releaseLayer!) : track.BackOnLine(fix.Point);
        if (blocked.WaitMs != 0 || blocked.Motion != SeatMotion.Normal || !Inside(blocked) ||
            blocked.Point.DistanceTo(line.End) < 6 || blocked.Arrow == null) return false;
        double speed = groundPace.Recent(Environment.TickCount64);
        movement.Stop();
        try
        {
            if (attempt == 1 && sight is { PassageVisible: true })
            {
                // A closed door on a continuous minimap corridor is not a
                // blocked cell. Give the current leg one measured retry.
                await Task.Delay(240, _ct);
                Diagnostic?.Invoke("local-passage-recheck");
                return true;
            }
            await Task.Delay(120, _ct);
            var pose = await ReadPositionAsync(false, movement, line.End);
            if (!track.Settled(blocked, pose) || !Inside(pose)) return true;
            var axis = pose.Arrow!.Value;
            double relative = SeatVision.AngleDifference(TargetHeading(pose.Point, line.End), axis);
            int hand = (relative > 0 ? 1 : -1) * (attempt == 1 ? 1 : -1);
            if (attempt == 1 && sight?.Current(pose.Point, axis, Environment.TickCount64) == true)
                hand = sight.Action switch { Passage.Left => -1, Passage.Right => 1, _ => hand };
            var plan = new LocalPath(pose.Point, line.End, hand);
            SoloProgress?.Invoke("确认地面受阻，短距离绕行并重新核对路线");
            Diagnostic?.Invoke("local-path");
            await CenterAsync(axis);
            if (release)
            {
                await Task.Delay(315, _ct);
                var fresh = await StablePotFixAsync(line.End, movement, releaseLayer);
                if (!Inside(fresh) || pose.Point.DistanceTo(fresh.Point) > .35 ||
                    Math.Abs(SeatVision.AngleDifference(fresh.Arrow!.Value, axis)) > 12) return true;
                pose = fresh;
            }
            double limit = release ? Math.Max(2.85, line.Offset(pose.Point) + .35) : 2.85;
            int stalled = 0;
            for (int i = 0; i < 10; ++i)
            {
                var cell = plan.Nearest(pose.Point);
                if (plan.Next(cell, release) is not { } step) break;
                var aim = plan.Point(step);
                if (!track.WithinReach(aim) || line.Offset(aim) > limit ||
                    release && line.Along(aim) < line.Along(pose.Point) - .15) { plan.Block(step); continue; }
                var keys = DirectionKeys(SeatVision.AngleDifference(TargetHeading(pose.Point, aim), axis));
                double remaining = pose.Point.DistanceTo(aim);
                int ms = GroundTrack.Pulse(remaining, speed > 0 ? speed : 7);
                _ct.ThrowIfCancellationRequested();
                movement.Hold(keys.First, keys.Second, false);
                try { await Task.Delay(ms, _ct); }
                finally { movement.Stop(); }
                await Task.Delay(135, _ct);
                var next = await ReadPositionAsync(false, movement, line.End);
                double advanced = next.Point.DistanceTo(pose.Point);
                if (next.WaitMs != 0 || next.Motion != SeatMotion.Normal || next.Arrow == null ||
                    advanced > 2.4 || !track.WithinReach(next.Point) || line.Offset(next.Point) > limit ||
                    release && !SameMeasuredFloor(releaseLayer!)) break;
                if (remaining - next.Point.DistanceTo(aim) < .22)
                {
                    if (++stalled >= 2) { plan.Block(step); stalled = 0; }
                }
                else
                {
                    stalled = 0;
                    speed = 1000 * advanced / ms;
                }
                pose = next;
                if (plan.Nearest(pose.Point).Along >= 2 && track.BackOnLine(pose.Point)) break;
            }
            return true;
        }
        finally { movement.Stop(); _bearing.Reset(); track.ResetSamples(); }
    }

    private static void VerifyLocalPaths()
    {
        var plan = new LocalPath(new(20, -2), new(20, -22), 1);
        var start = new LocalPath.Cell(0, 0);
        if (plan.Next(start) != new LocalPath.Cell(0, 1)) throw new InvalidDataException("绕障未避开正面阻挡");
        plan.Block(new(0, 1));
        if (plan.Next(start) != new LocalPath.Cell(0, -1)) throw new InvalidDataException("单侧受阻后未重新规划");
        var cell = start;
        for (int i = 0; i < 12 && plan.Next(cell) is { } step; ++i)
        {
            if (Math.Abs(step.Along - cell.Along) + Math.Abs(step.Side - cell.Side) != 1 ||
                plan.Nearest(plan.Point(step)) != step || step == new LocalPath.Cell(1, 0))
                throw new InvalidDataException("局部路径跨越阻挡或投影错误");
            cell = step;
        }
        if (cell != new LocalPath.Cell(3, 0)) throw new InvalidDataException("绕行后未回到路线");
        plan.Block(new(0, -1));
        plan.Block(new(-1, 0));
        if (plan.Next(start) != null) throw new InvalidDataException("封闭区域不应继续探路");
        var stall = new GroundStall();
        var fixedPose = new Pose(new(0, 0), 0, SeatMotion.Normal, 0);
        for (int i = 0; i < 20; ++i)
            if (stall.Observe(fixedPose with { WaitMs = i % 4 == 0 ? 50 : 0 }, "W", i * 400) != 0)
                throw new InvalidDataException("定位中断误判为受阻");
        int attempts = 0;
        for (int i = 20; i < 50; ++i)
            if (stall.Observe(fixedPose, "W", i * 400) != 0) attempts++;
        if (attempts != 2) throw new InvalidDataException("绕行次数未受限");
        Console.WriteLine("Local ground paths: projection, alternate side, closed cell and lost fixes passed.");
    }
}
