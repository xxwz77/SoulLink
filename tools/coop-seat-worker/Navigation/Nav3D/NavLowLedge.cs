using System.Numerics;
using static SoulLink.CoopSeat.NavCompiler;

namespace SoulLink.CoopSeat;

// A forward input into a low, facing rim can trigger a pull-up without
// another space press. Before changing contact, require a repeatable body
// hit, an incident front and tread, and a reachable lip on the same chord.
// This is an uncalibrated response, never a new waypoint or steering input.
internal static partial class NavLowLedge
{
    private const string Profile = "forward-rim-v1";
    private const string Warning = "按持续前进触发低沿翻越试算，抓附条件、体力和时长待实测。";
    private const float Skin = .012f;
    private const float PullSpeed = 1.5f;
    private const float Capacity = 240;
    internal static bool IsPull(NavLeg leg) => leg.Climb?.Profile is Profile or RidgeProfile;

    internal static NavLeg[] Build(NavSurface map, SeatWaypoint node, Vector3 from, Vector2 goal,
        NavCollisionException first)
    {
        List<NavLeg> path = [];
        var collision = first;
        float budget = Capacity;
        while (true)
        {
            var dir = Vector2.Normalize(goal - Horizontal(from));
            var xy = Horizontal(collision.Hit.FootAtContact) - dir * Skin;
            if (Vector2.Dot(xy - Horizontal(from), dir) <= 0) throw first;
            var approach = NavGround.Build(map, node.Id, from, xy);
            var foot = approach[^1].Points[^1];
            var (pull, fall) = Transfer(map, node, foot, goal, collision.Hit, budget);
            budget -= pull.Climb!.StaminaCost;
            if (budget < 0) throw first;
            path.AddRange(approach);
            path.Add(pull);
            if (fall != null) path.Add(fall);
            from = path[^1].Points[^1];
            try
            {
                path.AddRange(NavGround.Build(map, node.Id, from, goal));
                return [.. path];
            }
            catch (NavCollisionException next) { collision = next; }
        }
    }

    private static (NavLeg Pull, NavLeg? Fall) Transfer(NavSurface map, SeatWaypoint node,
        Vector3 stance, Vector2 goal, NavCollision hit, float budget)
    {
        try { return (Pull(map, node.Id, stance, goal, hit), null); }
        catch (Exception e) when (IsBreak(e)) { return CrossRidge(map, node, stance, goal, hit, budget); }
    }

    private static NavLeg Pull(NavSurface map, int id, Vector3 stance, Vector2 goal, NavCollision hit)
    {
        static InvalidDataException Reject() => new("未证明可沿原前进方向取得低沿并站稳。");
        var start = Horizontal(stance);
        var dir = Vector2.Normalize(goal - start);
        if (!map.GripEntry(stance, dir, hit.Face)) throw Reject();
        var section = map.GripSection(stance, goal);
        float Depth(Vector3 p) => Vector2.Dot(Horizontal(p) - start, dir);
        foreach (var face in section.Where(s => s.StaticGrip).OrderBy(s => Depth(s.High)))
        {
            var lip = face.High;
            float d = Depth(lip);
            // The original controller detaches from a glancing wall (42°).
            // Never allow a side brush or a more distant unrelated slab.
            if (d <= 0 || d > map.GripReach || lip.Z <= stance.Z || lip.Z > stance.Z + map.GripHeight ||
                face.FrontPadding > map.GripRadius / MathF.Cos(42 * MathF.PI / 180) ||
                !map.GripEntry(stance, dir, face.Face) ||
                d + map.LedgeDepth >= Vector2.Distance(start, goal)) continue;
            var top = section.Find(s => s.Support && (s.High == lip || s.Low == lip) &&
                Math.Max(Depth(s.High), Depth(s.Low)) > d);
            if (!top.Support) continue;
            var stand = map.GripLanding(lip, Horizontal(lip) + dir * map.LedgeDepth, top, face.Face);
            float z = map.GripCrest(stance, lip, stand) + Skin;
            var up = stance with { Z = z };
            var over = stand with { Z = z };
            map.GripSweep(stance, up, true);
            map.GripSweep(up, over, false);
            map.GripSweep(over, stand, true);
            int ms = (int)Math.Ceiling(1000 * (z - stance.Z + Vector3.Distance(up, over) + z - stand.Z) / (double)PullSpeed);
            return new(id, NavMotion.Vault, [stance, up, over, stand])
            {
                DurationMs = ms, Uncertainty = Warning,
                Climb = new([lip, lip, lip, lip], [face.Face], lip, ms / 100f, Profile)
            };
        }
        throw Reject();
    }

    internal static void Check(NavSurface map, SeatWaypoint node, Vector3 start, Vector2 goal, NavLeg[] legs)
    {
        if (!NavApproach.Plain(node))
            throw new InvalidDataException("低沿不允许更改原移动模式。");
        int first = 0;
        float budget = Capacity;
        for (int i = 0; i < legs.Length; i++)
        {
            var leg = legs[i];
            if (!IsPull(leg))
            {
                if (leg.Motion is not (NavMotion.Ground or NavMotion.Step))
                    throw new InvalidDataException("低沿前后缺少地面支撑。");
                continue;
            }
            if (i == first || i == legs.Length-1) throw new InvalidDataException("低沿缺少接近或落脚后的移动。");
            NavCollision? hit = null;
            try { NavGround.Build(map, node.Id, start, goal); }
            catch (NavCollisionException e) { hit = e.Hit; }
            if (hit == null) throw new InvalidDataException("缺少原方向的首次接触。");
            var xy = Horizontal(hit.FootAtContact) - Vector2.Normalize(goal - Horizontal(start)) * Skin;
            NavFall.Check(map, node.Id, start, xy, node.Mode, legs[first..i]);
            var (expected, fall) = Transfer(map, node, legs[i-1].Points[^1], goal, hit, budget);
            var grip = leg.Climb!;
            if ((leg with { Points = expected.Points, Climb = expected.Climb }) != expected ||
                !leg.Points.SequenceEqual(expected.Points) ||
                (grip with { Hands = expected.Climb!.Hands, Walls = expected.Climb.Walls }) != expected.Climb ||
                !grip.Hands.SequenceEqual(expected.Climb.Hands) || !grip.Walls.SequenceEqual(expected.Climb.Walls) ||
                (budget -= grip.StaminaCost) < 0)
                throw new InvalidDataException("低沿的握点、足迹、时序或体力不符。");
            if (fall != null)
            {
                if (++i >= legs.Length || (legs[i] with { Points = fall.Points }) != fall ||
                    !legs[i].Points.SequenceEqual(fall.Points))
                    throw new InvalidDataException("越脊松手后的速度、落点或轨迹不符。");
            }
            start = legs[i].Points[^1];
            first = i + 1;
        }
        NavFall.Check(map, node.Id, start, goal, node.Mode, legs[first..]);
    }
}
