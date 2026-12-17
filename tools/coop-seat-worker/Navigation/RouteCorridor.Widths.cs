namespace SoulLink.CoopSeat;

internal readonly record struct CorridorSection(double T, double Left, double Right);

internal sealed partial class CorridorPlan
{
    internal IReadOnlyList<WorldPoint> AxisSamples => axis.Samples;
    internal IReadOnlyList<CorridorSection> Widths { get; }

    // Keep all original bends and both sides' control stations. Interpolate
    // each side independently: adding a left handle cannot move a right edge.
    private static (AuthoredCurve Axis, CorridorSection[] Sections) SampleWidths(
        RouteCorridor spec, AuthoredCurve original, CancellationToken ct)
    {
        var samples = original.Samples;
        if (spec.Widths.Length == 0)
        {
            var fixedWidths = new CorridorSection[samples.Count];
            double at = 0;
            for (int i = 0; i < samples.Count; ++i)
            {
                if (i > 0) at += samples[i-1].DistanceTo(samples[i]);
                fixedWidths[i] = new(at/original.Length,spec.Left,spec.Right);
            }
            return (original,fixedWidths);
        }
        var distances = new SortedDictionary<double,WorldPoint>();
        double along = 0;
        for (int i = 0; i < samples.Count; ++i)
        {
            if (i > 0) along += samples[i-1].DistanceTo(samples[i]);
            distances.Add(along,samples[i]);
        }
        var left = Profile(spec.Left, k => k.Left);
        var right = Profile(spec.Right, k => k.Right);
        var sections = new List<CorridorSection>(distances.Count);
        var points = new List<WorldPoint>(distances.Count);
        int l = 1, r = 1;
        foreach (var (s,p) in distances)
        {
            ct.ThrowIfCancellationRequested();
            double t = s/original.Length;
            double a = At(left,ref l,t), b = At(right,ref r,t);
            // A vanishingly short cell has no reliable normal. Keep the
            // narrowest widths when two stations coincide numerically.
            if (points.Count > 0 && p.DistanceTo(points[^1]) < 1e-7)
            {
                var last = sections[^1];
                sections[^1] = new(points.Count == 1 ? 0 : t,Math.Min(a,last.Left),Math.Min(b,last.Right));
                if (points.Count != 1) points[^1] = p;
                continue;
            }
            points.Add(p);
            sections.Add(new(t,a,b));
        }
        return (new AuthoredCurve(points.ToArray()),sections.ToArray());

        List<(double T,double Width)> Profile(double basis, Func<CorridorWidth,double?> pick)
        {
            var knots = new List<(double T,double Width)> { (0,basis) };
            foreach (var control in spec.Widths)
            {
                if (pick(control) is not double width) continue;
                if (control.T == 0) knots[0] = (0,width);
                else knots.Add((control.T,width));
            }
            if (knots[^1].T < 1) knots.Add((1,basis));
            for (int i = 1; i < knots.Count; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var a = knots[i-1];
                var b = knots[i];
                // For smoothstep max |f''| is 6. This bounds linear edge
                // interpolation error by 0.015 world units between samples.
                int count = 4*Math.Max(1,(int)Math.Ceiling(Math.Sqrt(50*Math.Abs(b.Width-a.Width))/4));
                if (a.Width == b.Width) count = 1;
                for (int j = 1; j <= count; j++)
                {
                    double t = j == count ? b.T : a.T + (b.T-a.T)*j/count;
                    double s = original.Length*t;
                    if (!distances.ContainsKey(s)) distances.Add(s,original.At(s));
                }
            }
            return knots;
        }
        static double At(List<(double T,double Width)> knots, ref int i, double t)
        {
            while (i+1 < knots.Count && t > knots[i].T) ++i;
            var a = knots[i-1];
            var b = knots[i];
            double u = Math.Clamp((t-a.T)/(b.T-a.T),0,1);
            return a.Width + (b.Width-a.Width)*u*u*(3-2*u);
        }
    }
}
