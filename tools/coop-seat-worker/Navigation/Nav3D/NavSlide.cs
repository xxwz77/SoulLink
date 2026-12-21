using System.Numerics;
using static SoulLink.CoopSeat.NavCompiler;

namespace SoulLink.CoopSeat;

// The same forward input can produce tangential motion at a glancing wall.
// Only a witnessed side contact may constrain the velocity. There is no
// left/right choice, search around a wall or grant of permission to jump.
internal static class NavSlide
{
    private const string Assumption = "贴边按圆形身体与立面接触试算，实际摩擦和松脱时机待核实。";

    internal static NavLeg[] Build(NavSurface map, SeatWaypoint node, Vector3 start, Vector2 goal,
        NavCollisionException impact)
    {
        if (!NavApproach.Plain(node)) throw impact;
        try
        {
            var knots = map.SlideKnots(start, goal, impact.Hit);
            List<NavLeg> legs = [];
            var foot = start;
            foreach (var end in knots)
            {
                var step = NavGround.Build(map, node.Id, foot, end);
                legs.AddRange(step);
                foot = legs[^1].Points[^1];
            }
            legs[0] = legs[0] with { Slide = impact.Hit, Uncertainty = legs[0].Uncertainty ?? Assumption };
            Check(map, node, start, goal, [.. legs]);
            return [.. legs];
        }
        catch (Exception e) when (IsBreak(e) && e != impact)
        {
            // A failed slide hypothesis must not replace the original first
            // obstruction with a speculative later contact.
            throw impact;
        }
    }

    internal static void Check(NavSurface map, SeatWaypoint node, Vector3 start, Vector2 goal, NavLeg[] legs)
    {
        if (!NavApproach.Plain(node) || legs.Length == 0 || legs[0].Slide is not { } hit ||
            legs[0].Uncertainty != (legs[0].Motion == NavMotion.Step ? NavGround.StepWarning : Assumption) ||
            legs.Skip(1).Any(l => l.Slide != null) || legs.Any(l => l.Motion is not (NavMotion.Ground or NavMotion.Step)))
            throw new InvalidDataException("贴边缺少原始接触、动作或支撑记录。");

        // Independently establish the *first* obstruction on the unmodified
        // chord. A fabricated obstacle cannot introduce a steering waypoint.
        bool witnessed = false;
        try { NavGround.Build(map, node.Id, start, goal); }
        catch (NavCollisionException collision) { witnessed = collision.Hit == hit; }
        if (!witnessed) throw new InvalidDataException("原动作没有对应的首次侧撞。");

        int i = 0;
        var foot = start;
        foreach (var knot in map.SlideKnots(start, goal, hit))
        {
            int begin = i;
            while (i < legs.Length && Horizontal(legs[i++].Points[^1]) != knot) { }
            if (i == begin) throw new InvalidDataException("贴边动作缺少接触点。");
            NavFall.Check(map, node.Id, foot, knot, node.Mode, legs[begin..i]);
            foot = legs[i - 1].Points[^1];
        }
        if (i != legs.Length) throw new InvalidDataException("贴边已经脱离却仍在改变方向。");
    }
}

internal sealed partial class NavSurface
{
    internal List<Vector2> SlideKnots(Vector3 from, Vector2 goal, NavCollision hit)
    {
        static NotSupportedException Stop() => new("未证实能靠原有前进输入沿接触面滑过。");
        var (a, b, c) = hit.Face;
        var n = Vector3.Cross(b - a, c - a);
        var normal = Horizontal(n);
        if (normal == default || Math.Abs(n.Z) > 1e-6 * normal.Length()) throw Stop();
        normal = Vector2.Normalize(normal);
        var start = Horizontal(from);
        var drive = Vector2.Normalize(goal - start);
        if (Vector2.Dot(normal, drive) > 0) normal = -normal;
        Vector2 tangent = new(-normal.Y, normal.X);
        if (Vector2.Dot(tangent, drive) < 0) tangent = -tangent;
        // The component along the wall must dominate. A head-on input
        // cannot climb around the end of a wall or choose either side.
        float along = Vector2.Dot(tangent, drive);
        if (along < MathF.Sqrt(.5f)) throw Stop();
        Vector2 contact = Horizontal(hit.FootAtContact);
        var wall = new[] { Horizontal(a), Horizontal(b), Horizontal(c) };
        var corner = wall.MaxBy(q => Vector2.Dot(tangent, q - contact));
        float before = Vector2.Dot(tangent, corner - contact);
        float radius = Vector2.Dot(normal, contact - corner);
        // Resolve float storage only. The collision volume is never shrunk.
        float skin = Math.Max(.0001f, 2 * Math.Max(MathF.Abs(MathF.BitIncrement(contact.X) - contact.X),
            MathF.Abs(MathF.BitIncrement(contact.Y) - contact.Y)));
        if (Math.Abs(radius - halfWidth) > skin || before <= 0 ||
            !wall.Any(q => Vector2.Dot(tangent, q - contact) <= 0)) throw Stop();
        float r = halfWidth + skin;
        float closing = -Vector2.Dot(normal, drive);
        if (closing <= 0) throw Stop();
        var entry = contact - drive * ((r - radius) / closing);
        var beyond = goal - corner;
        float x = Vector2.Dot(beyond, normal), y = Vector2.Dot(beyond, tangent);
        if (y <= r || x >= r || Vector2.Dot(entry - start, drive) <= 0) throw Stop();
        double release = Math.Atan2(y, x) - Math.Acos(r / double.Hypot(x, y));
        if (!(release > 0 && release < Math.PI / 2)) throw Stop();

        // Circumscribed tangents stay outside the rounded contact. The
        // release ray is tangent to the corner and aims at the original goal.
        List<Vector2> knots = [entry];
        int arcs = (int)Math.Ceiling(release / .1);
        for (int j = 0; j < arcs; j++)
        {
            double half = release / (2 * arcs), angle = (2 * j + 1) * half;
            var direction = normal * (float)Math.Cos(angle) + tangent * (float)Math.Sin(angle);
            var p = corner + direction * (float)(r / Math.Cos(half));
            var offset = p - start;
            if (Math.Abs(offset.X * drive.Y - offset.Y * drive.X) > halfWidth ||
                Vector2.Dot(p - knots[^1], drive) <= 0 || Vector2.Dot(goal - p, drive) <= 0) throw Stop();
            knots.Add(p);
        }
        knots.Add(goal);
        return knots;
    }
}
