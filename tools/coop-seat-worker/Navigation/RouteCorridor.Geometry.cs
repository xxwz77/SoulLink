using System.Buffers;
using static SoulLink.CoopSeat.RouteCorridor;

namespace SoulLink.CoopSeat;

internal sealed partial class CorridorPlan
{
    private readonly AuthoredCurve axis;
    private readonly Cell[] cells;
    private readonly Obstacle[] obstacles;
    internal AuthoredCurve Path { get; }
    internal IReadOnlyList<double> Margins { get; }
    internal bool Detoured { get; }

    internal CorridorPlan(RouteCorridor spec, WorldPoint start, WorldPoint end, AuthoredCurve? curve,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(start.DistanceTo(end)) || start.DistanceTo(end) < 1e-7)
            throw new InvalidDataException("走廊实际起终点无效。");
        var original = curve ?? new AuthoredCurve([start,end]);
        (axis,Widths) = SampleWidths(spec,original,cancellationToken);
        if (spec.Holes.Length != spec.Rules.Length) throw new InvalidDataException("绕行规则与禁行区数量不符。");
        obstacles = spec.Holes.Select((p,i) => new Obstacle(p,spec.Rules[i])).ToArray();

        // Flat caps and bevel joins. Retain the individual convex cells so
        // overlapping parts of a returning curve cannot cancel each other.
        var line = axis.Samples;
        cells = new Cell[2 * line.Count - 3];
        for (int i = 1; i < line.Count; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a = line[i-1];
            var b = line[i];
            var n = LeftNormal(a,b);
            var strip = new Cell(Shift(a,n,-Widths[i-1].Right), Shift(b,n,-Widths[i].Right),
                Shift(b,n,Widths[i].Left), Shift(a,n,Widths[i-1].Left));
            int index = 2*(i-1);
            cells[index] = strip;
            if (index > 0)
            {
                var previous = cells[index-2];
                double turn = Cross(line[i-2], a, b);
                if (turn > 0 && Cross(a,previous.B,strip.A) > Epsilon)
                    cells[index-1] = new(a, previous.B, strip.A, a);
                if (turn < 0 && Cross(a,strip.D,previous.C) > Epsilon)
                    cells[index-1] = new(a, strip.D, previous.C, a);
            }
        }
        // A retry may reduce only automatic margins. An authored clearance
        // remains a hard boundary for planning, smoothing and live motion.
        AuthoredCurve? TryPlan(double automatic)
        {
            bool blocked = false;
            for (int i = 0; i < obstacles.Length; i++)
            {
                var obstacle = obstacles[i];
                obstacle.Margin = obstacle.Rule.Margin ?? automatic;
                obstacle.SideGate = null;
                bool endpoint = obstacle.Blocks(start,start) || obstacle.Blocks(end,end);
                if (endpoint && obstacle.Rule.Margin == null)
                {
                    obstacle.Margin = 0;
                    endpoint = obstacle.Blocks(start,start) || obstacle.Blocks(end,end);
                }
                if (endpoint)
                    throw new InvalidDataException($"走廊起点或终点位于第 {i+1} 个禁行区内、边界上或安全间距不足。");
                double preferred = obstacle.Margin;
                for (int j = 1; j < line.Count; ++j)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!obstacle.Blocks(line[j-1],line[j])) continue;
                    // Preserve an already clear authored centerline when
                    // only the optional planning buffer would displace it.
                    if (obstacle.Rule.Margin == null && obstacle.Margin > 0)
                    {
                        obstacle.Margin = 0;
                        if (!obstacle.Blocks(line[j-1],line[j])) continue;
                    }
                    obstacle.Margin = preferred;
                    if (!obstacle.Rule.Enabled)
                        throw new InvalidDataException($"第 {i+1} 个禁行区与中心线冲突，已关闭自动绕行。");
                    blocked = true;
                    if (obstacle.Rule.Side != "auto") obstacle.SetSide(axis,line[j-1],line[j]);
                    break;
                }
            }
            return blocked ? Detour(original,cancellationToken) : original;
        }
        Path = TryPlan(.35) ?? (obstacles.Any(o => o.Rule.Margin == null) ? TryPlan(0) : null)
            ?? throw new InvalidDataException("走廊受禁行区阻挡，未找到满足方向和安全间距的前向绕行路径。");
        Detoured = Path != original;
        Margins = obstacles.Select(o => o.Margin).ToArray();
    }

    private static WorldPoint Shift(WorldPoint p, WorldPoint n, double offset) =>
        new(p.X+n.X*offset, p.Y+n.Y*offset);

    private static WorldPoint LeftNormal(WorldPoint a, WorldPoint b)
    {
        double length = a.DistanceTo(b);
        return new((a.Y-b.Y)/length, (b.X-a.X)/length);
    }

    internal bool Contains(WorldPoint p) => Allows(p,p);

    internal bool Allows(WorldPoint from, WorldPoint to) =>
        AvoidsHoles(from,to) && Covered(from,to,cells);

    internal bool AllowsForward(WorldPoint from, WorldPoint to)
    {
        if (!Allows(from,to)) return false;
        double s = axis.Project(from).Distance;
        double reach = from.DistanceTo(to)*1.5 + 1;
        return axis.Project(to, Math.Max(0,s-reach), s+reach).Distance > s + Epsilon;
    }

    internal bool AvoidsHoles(WorldPoint from, WorldPoint to)
    {
        if (!double.IsFinite(from.X) || !double.IsFinite(from.Y) ||
            !double.IsFinite(to.X) || !double.IsFinite(to.Y)) return false;
        foreach (var obstacle in obstacles)
            if (obstacle.Blocks(from,to)) return false;
        return true;
    }

    internal string PaceAt(WorldPoint point, double lookAhead = 5)
    {
        string pace = "auto";
        foreach (var o in obstacles)
        {
            if (o.Rule.Pace == "auto" || !o.Near(point,point,Math.Max(0,lookAhead)+o.Margin)) continue;
            if (o.Rule.Pace == "walk") return "walk";
            pace = "noSprint";
        }
        return pace;
    }

    // In addition to exact polygon collision checks, constrain the crossing
    // of one transverse section through a hole with a prescribed bypass side.
    private readonly record struct Gate(WorldPoint Center, WorldPoint Normal, double Limit, bool Left)
    {
        internal bool WrongSide(WorldPoint a, WorldPoint b)
        {
            double x = (a.X-Center.X)*Normal.Y - (a.Y-Center.Y)*Normal.X;
            double y = (b.X-Center.X)*Normal.Y - (b.Y-Center.Y)*Normal.X;
            if (Math.Min(x,y) > Epsilon || Math.Max(x,y) < -Epsilon) return false;
            double u = (a.X-Center.X)*Normal.X + (a.Y-Center.Y)*Normal.Y;
            double v = (b.X-Center.X)*Normal.X + (b.Y-Center.Y)*Normal.Y;
            double offset = Math.Abs(x-y) < Epsilon ? (Left ? Math.Min(u,v) : Math.Max(u,v)) :
                u + (v-u)*Math.Clamp(x/(x-y),0,1);
            return Math.Abs(offset) <= 100+Epsilon && (Left ? offset < Limit : offset > Limit);
        }
    }

    private sealed class Obstacle(WorldPoint[] vertices, CorridorRule rule)
    {
        internal readonly WorldPoint[] Points = vertices;
        internal readonly CorridorRule Rule = rule;
        internal double Margin;
        internal Gate? SideGate;
        private readonly double minX = vertices.Min(p => p.X), maxX = vertices.Max(p => p.X);
        private readonly double minY = vertices.Min(p => p.Y), maxY = vertices.Max(p => p.Y);

        internal bool Near(WorldPoint a, WorldPoint b, double pad) =>
            Math.Min(a.X,b.X) <= maxX+pad && Math.Max(a.X,b.X) >= minX-pad &&
            Math.Min(a.Y,b.Y) <= maxY+pad && Math.Max(a.Y,b.Y) >= minY-pad;

        internal double Clearance(WorldPoint p)
        {
            double nearest = double.PositiveInfinity;
            var a = Points[^1];
            foreach (var b in Points)
            {
                nearest = Math.Min(nearest,Distance(p,a,b));
                a = b;
            }
            return nearest - Margin;
        }

        internal void SetSide(AuthoredCurve axis, WorldPoint from, WorldPoint to)
        {
            var (p,s) = axis.Project(new((minX+maxX)/2,(minY+maxY)/2));
            var a = axis.At(s-.01);
            var b = axis.At(s+.01);
            var normal = a.DistanceTo(b) > 1e-7 ? LeftNormal(a,b) : LeftNormal(from,to);
            bool left = Rule.Side == "left";
            double Offset(WorldPoint q) => (q.X-p.X)*normal.X + (q.Y-p.Y)*normal.Y;
            SideGate = new(p,normal,left ? Points.Max(Offset)+Margin : Points.Min(Offset)-Margin,left);
        }

        internal bool Blocks(WorldPoint a, WorldPoint b)
        {
            if (SideGate?.WrongSide(a,b) == true) return true;
            double margin = Margin;
            if (!Near(a,b,margin+Epsilon)) return false;
            // Edge contact is forbidden, including tangencies. If no edge
            // was hit, the two endpoints must be on the same side.
            bool inside = false;
            var p = Points[^1];
            foreach (var q in Points)
            {
                if (Intersects(a,b,p,q)) return true;
                if (margin > 0 && (Distance(a,p,q) < margin || Distance(b,p,q) < margin ||
                    Distance(p,a,b) < margin || Distance(q,a,b) < margin)) return true;
                if ((p.Y > a.Y) != (q.Y > a.Y) &&
                    a.X < p.X + (a.Y-p.Y)*(q.X-p.X)/(q.Y-p.Y)) inside = !inside;
                p = q;
            }
            return inside;
        }

        private static double Distance(WorldPoint p, WorldPoint a, WorldPoint b)
        {
            double x = b.X-a.X, y = b.Y-a.Y;
            if (x == 0 && y == 0) return p.DistanceTo(a);
            double t = Math.Clamp(((p.X-a.X)*x + (p.Y-a.Y)*y)/(x*x+y*y), 0, 1);
            return p.DistanceTo(new(a.X+t*x, a.Y+t*y));
        }
    }

    // Clip the whole displacement against each convex cell, then merge the
    // covered parameter intervals. Checking endpoints or sampling can miss
    // a very short excursion outside a bend.
    private static bool Covered(WorldPoint a, WorldPoint b, ReadOnlySpan<Cell> region)
    {
        (double,double)[]? buffer = null;
        Span<(double Start, double End)> ranges = region.Length <= 64
            ? stackalloc (double,double)[region.Length]
            : (buffer = ArrayPool<(double,double)>.Shared.Rent(region.Length));
        try
        {
            int count = 0;
            foreach (ref readonly var cell in region)
            {
                if (!cell.Clip(a,b,out var low,out var high)) continue;
                if (low == 0 && high == 1) return true;
                ranges[count++] = (low, high);
            }
            ranges = ranges[..count];
            ranges.Sort();
            double covered = 0;
            foreach (var range in ranges)
            {
                if (range.Start > covered) return false;
                covered = Math.Max(covered, range.End);
                if (covered >= 1) return true;
            }
            return false;
        }
        finally
        {
            if (buffer != null) ArrayPool<(double,double)>.Shared.Return(buffer);
        }
    }

    private readonly record struct Cell(WorldPoint A, WorldPoint B, WorldPoint C, WorldPoint D)
    {
        internal bool Clip(WorldPoint from, WorldPoint to, out double low, out double high)
        {
            low = 0;
            high = 1;
            return A != B && Edge(A,B,from,to,ref low,ref high) && Edge(B,C,from,to,ref low,ref high) &&
                Edge(C,D,from,to,ref low,ref high) && (D == A || Edge(D,A,from,to,ref low,ref high));
        }

        private static bool Edge(WorldPoint a, WorldPoint b, WorldPoint p, WorldPoint q,
            ref double low, ref double high)
        {
            double tolerance = Epsilon * Math.Max(Math.Abs(b.X-a.X),Math.Abs(b.Y-a.Y));
            double start = Cross(a,b,p) + tolerance, end = Cross(a,b,q) + tolerance;
            if (start < 0 && end < 0) return false;
            if (start < 0) low = Math.Max(low, start/(start-end));
            if (end < 0) high = Math.Min(high, start/(start-end));
            return low <= high;
        }
    }
}
