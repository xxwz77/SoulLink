using System.Numerics;
using static SoulLink.CoopSeat.NavCompiler;
using Grip = SoulLink.CoopSeat.NavSurface.GripSpan;

namespace SoulLink.CoopSeat;

internal static partial class NavLowLedge
{
    private const string RidgeProfile = "forward-ridge-v1";
    private const string RidgeWarning = "按持续前进、双手交替撑过窄脊并松手下落试算，抓附、速度与体力待实测。";

    // A convex ridge may have two load-bearing edges but no room for
    // the ordinary planted exit. Trace the *hit triangle* to the first
    // front rim, across a single narrow cap and down its far side.
    // Coincident sections alone do not connect two separate meshes.
    private static (NavLeg Pull, NavLeg Fall) CrossRidge(NavSurface map, SeatWaypoint node,
        Vector3 stance, Vector2 goal, NavCollision hit, float budget)
    {
        static NotSupportedException Reject() => new("未证实连续迎面抓点、窄脊或松手后的落点。");
        var start = Horizontal(stance);
        var dir = Vector2.Normalize(goal - start);
        float Depth(Vector3 p) => Vector2.Dot(Horizontal(p) - start, dir);
        if (!map.GripEntry(stance, dir, hit.Face)) throw Reject();
        var section = map.GripSection(stance, goal);
        float facing = map.GripRadius / MathF.Cos(42 * MathF.PI / 180);
        var front = section.Find(s => s.Face == hit.Face);
        if (!front.StaticGrip || front.FrontPadding > facing || Depth(front.Low) <= 0) throw Reject();
        List<NavFace> faces = [front.Face];
        Grip Next(Grip previous, Vector3 edge)
        {
            bool Shares(NavFace face)
            {
                bool Has(Vector3 p) => previous.Face.A == p || previous.Face.B == p || previous.Face.C == p;
                return (Has(face.A) ? 1 : 0) + (Has(face.B) ? 1 : 0) + (Has(face.C) ? 1 : 0) == 2;
            }
            var options = section.Where(s => (s.Low == edge || s.High == edge) &&
                s.Face != previous.Face && Shares(s.Face)).Distinct().Take(2).ToArray();
            if (options.Length != 1 || faces.Contains(options[0].Face)) throw Reject();
            faces.Add(options[0].Face);
            return options[0];
        }
        var top = Next(front, front.High);
        while (!top.Support)
        {
            // Only the actual entry and rim are grips. A bevel between
            // them may carry no weight. It must recede continuously.
            if (top.Low != front.High || top.High.Z <= top.Low.Z || Depth(top.High) < Depth(top.Low) ||
                top.FrontPadding <= 0 || top.FrontPadding > facing || Depth(top.High) > map.GripReach)
                throw Reject();
            front = top;
            top = Next(front, front.High);
        }
        var lip = front.High;
        if (!front.StaticGrip || Vector2.Distance(start, Horizontal(lip)) > map.GripReach ||
            lip.Z <= stance.Z || lip.Z - stance.Z > map.GripHeight) throw Reject();
        var rear = lip;
        var part = top;
        var last = top;
        while (part.Support)
        {
            var end = part.Low == rear ? part.High : part.Low;
            if (end.Z < rear.Z || Depth(end) <= Depth(rear) ||
                Depth(end) - Depth(lip) >= map.LedgeDepth || end.Z - stance.Z > map.GripHeight)
                throw Reject();
            last = part;
            rear = end;
            part = Next(part, rear);
        }
        if (part.High != rear || part.Low.Z >= rear.Z || Depth(part.Low) < Depth(rear) ||
            Depth(rear) - Depth(lip) < map.GripRadius * .5f || Vector3.Distance(rear, lip) > map.GripReach)
            throw Reject();
        // Demand actual exposure and transverse room for the hand exchange.
        // There is no ground movement or fictitious stance on the ridge.
        var mid = (Horizontal(lip) + Horizontal(rear)) * .5f;
        if (map.GripLanding(lip, mid, top, front.Face) != map.GripLanding(rear, mid, last, front.Face))
            throw Reject();
        // The far rim can run obliquely across the swept sole. Clip the
        // actual shared edge to the body-width strip and use its high end.
        // A collision can never cause the crest to be raised.
        float Side(Vector3 p) => Vector2.Dot(Horizontal(p) - start, new(-dir.Y, dir.X));
        var rim = new[] { last.Face.A, last.Face.B, last.Face.C }
            .Where(p => p == part.Face.A || p == part.Face.B || p == part.Face.C)
            .OrderBy(p => p.Z).ToArray();
        if (rim.Length != 2) throw Reject();
        float low = Side(rim[0]), high = Side(rim[1]);
        if (low == high) throw Reject();
        float fraction = Math.Clamp((MathF.CopySign(map.GripRadius, high - low) - low) / (high - low), 0, 1);
        float crest = float.Lerp(rim[0].Z, rim[1].Z, fraction) + Skin;
        var up = stance with { Z = crest };
        var exchange = lip with { Z = crest };
        var release = new Vector3(Horizontal(rear) + dir * (2 * map.GripRadius), crest);
        if (crest < rear.Z || Vector3.Distance(exchange, rear) > map.GripReach ||
            Vector3.Distance(release, rear) > map.GripReach ||
            Depth(release) >= Vector2.Distance(start, goal)) throw Reject();
        map.GripSweep(stance, up, true);
        map.GripSweep(up, exchange, false);
        map.GripSweep(exchange, release, false);
        map.CheckAirCoverage(up, exchange, Vector3.Distance(up, exchange) / PullSpeed, 0);
        map.CheckAirCoverage(exchange, release, Vector3.Distance(exchange, release) / PullSpeed, 0);
        var ms = (int)Math.Ceiling(1000d * (crest - stance.Z +
            Vector3.Distance(up, exchange) + Vector3.Distance(exchange, release)) / PullSpeed);
        NavLeg pull = new(node.Id, NavMotion.Vault, [stance, up, exchange, release])
        {
            Uncertainty = RidgeWarning, DurationMs = ms,
            Climb = new([lip, lip, rear, rear], [.. faces], lip, ms / 100f, RidgeProfile)
                { Kind = NavGripKind.Alternating }
        };

        // Release with the same horizontal speed and zero vertical speed.
        // Do not cross a stop gate or consume an input while in the air.
        var profile = NavAirProfile.Diagnostic;
        float remaining = budget - pull.Climb.StaminaCost;
        if (remaining < 0) throw Reject();
        var velocity = new Vector3(Vector2.Normalize(Horizontal(release - exchange)) * PullSpeed, 0);
        double horizon = Math.Min(profile.MaxFallSpeed / profile.Gravity,
            Vector2.Distance(Horizontal(release), goal) / PullSpeed);
        var limit = Horizontal(release) + Horizontal(velocity) * (float)horizon;
        var t = map.AirTouch(release, limit, horizon, 0, profile.Gravity) ?? throw Reject();
        var land = map.AirLanding(release, limit, t / horizon, crest - .5 * profile.Gravity * t * t);
        if (Depth(land) <= Depth(release) || Depth(land) >= Vector2.Distance(start, goal) ||
            Vector2.Distance(Horizontal(land), Target(node)) <= (node.Type == "target" ? 3.6f : 1.35f))
            throw Reject();
        map.CheckAirCoverage(release, land, t, profile.Gravity);
        map.CheckArc(release, land, t, profile.Gravity);
        map.CheckGround(land, land);
        var exit = velocity with { Z = (float)(-profile.Gravity * t) };
        NavLeg fall = new(node.Id, NavMotion.Fall, NavSurface.AirSamples(release, land, t, profile.Gravity))
        {
            DurationMs = (int)Math.Round(t * 1000), Uncertainty = RidgeWarning,
            Air = new(velocity, exit, t, remaining * profile.GlideSeconds / Capacity, NavContact.Climb, NavContact.Ground,
                NavSpaceEffect.None, RidgeProfile)
        };
        return (pull, fall);
    }
}
