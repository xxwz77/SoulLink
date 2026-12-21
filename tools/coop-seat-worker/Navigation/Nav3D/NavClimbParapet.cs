using System.Numerics;
using Grip = SoulLink.CoopSeat.NavSurface.GripSpan;

namespace SoulLink.CoopSeat;

internal static partial class NavClimb
{
    private readonly record struct Parapet(Grip Front, Grip Back, Vector3 Exit);

    // Ordinary pull-ups require a clear landing. A parapet immediately
    // behind the lip can instead split the action at a real stance between
    // the two faces. The second vault needs two rims and a supported exit.
    private static (Vector3 Stand, Parapet? Rail) Landing(NavSurface map, Vector3 lip,
        Vector2 dir, List<Grip> section, NavFace wall)
    {
        var adjoining = section.Find(s => s.Support && (s.Low == lip || s.High == lip));
        try { return (map.GripLanding(lip, XY(lip) + dir * map.LedgeDepth, adjoining, wall), null); }
        catch (NotSupportedException)
        {
            // A rail top can support a centred stance even when a full
            // forward stride runs off its far side. Require support over
            // the entire footprint in both directions, with the same side
            // margins as the normal landing and no gap under either foot.
            var depth = map.GripRadius;
            map.GripLanding(lip, XY(lip) + dir * depth, adjoining, wall);
            return (map.GripLanding(lip, XY(lip) + dir * (depth * .5f), adjoining, wall), null);
        }
        catch (NavCollisionException obstruction)
        {
            float Depth(Vector3 p) => Vector2.Dot(XY(p) - XY(lip), dir);
            var front = section.Where(s => s.MayGrip && Depth(s.High) > 0 &&
                s.High.Z > lip.Z && s.High.Z - lip.Z <= map.GripHeight &&
                XY(s.High) == XY(s.Low) && Depth(s.High) - s.Clearance < map.LedgeDepth)
                .OrderBy(s => Depth(s.High)).ThenByDescending(s => s.High.Z).FirstOrDefault();
            if (!front.MayGrip || Depth(front.High) <= front.Clearance + Skin) throw;
            var near = XY(front.High) - dir * (front.Clearance + Skin);
            var stand = map.GripLanding(lip, near, adjoining, front.Face);
            var back = section.Where(s => s.Back && s.High.Z == front.High.Z &&
                Depth(s.High) > Depth(front.High) && XY(s.High) == XY(s.Low))
                .OrderBy(s => Depth(s.High)).FirstOrDefault();
            if (!back.Back || Vector3.Distance(front.High, back.High) > map.GripReach ||
                !section.Any(s => s.Face == obstruction.Hit.Face &&
                    Math.Min(Depth(s.Low), Depth(s.High)) >= Depth(front.High) - .001f &&
                    Math.Max(Depth(s.Low), Depth(s.High)) <= Depth(back.High) + .001f)) throw;
            // Trace the actual common cut edges. A rounded rim XY can land
            // outside its own triangle at large world coordinates.
            var cursor = front.High;
            while (cursor != back.High)
            {
                var successors = section.Where(s => s.Support && s.Low.Z == cursor.Z &&
                        s.High.Z == cursor.Z && (s.Low == cursor || s.High == cursor))
                    .Select(s => s.Low == cursor ? s.High : s.Low)
                    .Where(p => Depth(p) > Depth(cursor) && Depth(p) <= Depth(back.High)).Distinct().ToArray();
                if (successors.Length != 1) throw;
                cursor = successors[0];
            }
            var crest = (front.High + back.High) * .5f;
            map.CheckGround(crest, crest);
            var far = XY(back.High) + dir * (back.Clearance + Skin);
            var exit = map.GripLanding(new(XY(back.High) + dir * Skin, stand.Z), far);
            if (Math.Abs(exit.Z - stand.Z) > .00025f ||
                Vector2.Distance(near, XY(front.High)) > map.GripReach ||
                Vector2.Distance(far, XY(back.High)) > map.GripReach) throw;
            return (stand, new(front, back, exit));
        }
    }

    // The rail can be too close to stand in front of it. While still
    // holding the exposed lip, acquire the actual front panel with the
    // other hand. The attached floor must run under the entire rail and
    // reach the exit. No intermediate stance or free upward motion.
    private static (NavLeg Pull, Parapet Rail) Transfer(NavSurface map, int id, Vector3 foot, Vector3 lip,
        Vector2 dir, List<Grip> section)
    {
        static NotSupportedException Reject() => new("未确认贴边栏杆的托面、交替抓点或背侧落脚。");
        float Depth(Vector3 p) => Vector2.Dot(XY(p) - XY(lip), dir);
        var front = section.Where(s => s.MayGrip && XY(s.Low) == XY(s.High) &&
            Depth(s.High) > 0 && Depth(s.High) <= s.Clearance &&
            s.High.Z > lip.Z && s.High.Z - lip.Z <= map.GripHeight)
            .OrderBy(s => Depth(s.High)).ThenByDescending(s => s.High.Z).FirstOrDefault();
        if (!front.MayGrip || Vector2.Distance(XY(foot), XY(front.High)) > map.GripReach) throw Reject();
        // Follow actual shared edges. Coincident projected heights on
        // disconnected plates do not constitute a rail or a floor.
        Vector3 Next(Vector3 p, bool level)
        {
            var ends = section.Where(s => s.Support && (s.Low == p || s.High == p) &&
                    (!level || s.Low.Z == s.High.Z))
                .Select(s => s.Low == p ? s.High : s.Low)
                .Where(q => Depth(q) > Depth(p)).Distinct().ToArray();
            return ends.Length == 1 ? ends[0] : throw Reject();
        }
        var floor = lip;
        Grip deck = default;
        float Level(float d)
        {
            while (true)
            {
                var end = Next(floor, false);
                if (Depth(end) >= d)
                {
                    deck = section.First(s => s.Support && (s.Low == floor && s.High == end ||
                        s.Low == end && s.High == floor));
                    return float.Lerp(floor.Z, end.Z, (d - Depth(floor)) / (Depth(end) - Depth(floor)));
                }
                floor = end;
            }
        }
        var panel = front;
        float baseZ = Level(Depth(front.High));
        while (panel.Low.Z > baseZ)
        {
            var below = section.Where(s => s.MayGrip && s.High == panel.Low && XY(s.Low) == XY(s.High))
                .Distinct().ToArray();
            if (below.Length != 1) throw Reject();
            panel = below[0];
        }
        var body = new List<Vector3> { foot };
        List<Vector3> hands = [];
        List<NavFace> faces = [];
        float bent = .55f * map.GripHeight;
        double Relative(Vector3 p) => Vector2.Dot(XY(p) - XY(foot), dir);
        while (body[^1].Z < front.High.Z - bent)
        {
            var a = body[^1];
            float z = Math.Min(a.Z + map.GripHeight, front.High.Z);
            if (z < front.Low.Z || z - bent <= a.Z) throw Reject();
            var hand = At(front, z);
            if (!Facade.Visible(section, front, hand, Relative)) throw Reject();
            var b = new Vector3(XY(a), z - bent);
            map.GripSweep(a, b, false);
            hands.Add(hand);
            faces.Add(front.Face);
            body.Add(b);
        }
        if (hands.Count == 0 || hands[^1] != front.High) throw Reject();
        hands.Add(front.High);

        // WallTraversal holds W on the actual wall until pull-up. Cross
        // normally through that same rim, then reacquire the authored goal.
        var n = Vector3.Cross(front.Face.B - front.Face.A, front.Face.C - front.Face.A);
        dir = -Vector2.Normalize(XY(n));
        var centre = XY(front.High);
        section = map.GripSection(new(centre - dir * map.GripReach, baseZ), centre + dir * (2 * map.GripReach));
        if (!section.Any(s => s.Face == front.Face && s.High == front.High)) throw Reject();
        var back = section.Where(s => s.Back && XY(s.Low) == XY(s.High) &&
            s.High.Z == front.High.Z && Depth(s.High) > Depth(front.High))
            .OrderBy(s => Depth(s.High)).FirstOrDefault();
        if (!back.Back || Vector3.Distance(front.High, back.High) > map.GripReach) throw Reject();
        for (var p = front.High; p != back.High; p = Next(p, true))
            if (Depth(p) >= Depth(back.High)) throw Reject();
        var crest = (front.High + back.High) * .5f;
        map.CheckGround(crest, crest);
        var under = section.Find(s => s.Face == deck.Face && s.Support);
        if (!under.Support) throw Reject();
        floor = Depth(under.Low) < Depth(under.High) ? under.Low : under.High;
        if (Depth(floor) > Depth(front.High) || Math.Abs(Level(Depth(front.High)) - baseZ) > .00025f)
            throw Reject();
        var far = XY(back.High) + dir * (back.Clearance + Skin + map.GripRadius * .5f);
        if (Vector2.Distance(far, XY(back.High)) > map.GripReach) throw Reject();
        var exit = new Vector3(far, Level(Vector2.Dot(far - XY(lip), dir)));
        if (exit.Z >= back.High.Z || back.High.Z - exit.Z > map.GripHeight) throw Reject();
        exit = map.GripLanding(exit, far, facingWall: back.Face);
        return (Motion(id, NavMotion.Climb, [.. body], [.. hands], [.. faces], front.High,
            NavGripKind.RailTransfer), new(front, back, exit));
    }

    private static void CheckParapet(NavSurface map, NavLeg leg, NavClimbContact c, Parapet rail, bool suspended)
    {
        var p = leg.Points;
        var a = rail.Front.High;
        var b = rail.Back.High;
        if (p.Length != (suspended ? 5 : 4) || c.Lip != a || c.Walls.Length != 2 ||
            c.Walls[0] != rail.Front.Face || c.Walls[1] != rail.Back.Face ||
            c.Hands[0] != a || c.Hands[1] != a || c.Hands[^2] != b || c.Hands[^1] != b ||
            suspended && (c.Hands[2] != a || p[2] != new Vector3(XY(a), a.Z + Skin)) ||
            p[1] != new Vector3(XY(p[0]), a.Z + Skin) || p[^1] != rail.Exit ||
            p[^2] != new Vector3(XY(p[^1]), b.Z + Skin))
            throw new InvalidDataException("栏杆前后抓点或翻越接续错误。");
        if (!suspended) map.CheckGround(p[0], p[0]);
        map.GripSweep(p[0], p[1], !suspended);
        for (int i = 2; i < p.Length - 1; i++) map.GripSweep(p[i - 1], p[i], false);
        map.GripSweep(p[^2], p[^1], true);
        map.CheckGround(p[^1], p[^1]);
    }
}
