using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    // The caller proves the ballistic prefix and identifies the first face
    // on the unmodified arc. Only a raised foot can plant on this edge:
    // require a real, exposed high tread at the approached wall and keep the
    // other end of the transfer inside the same reference step envelope.
    internal ImmutableArray<Vector3> JumpStep(Vector3 approach, Vector2 target,
        Vector3 velocity, NavFace face)
    {
        RequireFinite(approach);
        RequireFinite(new(target, 0));
        RequireFinite(velocity);
        var origin = new Vector2(approach.X, approach.Y);
        var delta = target - origin;
        var speed = new Vector2(velocity.X, velocity.Y);
        double distance = delta.Length();
        if (!(distance > 0 && velocity.Z > 0 && Vector2.Dot(delta, speed) > 0) ||
            Math.Abs((double)delta.X * speed.Y - (double)delta.Y * speed.X) > .001 * speed.Length())
            throw new NotSupportedException("没有沿原方向向上踏入的动量。");
        CheckAir(approach, approach, 0);
        var barrier = new Triangle(face.A, face.B, face.C);
        var width = new Vector3((float)LowReach);
        bool present = false;
        Visit(approach - width, approach + width + Vector3.UnitZ * height,
            f => present |= f.A == face.A && f.B == face.B && f.C == face.C);
        if (!present) throw new InvalidDataException("跳跃入口缺少实际接触面。");

        double limit = Math.Min(distance, LowReach + HighReach);
        var end = AtXY(approach, target, limit / distance, approach.Z);
        var xy = new Vector2(end.X, end.Y);
        double length = double.Hypot((double)end.X - approach.X, (double)end.Y - approach.Y);
        foreach (var tread in Floors(approach, xy, approach.Z, approach.Z + (float)StepLimit))
        {
            double edge = tread.From, rise = tread.At(edge) - approach.Z;
            if (edge <= 0 || edge * length > LowReach || rise <= FootError || rise > StepLimit) continue;
            double advance = Math.Min((tread.To - edge) / 2, (HighReach - .001) / length);
            var toe = ContactVertex(approach, xy, edge + advance, tread.At(edge + advance));
            var lip = StepLip(approach, end, edge, approach.Z, tread.At(edge));
            if (toe.Z <= approach.Z || toe.Z - approach.Z > StepLimit || toe == lip ||
                !double.IsFinite(Contact(barrier, approach, approach with { X = lip.X, Y = lip.Y }, 0, false)) ||
                !double.IsFinite(Contact(barrier, lip, lip, FootError, false))) continue;
            // The high edge must be incident on the contacted wall/plate.
            // Test its exact XYZ against the edge of that triangle, so
            // a separate railing cannot authorize a step.
            double x = approach.X + ((double)xy.X - approach.X) * edge;
            double y = approach.Y + ((double)xy.Y - approach.Y) * edge;
            bool Incident(Vector3 a, Vector3 b)
            {
                double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
                double square = dx * dx + dy * dy;
                if (square == 0) return false;
                double u = Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / square, 0, 1);
                return double.Hypot(a.X + dx * u - x, a.Y + dy * u - y) <= JoinError &&
                    Math.Abs(a.Z + ((double)b.Z - a.Z) * u - tread.At(edge)) <= JoinError;
            }
            bool HasLip(Triangle f) => Incident(f.A, f.B) || Incident(f.B, f.C) || Incident(f.C, f.A);
            bool Front(Triangle f)
            {
                var n = Normal(f);
                return n.Z >= 0 && double.Hypot(n.X, n.Y) > n.Z * maxGrade &&
                    n.X * delta.X + n.Y * delta.Y < 0 && HasLip(f);
            }
            if (!Front(barrier))
            {
                // The box may touch the upper edge of the landing surface
                // first. Require a matching directed front face at that
                // exact point; an isolated plate or a backside cannot latch.
                if (!HasLip(barrier) || barrier != tread.Source) continue;
                bool front = false;
                var pad = new Vector3(.002f);
                Visit(lip - pad, lip + pad, f => front |= Front(f));
                if (!front) continue;
            }
            CheckAirCoverage(approach, lip, 1, 0);
            CheckGround(toe, toe);
            Sweep(approach, lip, 0, grounded: true);
            Sweep(lip, toe, 0, grounded: true);
            return [approach, lip, toe];
        }
        throw new NotSupportedException("跳跃碰撞处没有与接触面相接、可向上踏入的台沿。");
    }

    internal void CheckJumpStep(ImmutableArray<Vector3> points, Vector2 target, Vector3 velocity, NavFace face)
    {
        if (points.IsDefaultOrEmpty || points.Length != 3 ||
            !JumpStep(points[0], target, velocity, face).AsSpan().SequenceEqual(points.AsSpan()))
            throw new InvalidDataException("空中踏步与碰撞处实际台沿不符。");
    }
}
