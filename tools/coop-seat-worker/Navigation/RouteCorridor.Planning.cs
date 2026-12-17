using static SoulLink.CoopSeat.RouteCorridor;

namespace SoulLink.CoopSeat;

internal sealed partial class CorridorPlan
{
    private sealed record Candidate(WorldPoint At, double Offset, double Progress, double Cost, Candidate? Previous);

    // A directed graph of cross sections, in authored order. A transition
    // must advance along this particular span, even on a tight return bend.
    // The search is deliberately conservative: an unproven route stops here.
    private AuthoredCurve? Detour(AuthoredCurve original, CancellationToken ct)
    {
        var line = original.Samples;
        List<Candidate> previous = [new(line[0], 0, 0, 0, null)];
        double along = 0;
        int endIndex = 0;
        for (int i = 1; i < line.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var a = line[i-1];
            var b = line[i];
            var normal = LeftNormal(a,b);
            var tangent = new WorldPoint(normal.Y,-normal.X);
            double length = a.DistanceTo(b);
            double before = i > 1 ? along - line[i-2].DistanceTo(a) : 0;
            double after = along + length + (i+1 < line.Count ? b.DistanceTo(line[i+1]) : 0);
            var stations = new SortedSet<double> { length };
            var extra = new List<double>();
            int beginIndex = endIndex;
            double maxLeft = Widths[beginIndex].Left, maxRight = Widths[beginIndex].Right;
            void Station(double s)
            {
                double gap = line.Count == 2 ? 1e-6 : Math.Min(.3, .2*length);
                if (s > gap && s < length-gap) stations.Add(s);
            }
            // Width sampling must not force the planner to take a separate
            // lateral step immediately before or after a bend.
            while (endIndex+1 < Widths.Count && Widths[endIndex].T*original.Length < along+length-1e-8)
            {
                var section = Widths[++endIndex];
                maxLeft = Math.Max(maxLeft,section.Left);
                maxRight = Math.Max(maxRight,section.Right);
                Station(section.T*original.Length-along);
            }
            if (endIndex <= beginIndex) return null;

            // Add longitudinal and lateral candidates at obstacle extents.
            // This also finds thin obstructions on very long straight spans
            // without requiring a fine raster for the entire route.
            foreach (var obstacle in obstacles)
            {
                double margin = obstacle.Margin;
                if (!obstacle.Near(a,b,Math.Max(maxLeft,maxRight)+margin)) continue;
                double near = double.PositiveInfinity, far = double.NegativeInfinity;
                double right = double.PositiveInfinity, left = double.NegativeInfinity;
                foreach (var p in obstacle.Points)
                {
                    double s = (p.X-a.X)*tangent.X + (p.Y-a.Y)*tangent.Y;
                    double e = (p.X-a.X)*normal.X + (p.Y-a.Y)*normal.Y;
                    near = Math.Min(near,s);
                    far = Math.Max(far,s);
                    right = Math.Min(right,e);
                    left = Math.Max(left,e);
                }
                if (far < -margin || near > length+margin || right > maxLeft+margin || left < -maxRight-margin)
                    continue;
                double pad = margin + .001;
                double lead = Math.Clamp(Math.Min(Math.Abs(left),Math.Abs(right))*2+5,5,24);
                Station(near - pad - lead);
                Station(near - pad - lead*.4);
                Station(near - pad);
                Station((near+far)/2);
                Station(far + pad);
                Station(far + pad + lead*.4);
                Station(far + pad + lead);
                if (left + pad < maxLeft) extra.Add(left + pad);
                if (right - pad > -maxRight) extra.Add(right - pad);
            }

            // An edge can use this span and either adjacent bevel, never a
            // distant branch that happens to pass near it in world space.
            int widthIndex = beginIndex+1;
            int priorIndex = widthIndex;
            foreach (double s in stations)
            {
                ct.ThrowIfCancellationRequested();
                bool vertex = s == length;
                double t = (along+s)/original.Length;
                while (widthIndex < endIndex && Widths[widthIndex].T < t) ++widthIndex;
                int first = Math.Max(0,2*priorIndex-4);
                var region = cells.AsSpan(first,Math.Min(cells.Length,2*widthIndex+1)-first);
                priorIndex = widthIndex;
                var nearWidth = Widths[widthIndex-1];
                var farWidth = Widths[widthIndex];
                double u = Math.Clamp((t-nearWidth.T)/(farWidth.T-nearWidth.T),0,1);
                double left = nearWidth.Left+(farWidth.Left-nearWidth.Left)*u;
                double right = nearWidth.Right+(farWidth.Right-nearWidth.Right)*u;
                var offsets = new SortedSet<double> { 0 };
                foreach (double fraction in new[] { .25, .5, .75, .95, 1 })
                {
                    offsets.Add(left*fraction);
                    offsets.Add(-right*fraction);
                }
                foreach (double offset in extra)
                    if (offset >= -right && offset <= left) offsets.Add(offset);
                var center = vertex ? b : Shift(a,tangent,s);
                var lateral = normal;
                if (vertex && i+1 < line.Count)
                {
                    var outgoing = LeftNormal(b,line[i+1]);
                    lateral = new((normal.X+outgoing.X)/2,(normal.Y+outgoing.Y)/2);
                }
                List<Candidate> next = [];
                foreach (double e in offsets)
                {
                    ct.ThrowIfCancellationRequested();
                    if (e != 0 && vertex && i == line.Count-1) continue;
                    var target = Shift(center,lateral,e);
                    if (!AvoidsHoles(target,target)) continue;
                    double clearance = Math.Min(left-e,right+e);
                    foreach (var o in obstacles)
                        if (o.Near(target,target,o.Margin+1))
                            clearance = Math.Min(clearance,o.Clearance(target));
                    double proximity = Math.Max(0,1-clearance);
                    // On the inside of a bend, lateral offsets on consecutive
                    // cross sections may project to the axis in reverse order.
                    double progress = original.Project(target, Math.Max(0,before), after).Distance;
                    Candidate? best = null;
                    double minimum = double.PositiveInfinity;
                    foreach (var source in previous)
                    {
                        double advance = (target.X-source.At.X)*tangent.X + (target.Y-source.At.Y)*tangent.Y;
                        if (advance <= 1e-7 || progress <= source.Progress + Epsilon) continue;
                        double lengthCost = source.At.DistanceTo(target);
                        double turn = 0;
                        if (source.Previous is { At: var prior })
                        {
                            double dot = (source.At.X-prior.X)*(target.X-source.At.X) +
                                (source.At.Y-prior.Y)*(target.Y-source.At.Y);
                            turn = 1 - Math.Clamp(dot/(source.At.DistanceTo(prior)*lengthCost),-1,1);
                        }
                        double cost = source.Cost + lengthCost + 1.5*turn +
                            advance*(.04*(Math.Abs(e)+Math.Abs(source.Offset)) + .16*proximity*proximity);
                        if (cost >= minimum || !AvoidsHoles(source.At,target) ||
                            !Covered(source.At,target,region)) continue;
                        minimum = cost;
                        best = source;
                    }
                    if (best != null) next.Add(new(target,e,progress,minimum,best));
                }
                if (next.Count == 0) return null;
                previous = next;
            }
            along += length;
        }
        var path = new List<WorldPoint>();
        for (Candidate? step = previous[0]; step != null; step = step.Previous) path.Add(step.At);
        path.Reverse();
        return Smooth(path,ct);
    }

    // Round a corner only if every chord of the new polyline is safe.
    // Keeping trims below half a span leaves adjacent corners independent.
    private AuthoredCurve Smooth(List<WorldPoint> points, CancellationToken ct)
    {
        static WorldPoint Mix(WorldPoint a, WorldPoint b, double t) =>
            new(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t);
        var rounded = new List<WorldPoint> { points[0] };
        for (int i = 1; i+1 < points.Count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var a = points[i-1];
            var b = points[i];
            var c = points[i+1];
            double incoming = a.DistanceTo(b), outgoing = b.DistanceTo(c);
            double trim = Math.Min(2, .42*Math.Min(incoming,outgoing));
            if (trim < .03 || Math.Abs(Cross(a,b,c)) < .04*incoming*outgoing)
            {
                rounded.Add(b);
                continue;
            }
            var p = Mix(b,a,trim/incoming);
            var q = Mix(b,c,trim/outgoing);
            if (!AllowsForward(rounded[^1],p) || !AllowsForward(q,c))
            {
                rounded.Add(b);
                continue;
            }
            int saved = rounded.Count;
            rounded.Add(p);
            for (int j = 1; j <= 6; ++j)
            {
                double t = j/6d;
                var next = Mix(Mix(p,b,t),Mix(b,q,t),t);
                if (!AllowsForward(rounded[^1],next))
                {
                    rounded.RemoveRange(saved,rounded.Count-saved);
                    rounded.Add(b);
                    break;
                }
                rounded.Add(next);
            }
        }
        rounded.Add(points[^1]);
        return new AuthoredCurve(rounded.ToArray());
    }
}
