using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    // During a constant acceleration phase, k=(v1-v0)/(v1+v0). For
    // normalized time u, horizontal progress is u*(1-k+k*u).
    internal static double AirRate(Vector3 a, Vector3 b)
    {
        double v0 = double.Hypot(a.X, a.Y), v1 = double.Hypot(b.X, b.Y);
        return v0 + v1 == 0 ? 0 : (v1 - v0) / (v1 + v0);
    }

    internal static double AirDistance(double u, double k) => u * (1 - k + k * u);
    internal static double AirTime(double distance, double k) => distance == 0 ? 0 :
        2 * distance / (1 - k + Math.Sqrt(Math.Max(0, (1 - k) * (1 - k) + 4 * k * distance)));

    // The foot-to-floor separation is quadratic even while braking over
    // a sloping plane. A side entry still goes through the full body sweep.
    internal double? AirTouch(Vector3 from, Vector2 target, double seconds, double initialZSpeed, double gravity,
        double rate = 0)
    {
        RequireFinite(from);
        RequireFinite(new(target, 0));
        ValidateArc(seconds, gravity, rate);
        if (!double.IsFinite(initialZSpeed)) throw new InvalidDataException("空中垂直初速度无效。");
        double earliest = double.PositiveInfinity;
        foreach (var floor in Floors(from, target, float.NegativeInfinity, float.PositiveInfinity))
        {
            double gap = from.Z - floor.Z;
            if (floor.From == 0 && Math.Abs(gap) <= FootError) gap = 0;
            double relative = initialZSpeed - floor.Dz * (1 - rate) / seconds;
            double acceleration = gravity + 2 * floor.Dz * rate / (seconds * seconds);
            double disc = relative * relative + 2 * acceleration * gap;
            if (disc < 0) continue;
            double root = Math.Sqrt(disc);
            double t = relative < 0 ? (2 * gap) / (root - relative)
                : acceleration > 0 ? (relative + root) / acceleration : double.PositiveInfinity;
            if (!(t > 0 && t <= seconds)) continue;
            double progress = AirDistance(t / seconds, rate);
            if (progress >= floor.From && progress <= floor.To)
                earliest = Math.Min(earliest, t);
        }
        return double.IsFinite(earliest) ? earliest : null;
    }

    internal Vector3 AirLanding(Vector3 from, Vector2 target, double t, double z) => ContactVertex(from, target, t, z);

    // The exterior format has no completeness bit. At minimum an air arc
    // needs an unbroken projection of lower sheets. An absent map tile is
    // never evidence of an unobstructed void. This is not a landing test.
    internal void CheckAirCoverage(Vector3 from, Vector3 end, double seconds, double gravity, double rate = 0)
    {
        double covered = 0;
        double Height(double fraction)
        {
            double t = AirTime(fraction, rate);
            return from.Z + (end.Z - (double)from.Z) * t + .5 * gravity * seconds * seconds * t * (1 - t);
        }
        var xy = new Vector2(end.X, end.Y);
        foreach (var floor in ProjectedFaces(from, xy, float.NegativeInfinity, float.PositiveInfinity))
        {
            if (floor.From > covered) break;
            if (floor.To <= covered || floor.At(covered) > Height(covered) + FootError ||
                floor.At(floor.To) > Height(floor.To) + FootError) continue;
            covered = floor.To;
            if (covered >= 1) return;
        }
        throw new NotSupportedException($"空中段缺少下方地图覆盖 {AtXY(from, xy, covered, Height(covered))}。");
    }

    internal bool CanOpenAt(Vector3 foot, float clearance)
    {
        RequireFinite(foot);
        if (!float.IsFinite(clearance) || clearance <= 0)
            throw new InvalidDataException("开翼离地间距无效。");
        // Missing coverage cannot establish an available opening distance.
        var below = ProjectedFaces(foot, new(foot.X, foot.Y), float.NegativeInfinity, foot.Z);
        if (!below.Any(s => s.Z <= foot.Z)) return false;
        // An unwalkable ridge or a wall under either side of the body can
        // deny a deployment even with a deep floor under the centreline.
        try { CheckAir(foot, foot - Vector3.UnitZ * clearance, 0); }
        catch (NavCollisionException) { return false; }
        return true;
    }

    private static void ValidateArc(double seconds, double gravity, double rate)
    {
        if (!(seconds > 0 && seconds <= 90 && gravity >= 0 && gravity <= 100 && Math.Abs(rate) <= 1))
            throw new InvalidDataException("空中轨迹时长或加速度无效。");
    }

    // The saved samples are the XY polyline itself, including the two rounded
    // world-space endpoints. For a ballistic interval the maximum omitted Z
    // above each chord is g*dt²/8. Keep the exact endpoint floats on joins.
    internal static ImmutableArray<Vector3> AirSamples(Vector3 from, Vector3 end, double seconds, double gravity,
        double rate = 0)
    {
        RequireFinite(from);
        RequireFinite(end);
        ValidateArc(seconds, gravity, rate);
        int count = gravity == 0 && rate == 0 ? 1 :
            (int)Math.Ceiling(seconds * Math.Max(250, Math.Sqrt(gravity / .0008)));
        var points = ImmutableArray.CreateBuilder<Vector3>(count + 1);
        points.Add(from);
        var delta = V.Delta(end, from);
        for (int i = 1; i < count; i++)
        {
            double t = (double)i / count;
            double xy = AirDistance(t, rate);
            points.Add(new((float)(from.X + delta.X * xy), (float)(from.Y + delta.Y * xy),
                (float)(from.Z + delta.Z * t + .5 * gravity * seconds * seconds * t * (1 - t))));
        }
        points.Add(end);
        return points.MoveToImmutable();
    }

    internal void CheckArc(Vector3 from, Vector3 end, double seconds, double gravity, double rate = 0,
        Vector3? departure = null)
    {
        var points = AirSamples(from, end, seconds, gravity, rate);
        CheckOutside(from);
        double dt = seconds / (points.Length - 1);
        var move = V.Delta(end, from);
        double horizontal = Math.Abs(rate) * double.Hypot(move.X, move.Y) /
            (4d * (points.Length - 1) * (points.Length - 1));
        double deviation = Math.Max(gravity * dt * dt / 8, horizontal);
        // Only the terrain already inside the enclosing box at a supported
        // endpoint can use the grounded sole. Include neighbouring faces of
        // the same stance on a tessellated slope. Every intervening wall,
        // ceiling and ledge sees the full air box.
        double top = Math.Max(Math.Abs(from.Z), Math.Abs(end.Z)) + gravity * seconds * seconds / 8;
        double rounding = points.Length == 2 ? 0 : (MathF.BitIncrement((float)top) - (float)top) * .5;
        float margin = (float)(deviation + rounding);
        if (margin > 0) margin = MathF.BitIncrement(margin);
        // The endpoint coordinates are exact inputs. Intermediate XY float
        // conversions may be coarser than Z at large world coordinates.
        static double Ulp(float a, float b)
        {
            float high = Math.Max(Math.Abs(a), Math.Abs(b));
            return MathF.BitIncrement(high) - high;
        }
        double xyError = points.Length == 2 ? 0 : .5 * double.Hypot(Ulp(from.X, end.X), Ulp(from.Y, end.Y));
        var disk = new LandingDisk(xyError, 0, 0, 0);
        var extent = MathF.BitIncrement((float)(halfWidth + margin + xyError));
        var radius = new Vector3(extent, extent, margin);
        bool Supported(Vector3 p) => Floors(p, new(p.X, p.Y), (float)(p.Z - FootError), (float)(p.Z + FootError))
            .Any(s => Math.Abs(s.Z - p.Z) <= FootError);
        Vector3 launch = departure ?? from;
        bool takeoff = Supported(launch), landing = Supported(end);
        if (departure != null) CheckGround(launch, launch);
        bool InLandingStance(Vector3 p)
        {
            if (!landing || p.Z < end.Z || p.Z - end.Z > SoleRise ||
                double.Hypot(p.X - end.X, p.Y - end.Y) > LowReach) return false;
            try
            {
                // Prove that a foot can be planted on this very same sheet.
                // No step or edge transition is allowed below the arc.
                var stance = Trace(end, new(p.X, p.Y))[^1];
                return p.Z >= stance.Z && p.Z - stance.Z <= SoleRise;
            }
            catch (Exception e) when (e is NavCollisionException or InvalidDataException or NotSupportedException)
            {
                return false;
            }
        }
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            var fromError = i == 1 ? default : disk;
            var toError = i == points.Length - 1 ? default : disk;
            double first = double.PositiveInfinity;
            Triangle obstacle = default;
            Visit(Vector3.Min(a, b) - radius, Vector3.Max(a, b) + radius + Vector3.UnitZ * height, face =>
            {
                bool AtSole(Vector3 p) => double.IsFinite(Contact(face, p, p, margin, false));
                // While stepping off a lip the trailing foot still overlaps
                // the departure footprint. Include its lower neighbouring
                // facets while the two box footprints overlap, never the
                // remote floor. Require that the whole facet be below the lip.
                // A contact split within the same rising arc does not
                // create a different departure footprint.
                bool leaving = takeoff && (departure == null || b.Z >= a.Z && b.Z >= launch.Z);
                bool rear = leaving && face.High.Z <= launch.Z + FootError &&
                    Math.Abs(b.X - launch.X) <= 2 * halfWidth && Math.Abs(b.Y - launch.Y) <= 2 * halfWidth &&
                    Math.Abs(b.Z - launch.Z) <= SoleRise &&
                    double.IsFinite(Contact(face, launch, launch - Vector3.UnitZ * (float)SoleRise, margin, false));
                bool support = leaving && AtSole(launch) || landing && AtSole(end) || rear;
                double hit = Contact(face, a, b, margin, support, fromError, toError);
                if (!support && double.IsFinite(hit) && b.Z < a.Z && face.High.Z <= end.Z + SoleRise &&
                    InLandingStance(a))
                    hit = Contact(face, a, b, margin, true, fromError, toError);
                if (hit >= first) return;
                first = hit;
                obstacle = face;
            });
            if (double.IsFinite(first))
                throw new NavCollisionException(new(Vector3.Lerp(a, b, (float)first),
                    new(obstacle.A, obstacle.B, obstacle.C)));
            CheckOutsideChord(a,b);
        }
        // Proposed flight can end beyond the wall whose first contact
        // actually terminates it. Never let the proposal hide that contact.
        CheckOutside(end);
    }
}
