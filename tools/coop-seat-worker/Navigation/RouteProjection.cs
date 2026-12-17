using OpenCvSharp;
using Mark = SoulLink.CoopSeat.GameWindow.NavigationOverlay.Mark;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal GameWindow.NavigationOverlay? Overlay { get; private set; }
    private RouteProjection? _routeMap;

    // Per-controller state. The compiled map and overlay keep their original geometry.
    private sealed class CurveProgress
    {
        private (WorldPoint Point, double Along)? anchor;
        public (WorldPoint Foot, double Distance) Locate(AuthoredCurve curve, WorldPoint p)
        {
            if (anchor is not { } last) return curve.Project(p);
            double reach = last.Point.DistanceTo(p) * 1.5 + 1;
            return curve.Project(p, Math.Max(0, last.Along - reach), last.Along + reach);
        }

        public void Observe(RouteSegment line, WorldPoint p)
        {
            anchor ??= (line.Start, 0);
            var (foot, along) = line.Locate(p);
            if (foot.DistanceTo(p) <= line.Tolerance) anchor = (p, along);
        }
    }

    private readonly record struct RouteSegment(WorldPoint Start, WorldPoint End, double Tolerance, AuthoredCurve? Curve = null)
    {
        public CorridorPlan? Corridor { get; init; }
        public CurveProgress? Progress { get; init; }
        public double Length => Curve?.Length ?? Start.DistanceTo(End);
        public (WorldPoint Foot, double Distance) Locate(WorldPoint p)
        {
            if (Curve != null) return Progress?.Locate(Curve, p) ?? Curve.Project(p);
            var foot = RouteProjection.Foot(p, Start, End);
            return (foot, Start.DistanceTo(foot));
        }
        public WorldPoint Project(WorldPoint p) => Locate(p).Foot;
        public double Along(WorldPoint p) => Locate(p).Distance;
        public double Heading(double along)
        {
            if (Curve == null) return TargetHeading(Start, End);
            return TargetHeading(Curve.At(along - .5), Curve.At(along + .5));
        }
        // For a curve the endpoint can be nearby even with an entire loop ahead.
        public double Remaining(WorldPoint p) => Curve == null ? p.DistanceTo(End) :
            Math.Max(Length - Along(p), p.DistanceTo(End));
        public double Offset(WorldPoint p) => p.DistanceTo(Project(p));
        public WorldPoint Ahead(WorldPoint p, double lookahead)
        {
            if (Curve != null) return Curve.At(Along(p) + lookahead);
            var foot = Project(p);
            double left = foot.DistanceTo(End);
            if (left <= lookahead) return End;
            return new(foot.X + (End.X-foot.X)*lookahead/left,foot.Y + (End.Y-foot.Y)*lookahead/left);
        }
    }

    private sealed class LineReturnWatch
    {
        internal const int RetryMs = 5000;
        private RouteSegment? segment;
        private long? outsideSince;
        private long last;
        public void Reset() => outsideSince = null;

        // Do not charge a lost camera, a strategy or a different corner to
        // the previous segment. Only continuous confirmed drift counts.
        public bool Expired(RouteSegment line, WorldPoint here, long now)
        {
            if (segment != line || now-last > 1500) Reset();
            segment = line;
            last = now;
            if (line.Offset(here) <= line.Tolerance) { Reset(); return false; }
            outsideSince ??= now;
            return now-outsideSince.Value >= RetryMs;
        }
    }

    // This segment is replaced on every teleport, including checkpoint replays.
    private sealed class RouteProjection
    {
        private readonly List<(int Index, WorldPoint Point, GameWindow.NavigationOverlay.Mark Mark)> _line = [];
        private readonly Queue<WorldPoint> _trail = new();
        private int _cursor;
        private long _lastPaint;
        private int _progressIndex = -1;
        private WorldPoint? _passed;

        internal WorldPoint? Passed => _progressIndex == _cursor ? _passed : null;
        private void ConfirmProgress(WorldPoint here)
        {
            if (ActiveSegment is not { } segment || segment.Offset(here) > segment.Tolerance) return;
            var foot = segment.Project(here);
            if (Passed is { } previous && segment.Along(previous) >= segment.Along(foot)) return;
            _progressIndex = _cursor;
            _passed = foot;
        }

        internal void ConfirmArrival(int index)
        {
            if (_cursor >= _line.Count || _line[_cursor].Index != index) return;
            _progressIndex = _cursor;
            _passed = _line[_cursor].Point;
        }
        private readonly Dictionary<WorldPoint,SoulRoute.Vertex> _paces = [];
        public string? Pace(WorldPoint goal, double distance) =>
            _paces.TryGetValue(goal,out var v) ? v.MotionAt(distance) : null;
        public SoulRoute.Landing? LandingAt(int id,WorldPoint goal) =>
            _paces.TryGetValue(goal,out var v) && v.StepId==id ? v.Plunge : null;
        public bool Guided(WorldPoint goal) =>
            _paces.TryGetValue(goal,out var v) && v.Steering == "guided";
        public bool HoldSprint(WorldPoint goal) =>
            _paces.TryGetValue(goal,out var v) && v.SprintMode == "hold";
        public bool Straight(WorldPoint goal) =>
            _paces.TryGetValue(goal,out var v) && (v.Steering == "straight" || v.Steering == null && HasGround(goal));
        private readonly WorldPoint _origin;
        private readonly Dictionary<int, AuthoredCurve> _curves = [];
        private readonly Dictionary<WorldPoint, WorldPoint[]> _ground = [];
        private readonly Dictionary<WorldPoint, SoulRoute.Corridor> _limits = [];
        public RouteProjection(SeatWaypoint[] nodes, int first, bool descending, WorldPoint? arrival = null, bool reviewed = true, SoulRoute.Leg? plan = null, NavigationMap? navigationMap = null)
        {
            _origin = arrival ?? nodes[first-1].Point;
            if (plan != null)
            {
                var indices = nodes.Select((n,i)=>(n.Id,Ordinal:i+1)).ToDictionary(x=>x.Id,x=>x.Ordinal);
                foreach (var v in plan.Line)
                {
                    _line.Add((indices[v.StepId],v.At,Enum.Parse<Mark>(v.Marker,true)));
                    _paces[v.At] = v;
                }
                foreach (var c in plan.Corridors)
                {
                    var path = c.Path.ToArray();
                    if (path[0] == nodes[first-1].Point) path[0] = _origin;
                    _ground.Add(path[^1],path);
                    _limits.Add(path[^1],c);
                }
                return;
            }
            for (int j = first; j < nodes.Length && nodes[j].Type != "teleport"; j++)
            {
                var n = nodes[j];
                if (n.Type == "orientation" || descending && j is 1 or 2 or 3) continue;
                void Via(WorldPoint point, bool strategy = false) =>
                    _line.Add((j+1,point,strategy ? Mark.Strategy : Mark.None));
                if (!reviewed)
                {
                    var marker = LootArrival(nodes,j) ? Mark.Pickup :
                        n.Mode is "jump" or "climb" or "fly" || n.Action != "" ? Mark.Strategy : Mark.None;
                    var segment = navigationMap?.Segment(j);
                    if (segment?.Curve is { } curve) _curves[_line.Count] = curve;
                    var target = segment?.End ?? n.Point;
                    _line.Add((j+1,target,marker));
                    continue;
                }
                if (j > first && n.Mode is "dash" or "walk" &&
                    PotLane.Find(n.Id,nodes[j-1].Point,n.Point) is { } lane)
                    foreach (var guide in lane.OpenRoad().Guides().Skip(1).SkipLast(1)) Via(guide);
                if (n.Point == WestApproach)
                {
                    _ground[WestApproach] = [_origin,WestApproach];
                }
                if (j == first && n.Point.DistanceTo(new(2744.16,9477.71)) < .12 &&
                    n.Mode == "dash" && Transit(n))
                {
                    Via(EastLampPass);
                    _ground[n.Point] = [_origin,EastLampPass,n.Point];
                }
                if (nodes.Length == 35 && n.Id is 13 or 27 or 34 ||
                    nodes.Length == 16 && n.Id is 2 or 3)
                    _ground[n.Point] = [nodes[j-1].Point,n.Point];
                if (j > first && n.Id == 9 && n.Point.DistanceTo(new(3048.73,9374.48)) < .1)
                    _ground[n.Point] = [nodes[j-1].Point,n.Point];
                if (j > first && n.Point.DistanceTo(new(2470.21,9279.65)) < .12 &&
                    Transit(n)) _ground[n.Point] = [nodes[j-1].Point,n.Point];
                if (j > first && nodes[j-1].Point == WestFace) Via(WestAisle);
                if (LootArrival(nodes,j))
                {
                    if (j == 30 && nodes[28].Point == RackPlatform)
                    {
                        Via(RackAisle,true);
                        _ground[n.Point] = [RackAisle,n.Point];
                    }
                    if (n.Id == 16 && n.Point.DistanceTo(new(3028.24,9377.12)) < .1)
                        Via(SnowBypass,true);
                    _line.Add((j+1, n.Point, Mark.Pickup));
                    continue;
                }
                if (nodes.Length == 35 && j == 5 && nodes[6].Point == DoorCenter)
                {
                    Via(GateGround);
                    _ground[GateGround] = [nodes[j-1].Point,GateGround];
                    Via(DoorFoot,true);
                    _ground[DoorFoot] = [GateGround,DoorFoot];
                    continue;
                }
                if (n.Point == DoorCenter) Via(DoorLanding);
                if (n.Point == EastStairEntry) Via(StairOpening);
                if (n.Point == EastStairTurn && n.Point.DistanceTo(EastStairEntry) < 1) continue;
                if (j > first && IsNarrowDoor(nodes[j-1],n)) Via(SnowDoor,true);
                if (n.Point == RackPlatform) { Via(RackCrate,true); Via(RackSafeCenter); continue; }
                if (j > first && n.Point == nodes[j-1].Point && n.SyncPoint.Length > 0) continue;
                var kind = n.Mode is "jump" or "climb" || n.Action == "stop_flying" ||
                    n.Commands.Count > 0 || n.Point == SnowLaunch || n.Point == RackRunUp ||
                    n.Point == WestApproach || n.Point == RoofDeck || n.Point == IceBend ||
                    n.Point == EastStairEntry ? Mark.Strategy : Mark.None;
                _line.Add((j+1,n.Point,kind));
            }
            for (int j = 1; j+1 < _line.Count; j++)
            {
                var current = _line[j];
                if (current.Mark == Mark.None && Turn(_line[j-1].Point,current.Point,_line[j+1].Point))
                    _line[j] = (current.Index,current.Point,Mark.Turn);
            }
            if (_line.Count > 0 && _line[^1].Mark != Mark.Pickup)
            {
                var end = _line[^1];
                _line[^1] = (end.Index,end.Point,Mark.Finish);
            }
        }

        internal SoulRoute.Leg Export(SeatWaypoint[] nodes,int teleport,bool reviewed)
        {
            var line = new List<SoulRoute.Vertex>();
            var from = nodes[teleport].Point;
            foreach (var (index,to,marker) in _line)
            {
                var node = nodes[index-1];
                bool approach = marker is Mark.Pickup or Mark.Finish or Mark.Strategy;
                bool narrow = to == WestAisle || to == StairOpening || to == SnowDoor || to == RackCrate || to == RackSafeCenter || to == RackAisle ||
                    to == SnowBypass || to == RackRunUp || to == WestFace || to == EastStairTurn;
                bool longStraight = node.Mode is "dash" or "run" && from.DistanceTo(node.Point) > 18 &&
                    to != EastStairEntry && node.Point != RoofDeck &&
                    node.Point != WestApproach && !(nodes.Length == 35 && node.Id is 3 or 18 or 21 or 26);
                // Keep the pillar approach slow. A straight leading to the gate
                // can accelerate after the actual movement direction agrees.
                bool easy = reviewed && nodes.Length == 35 && node.Id == 34;
                bool pulse = reviewed && teleport == 0 && nodes.Length == 16 && node.Id is 2 or 3;
                bool clear = to == GateGround || to == SnowLaunch || to == WestApproach || pulse;
                bool sprint = !easy && !narrow && (clear || longStraight || to == DoorFoot || to == DoorLanding ||
                    to == DoorCenter || to == EastLampPass || to.DistanceTo(new(2665.95,9440.75)) < .1 ||
                    to.DistanceTo(new(2663.04,9442.36)) < .1);
                double brake = to == DoorFoot ? 6 : to == DoorLanding || to == EastLampPass ? 0 :
                    to == DoorCenter ? 5 : to != node.Point && !clear ? 0 :
                    to == SnowLaunch ? 14 : to == WestApproach ? 10 : pulse ? 17.5 :
                    node.Id == 27 ? 11 : node.Id == 9 && to.X > 3000 ? 12 : 8;
                bool straight = reviewed && (_ground.ContainsKey(to) || to==DoorCenter || to==DoorLanding ||
                    to==EastLampPass || to.DistanceTo(new(2665.95,9440.75)) < .1 ||
                    to.DistanceTo(new(2663.04,9442.36)) < .1 ||
                    nodes.Length==11 && node.Id==5);
                line.Add(new(node.Id,to,marker.ToString().ToLowerInvariant(),
                    narrow ? "precise" : sprint ? "sprint" : "run",sprint ? brake : 0,
                    !narrow && approach && (!sprint || brake >= 4) ? 4 : 0) {
                        Steering = straight ? "straight" : marker == Mark.Strategy ? "strategy" : "guided",
                        SprintMode = sprint ? "tap" : null,
                        Plunge = reviewed && to==SnowGlideAim && node.Action=="stop_flying" ? SnowLanding : null
                    });
                if (to == node.Point || to == DoorFoot) from = to;
            }
            return new(nodes[teleport].Id,line.ToArray(),
                _ground.Values.Select(path=>new SoulRoute.Corridor(path,1.6,5.5,9)).ToArray());
        }

        public static bool Turn(WorldPoint a, WorldPoint b, WorldPoint c) =>
            a.DistanceTo(b) >= 1 && b.DistanceTo(c) >= 1 &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(a,b),TargetHeading(b,c))) >= 22;

        public IEnumerable<WorldPoint> Pickups => _line.Where(p => p.Mark == Mark.Pickup).Select(p => p.Point);
        public bool Has(Mark mark) => _line.Any(p => p.Mark == mark);

        // Both steering and the overlay measure against the immutable route.
        // A new position fix must never move the start of the segment.
        public RouteSegment? ActiveSegment
        {
            get
            {
                if (_cursor >= _line.Count) return null;
                var end = _line[_cursor].Point;
                var start = _cursor == 0 ? _origin : _line[_cursor-1].Point;
                return new(start,end,_limits.GetValueOrDefault(end)?.Tolerance ?? 1.6, _curves.GetValueOrDefault(_cursor));
            }
        }

        public void Advance(int index)
        {
            while (_cursor < _line.Count && _line[_cursor].Index < index) ++_cursor;
        }

        public static Point Project(WorldPoint here, WorldPoint other, double scale, double rotation)
        {
            var (sin, cos) = Math.SinCos(rotation * Math.PI / 180);
            double x = (here.X - other.X) / scale, y = (here.Y - other.Y) / scale;
            var center = SeatVision.MiniMapCenter;
            return new(center.X + (int)Math.Round(x*cos + y*sin),center.Y + (int)Math.Round(y*cos - x*sin));
        }

        public void Observe(GameWindow.NavigationOverlay? overlay, WorldPoint here, double scale, double rotation)
        {
            if (_trail.Count == 0 || _trail.Last().DistanceTo(here) >= .55) _trail.Enqueue(here);
            if (_trail.Count > 48) _trail.Dequeue();
            while (_cursor+1 < _line.Count && _line[_cursor].Index == _line[_cursor+1].Index &&
                   _line[_cursor].Mark is not (Mark.Finish or Mark.Pickup))
            {
                var a = _line[_cursor].Point; var b = _line[_cursor+1].Point;
                if (here.DistanceTo(a) > 2.4 && here.DistanceTo(b) >= here.DistanceTo(a)) break;
                ++_cursor;
            }
            ConfirmProgress(here);
            Paint(overlay, here, scale, rotation);
        }

        internal Point[] ProjectRoute(WorldPoint here, double scale, double rotation)
        {
            var plan = new Point[_line.Count + 1 + _curves.Count * 31];
            plan[0] = Project(here, _origin, scale, rotation);
            int index = 1;
            for (int i = 0; i < _line.Count; ++i)
            {
                if (_curves.TryGetValue(i, out var curve))
                    for (int k = 1; k < 32; k++)
                        plan[index++] = Project(here, curve.At(k * curve.Length / 32), scale, rotation);
                plan[index++] = Project(here, _line[i].Point, scale, rotation);
            }
            return plan;
        }

        // Projection is display-only. A terrain estimate must never move
        // the route cursor or append to the measured trail.
        internal void Paint(GameWindow.NavigationOverlay? overlay, WorldPoint here, double scale, double rotation,
            bool estimate = false)
        {
            if (overlay == null || Environment.TickCount64 - _lastPaint < 145) return;
            Point Pixel(WorldPoint p) => Project(here,p,scale,rotation);
            _lastPaint = Environment.TickCount64;
            // Split only the display at the last confirmed progress.
            // No map vertex moves. Future overlapping legs remain visible.
            var plan = ProjectRoute(here, scale, rotation);
            WorldPoint start = Passed ?? ActiveSegment?.Start ?? _origin;
            int completed = _cursor + 1 + 31 * _curves.Keys.Count(i => i < _cursor);
            var done = plan.Take(completed).ToList();
            if (Passed is { } progress && _curves.TryGetValue(_cursor, out var active))
            {
                double length = active.Project(progress).Distance;
                for (int k = 1; k < 32; k++) done.Add(Pixel(active.At(k * length / 32)));
            }
            if (Passed is { } passed) done.Add(Pixel(passed));
            var line = new List<Point> { Pixel(start) };
            var targets = new List<(Point,Mark)>();
            var colors = new List<string>();
            for (int j = _cursor; j < _line.Count; ++j)
            {
                var end = _line[j].Point;
                double d = start.DistanceTo(end);
                if (_curves.TryGetValue(j, out var curve))
                {
                    double from = j == _cursor ? curve.Project(start).Distance : 0;
                    for (int k = 1; k < 32; k++)
                    {
                        line.Add(Pixel(curve.At(from + k * (curve.Length - from) / 32)));
                        colors.Add("run");
                    }
                    colors.Add("run");
                }
                else if (d > .01 && _paces.TryGetValue(end,out var v))
                {
                    double remaining = d;
                    void Split(double radius)
                    {
                        if (radius <= 0 || radius >= remaining) return;
                        colors.Add(v.AtDistance(remaining));
                        line.Add(Pixel(new(end.X+(start.X-end.X)*radius/d,end.Y+(start.Y-end.Y)*radius/d)));
                        remaining = radius;
                    }
                    Split(v.RunAt);
                    Split(v.PreciseAt);
                    colors.Add(v.AtDistance(remaining));
                }
                else colors.Add("run");
                line.Add(Pixel(end));
                if (_line[j].Mark != Mark.None) targets.Add((line[^1],_line[j].Mark));
                start = end;
                // A return leg can lie directly on top of the incoming line.
                if (_line[j].Mark == Mark.Pickup && j > _cursor) break;
            }
            overlay.Draw(line.ToArray(), _trail.Select(Pixel).ToArray(), targets.ToArray(), colors.ToArray(),
                plan, done.ToArray(), estimate);
        }

        // Do not chase isolated noisy fixes. Use the confirmed arrow and
        // displacement, and correct only a substantial drift on open ground.
        public bool HasGround(WorldPoint goal) => _ground.ContainsKey(goal);
        public WorldPoint? Guide(WorldPoint here, WorldPoint last, double heading, WorldPoint goal) =>
            _ground.TryGetValue(goal,out var path) ? Aim(here,last,heading,path,_limits.GetValueOrDefault(goal)) : null;

        internal static WorldPoint Foot(WorldPoint here, WorldPoint a, WorldPoint b)
        {
            double dx = b.X-a.X, dy = b.Y-a.Y;
            if (dx*dx+dy*dy < .0001) return b;
            double k = Math.Clamp(((here.X-a.X)*dx+(here.Y-a.Y)*dy)/(dx*dx+dy*dy),0,1);
            return new(a.X+dx*k,a.Y+dy*k);
        }
        public static WorldPoint? Aim(WorldPoint here, WorldPoint last, double heading, WorldPoint[] path, SoulRoute.Corridor? bounds = null)
        {
            WorldPoint goal = path[^1];
            if (last.DistanceTo(here) < 1.5 || Math.Abs(SeatVision.AngleDifference(
                TargetHeading(last,here),heading)) > 24 || here.DistanceTo(goal) < (bounds?.Ahead ?? 9)) return null;
            double best = double.MaxValue;
            WorldPoint nearest = default;
            int next = 0;
            for (int j = 1; j < path.Length; ++j)
            {
                var p = Foot(here,path[j-1],path[j]);
                double d = p.DistanceTo(here);
                if (d < best) { best = d; nearest = p; next = j; }
            }
            if (best < (bounds?.Tolerance ?? 1.6) || best > (bounds?.Limit ?? 5.5)) return null;
            double remaining = bounds?.Ahead ?? 9;
            for (; next < path.Length; ++next)
            {
                var b = path[next];
                double d = nearest.DistanceTo(b);
                if (d >= remaining)
                    return new(nearest.X+(b.X-nearest.X)*remaining/d,nearest.Y+(b.Y-nearest.Y)*remaining/d);
                remaining -= d;
                nearest = b;
            }
            return goal;
        }
    }
}
