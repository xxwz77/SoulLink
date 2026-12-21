using System.Collections.Immutable;
using System.Numerics;
using Grip = SoulLink.CoopSeat.NavSurface.GripSpan;

namespace SoulLink.CoopSeat;

internal static partial class NavClimb
{
    // Diagnostic continuous-climb profile. These are explicit hypotheses for
    // geometry tests, not measured game constants. No rest or free stamina is
    // credited here. The air solver must establish the first obstacle and
    // carry the remaining budget before requesting an in-air catch.
    private const string Profile = "diagnostic-continuous-climb-v1";
    private const string Assumption = "按连续攀爬试算，墙面材质、角色攀爬参数和起始体力尚未核实。";
    private const float ClimbSpeed = 1, VaultSpeed = 1.5f, DrainPerSecond = 10, Capacity = 240;
    private const float Skin = .015f;

    private static Vector2 XY(Vector3 v) => new(v.X, v.Y);
    private static bool Rejected(Exception e) =>
        e is InvalidDataException or NotSupportedException or NavCollisionException;

    internal static IReadOnlyList<NavLeg> Build(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        Vector2? stopCenter = null)
    {
        map.CheckGround(from, from);
        if (XY(from) == target) return [new(nodeId, NavMotion.Ground, [from, from])];

        // The approach can already reach the point. Mode alone is not a
        // command to rise or a licence to project onto an upper floor.
        Exception failure;
        try { return NavFall.Build(map, nodeId, from, target, "climb", stopCenter: stopCenter); }
        catch (Exception ex) when (Rejected(ex)) { failure = ex; }

        return Ascend(map, nodeId, from, target, null, Capacity, failure);
    }

    internal static IReadOnlyList<NavLeg> BuildAttached(NavSurface map, int nodeId, Vector3 from,
        Vector2 target, NavFace wall, float availableStamina, Vector2? plungeCenter = null) =>
        Ascend(map, nodeId, from, target, wall, availableStamina,
            new NotSupportedException($"首次触墙 {from} 无连续可攀附面或站稳平台。"), plungeCenter);

    private static IReadOnlyList<NavLeg> Ascend(NavSurface map, int nodeId, Vector3 from,
        Vector2 target, NavFace? entry, float stamina, Exception failure, Vector2? plungeCenter = null)
    {
        if (XY(from) == target || !float.IsFinite((target - XY(from)).LengthSquared()))
            throw new NotSupportedException("缺少可确定的贴墙方向。");
        var section = map.GripSection(from, target);
        List<NavLeg>? found = null;
        bool blockedApproach = failure is NavCollisionException;
        Vector2 dir = Vector2.Normalize(target - XY(from));
        foreach (var wall in section.Where(w => w.MayGrip).Distinct())
        {
            var lip = wall.High;
            if (Vector2.Dot(XY(lip) - XY(from), dir) <= 0 ||
                Vector2.Dot(target - XY(lip), dir) < map.LedgeDepth) continue;
            List<NavLeg> path = [];
            try
            {
                var adjoining = section.Find(s => s.Support && (s.Low == lip || s.High == lip));
                var stand = map.GripLanding(lip, XY(lip) + dir * map.LedgeDepth, adjoining, wall.Face);
                // On a receding wall the upper grip is farther forward than
                // the base. Approach the base, not the projection of the lip.
                var lower = wall;
                while (lower.Low.Z > from.Z)
                {
                    var adjacent = section.Where(s => s.MayGrip && s.High == lower.Low).Distinct().ToArray();
                    if (adjacent.Length != 1) break;
                    lower = adjacent[0];
                }
                var basePoint = At(lower, Math.Clamp(from.Z, lower.Low.Z, lower.High.Z));
                var approach = XY(basePoint) - dir * (lower.Clearance + Skin);
                if (entry != null || Vector2.Dot(approach - XY(from), dir) < 0) approach = XY(from);
                if (approach != XY(from)) path.AddRange(
                    NavFall.Build(map, nodeId, from, approach, "climb", stopAtClimbTarget: false));
                var foot = path.Count == 0 ? from : path[^1].Points[^1];
                var hands = new List<Vector3> { lip };
                List<NavFace> faces = [];
                var edge = wall;
                float handOffset = GripOffset(map, foot, lip);
                float z = foot.Z + handOffset;
                if (z >= lip.Z) throw new NotSupportedException("高度不足以解释攀爬。");
                while (true)
                {
                    faces.Add(edge.Face);
                    if (edge.Low.Z <= z)
                    {
                        hands.Add(At(edge, z));
                        break;
                    }
                    hands.Add(edge.Low);
                    var previous = section.Where(s => s.MayGrip && s.High == edge.Low).Distinct().ToArray();
                    if (previous.Length != 1)
                        throw new NotSupportedException($"攀附墙面在 {edge.Low} 断开或分叉。");
                    edge = previous[0];
                }
                hands.Reverse();
                faces.Reverse();
                ImmutableArray<Vector3> body = [foot, .. hands.Skip(1).Select(h =>
                    new Vector3(approach + (XY(h) - XY(hands[0])), h.Z - handOffset))];
                path.Add(Motion(nodeId, NavMotion.Climb, body, [.. hands], [.. faces], lip));
                float top = map.GripCrest(body[^1], lip, stand) + Skin;
                path.Add(Motion(nodeId, NavMotion.Vault,
                    [body[^1], new(XY(body[^1]), top), new(XY(stand), top), stand],
                    [lip, lip, lip, lip], [wall.Face], lip));
                Finish(map, nodeId, from, target, path, entry, stamina, plungeCenter);
            }
            catch (Exception ex) when (Rejected(ex))
            {
                // A rejected grip is not a new approach or the first
                // obstacle. Grounded facade contact still needs the hit
                // on the original chord. Keep the rejection as context.
                if (path.Any(l => l.Motion == NavMotion.Climb))
                {
                    failure.Data["NavClimbAttempt"] = ex.Message;
                    // An occluded or unreachable stroke is not evidence
                    // for a different approach to the same wall.
                    if (ex is not NavCollisionException) blockedApproach = false;
                }
                continue;
            }
            if (found != null) throw new NotSupportedException("原路径投影存在多个有效攀附解释。");
            found = path;
        }
        if (found == null && entry is { } obstacle)
            return OnFacade(map, nodeId, from, target, section, obstacle, stamina, failure,
                plungeCenter: plungeCenter);
        if (found == null && blockedApproach && failure is NavCollisionException collision)
        {
            // A composite front can also be reached by walking. The whole
            // approach must still be grounded, including the last stance.
            var xy = XY(collision.Hit.FootAtContact) - dir * Skin;
            if (Vector2.Dot(xy - XY(from), dir) < 0) xy = XY(from);
            try
            {
                var prefix = NavGround.Build(map, nodeId, from, xy);
                var at = prefix[^1].Points[^1];
                var hit = GroundContact(map, at, target);
                var tail = OnFacade(map, nodeId, at, target, map.GripSection(at, target), hit,
                    stamina, failure, grounded: true);
                NavLeg[] path = [.. prefix, .. tail];
                Validate(map, nodeId, from, target, path, null, stamina);
                return path;
            }
            catch (Exception ex) when (Rejected(ex)) { throw collision; }
        }
        return found ?? throw failure;
    }

    private static void Finish(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        List<NavLeg> path, NavFace? entry, float balance, Vector2? plungeCenter = null)
    {
        // Check every handhold and the actual stance before projecting
        // another step. A collision after an impossible grip cannot be the
        // route's first failure. Keep the original approach plane throughout.
        var stand = CheckPath(map, nodeId, from, target, path, entry, balance, null);
        if (XY(stand) != target)
        {
            float remaining = balance;
            foreach (var leg in path) remaining -= leg.Climb?.StaminaCost ?? 0;
            path.AddRange(NavFall.Build(map, nodeId, stand, target, "climb", stopAtClimbTarget: false,
                vaultBudget: remaining * NavAirProfile.Diagnostic.GlideSeconds / Capacity, plungeCenter: plungeCenter));
        }
        Validate(map, nodeId, from, target, path, entry, balance, plungeCenter: plungeCenter);
    }

    // For a low ledge the actor can start with bent arms. Below waist
    // height this profile does not establish a handhold.
    private static float GripOffset(NavSurface map, Vector3 foot, Vector3 lip) =>
        Math.Clamp((lip.Z - foot.Z) * .8f, map.GripHeight * .55f, map.GripHeight);

    private static Vector3 At(Grip span, float z)
    {
        if (z == span.Low.Z) return span.Low;
        if (z == span.High.Z) return span.High;
        double t = ((double)z - span.Low.Z) / ((double)span.High.Z - span.Low.Z);
        return new((float)(span.Low.X + t * ((double)span.High.X - span.Low.X)),
            (float)(span.Low.Y + t * ((double)span.High.Y - span.Low.Y)), z);
    }

    private static (int Ms, float Cost) Budget(NavMotion motion, ImmutableArray<Vector3> points)
    {
        double distance = 0;
        for (int i = 1; i < points.Length; i++) distance += Vector3.Distance(points[i - 1], points[i]);
        double duration = Math.Ceiling(1000 * distance / (motion == NavMotion.Climb ? ClimbSpeed : VaultSpeed));
        if (!(duration > 0 && duration <= Capacity * 1000 / DrainPerSecond))
            throw new NotSupportedException("攀爬动作超出体力范围。");
        return ((int)duration, (float)(duration * DrainPerSecond / 1000));
    }

    private static NavLeg Motion(int id, NavMotion motion, ImmutableArray<Vector3> body,
        ImmutableArray<Vector3> hands, ImmutableArray<NavFace> walls, Vector3 lip,
        NavGripKind kind = NavGripKind.Continuous)
    {
        var (ms, cost) = Budget(motion, body);
        return new(id, motion, body)
        {
            DurationMs = ms, Climb = new(hands, walls, lip, cost, Profile) { Kind = kind }, Uncertainty = Assumption
        };
    }

    internal static void Check(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        IReadOnlyList<NavLeg> saved, Vector2? stopCenter = null) =>
        Validate(map, nodeId, from, target, saved, null, Capacity, stopCenter);

    internal static void CheckAttached(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        NavFace wall, float availableStamina, IReadOnlyList<NavLeg> saved, Vector2? plungeCenter = null) =>
        Validate(map, nodeId, from, target, saved, wall, availableStamina, plungeCenter: plungeCenter);

    private static void Validate(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        IReadOnlyList<NavLeg> saved, NavFace? entry, float balance, Vector2? stopCenter = null,
        Vector2? plungeCenter = null)
    {
        if (XY(CheckPath(map, nodeId, from, target, saved, entry, balance, stopCenter, plungeCenter)) != target)
            throw new InvalidDataException("未在攀爬目标站稳。");
    }

    private static Vector3 CheckPath(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        IReadOnlyList<NavLeg> saved, NavFace? entry, float balance, Vector2? stopCenter, Vector2? plungeCenter = null)
    {
        if (!(balance > 0 && balance <= Capacity)) throw new InvalidDataException("攀附起始体力无效。");
        if (entry == null) map.CheckGround(from, from);
        else if (saved.Count == 0 || saved[0].Motion != NavMotion.Climb)
            throw new InvalidDataException("空中触墙后缺少连续的抓墙接续。");
        // A forward approach can run off an edge before reaching a wall.
        // Replay that entire prefix with its original target and velocity.
        var approach = saved.TakeWhile(l => l.Motion != NavMotion.Climb).ToArray();
        if (approach.Any(l => l.Motion == NavMotion.Fall))
        {
            if (approach[^1].Points.IsDefaultOrEmpty)
                throw new InvalidDataException("缺少接近墙脚的落地轨迹。");
            var end = approach.Length == saved.Count ? target : XY(approach[^1].Points[^1]);
            NavFall.Check(map, nodeId, from, end, "climb", approach,
                stopAtClimbTarget: approach.Length == saved.Count, stopCenter: stopCenter);
        }
        var foot = from;
        var axis = target - XY(from);
        float length = axis.Length();
        var dir = length > 0 ? axis / length : Vector2.Zero;
        int stage = 0;
        Parapet? rail = null;
        var gripOrigin = from;
        Vector3 lip = default;
        NavFace lastWall = default;
        for (int index = 0; index < saved.Count; index++)
        {
            var leg = saved[index];
            if (stage == 2 && leg.Motion == NavMotion.Fall)
            {
                NavFall.Check(map, nodeId, foot, target, "climb", saved.Skip(index).ToArray(),
                    stopAtClimbTarget: false, vaultBudget: balance * NavAirProfile.Diagnostic.GlideSeconds / Capacity,
                    plungeCenter: plungeCenter);
                foot = saved[^1].Points[^1];
                if (entry != null && plungeCenter.HasValue && saved[^1].Air?.Exit == NavContact.Air)
                    return foot;
                break;
            }
            if (leg.NodeId != nodeId || leg.Points.IsDefaultOrEmpty || leg.Points.Length < 2 ||
                leg.Points[0] != foot || leg.Air != null && leg.Motion != NavMotion.Fall ||
                leg.Command != null || leg.ActionIndex != null)
                throw new InvalidDataException("攀爬节点接续或输入不符。");
            foreach (var p in leg.Points)
            {
                var d = XY(p) - XY(from);
                if (!float.IsFinite(p.LengthSquared()) || (length == 0 && d != Vector2.Zero) ||
                    stage != 4 && MathF.Abs(d.X * dir.Y - d.Y * dir.X) > .0015f ||
                    Vector2.Dot(d, dir) > length + .001f ||
                    Vector2.Dot(XY(p) - XY(foot), dir) < -.001f &&
                    !(leg.Motion == NavMotion.Climb && leg.Climb?.Kind == NavGripKind.Alternating))
                    throw new InvalidDataException("攀爬动作偏离原路径投影。");
                foot = p;
            }
            if (stage == 0 && leg.Motion == NavMotion.Fall) continue;
            if (leg.Motion is NavMotion.Ground or NavMotion.Step)
            {
                if (stage is 1 or 3 or 4 || leg.Climb != null || leg.DurationMs != null)
                    throw new InvalidDataException("接地状态或动作时长不符。");
                NavGround.Check(map, leg);
                continue;
            }
            if (length == 0 || leg.Climb is not { } c || c.Hands.IsDefaultOrEmpty || c.Walls.IsDefaultOrEmpty ||
                c.Hands.Length != leg.Points.Length || c.Profile != Profile || leg.Uncertainty != Assumption)
                throw new InvalidDataException("缺少可复验的攀附接触或参数。");
            var (ms, cost) = Budget(leg.Motion, leg.Points);
            if (leg.DurationMs != ms || c.StaminaCost != cost || (balance -= cost) < 0)
                throw new InvalidDataException("攀爬耗时或体力不成立。");

            if (stage == 0 && leg.Motion == NavMotion.Climb && c.Kind == NavGripKind.Alternating)
            {
                gripOrigin = leg.Points[0];
                var obstacle = entry ?? GroundContact(map, gripOrigin, target);
                CheckHolds(map, gripOrigin, target, obstacle, leg, c, entry == null);
                lip = c.Lip;
                lastWall = c.Walls[^1];
                stage = 1;
            }
            else if (stage == 0 && leg.Motion == NavMotion.Climb && c.Kind == NavGripKind.Continuous)
            {
                var section = map.GripSection(from, target);
                if (entry == null) map.CheckGround(leg.Points[0], leg.Points[0]);
                if (c.Walls.Length != leg.Points.Length - 1 || c.Lip != c.Hands[^1])
                    throw new InvalidDataException("未逐段记录墙面或抓边点不符。");
                var offset = GripOffset(map, leg.Points[0], c.Lip);
                for (int i = 0; i < c.Walls.Length; i++)
                {
                    var a = leg.Points[i];
                    var b = leg.Points[i + 1];
                    var low = c.Hands[i];
                    var high = c.Hands[i + 1];
                    var s = section.Find(g => g.MayGrip && g.Face == c.Walls[i]);
                    if (!s.MayGrip || !(b.Z > a.Z) ||
                        !(low.Z >= s.Low.Z && low.Z < high.Z) || high != s.High || low != At(s, low.Z) ||
                        XY(b) != XY(leg.Points[0]) + (XY(high) - XY(c.Hands[0])) ||
                        MathF.Abs(low.Z - a.Z - offset) > .00025f ||
                        MathF.Abs(high.Z - b.Z - offset) > .00025f)
                        throw new InvalidDataException("攀爬与原墙面不相接或抓点高度异常。");
                    bool WithinReach(Vector3 p, Vector3 h) =>
                        Vector2.Dot(XY(h) - XY(p), dir) > 0 && Vector2.Distance(XY(h), XY(p)) <= map.GripReach;
                    if (!WithinReach(a, low) || !WithinReach(b, high))
                        throw new InvalidDataException("抓点在身后或超过臂展。");
                    CheckReach(section, a, b, low, high, dir, s.Face);
                    if (i == 0 && entry is { } hit) CheckCatch(map, section, s, hit, a, dir, c.Walls);
                    map.GripSweep(a, b, entry == null && i == 0);
                }
                lip = c.Lip;
                lastWall = c.Walls[^1];
                stage = 1;
            }
            else if (stage == 1 && leg.Motion == NavMotion.Vault && c.Kind == NavGripKind.Continuous)
            {
                var p = leg.Points;
                var landing = Landing(map, lip, Vector2.Normalize(target - XY(gripOrigin)),
                    map.GripSection(gripOrigin, target), lastWall);
                if (p.Length != 4 || c.Lip != lip || c.Walls.Length != 1 || c.Walls[0] != lastWall ||
                    c.Hands.Any(h => h != lip) || XY(p[1]) != XY(p[0]) || XY(p[2]) != XY(p[3]) ||
                    p[1].Z != p[2].Z || p[1].Z != map.GripCrest(p[0], lip, landing.Stand) + Skin ||
                    p[3] != landing.Stand)
                    throw new InvalidDataException("抓边、提身、越过边缘与站稳顺序不成立。");
                for (int i = 1; i < p.Length; i++) map.GripSweep(p[i - 1], p[i], i == p.Length - 1);
                rail = landing.Rail;
                stage = rail == null ? 2 : 3;
            }
            else if (stage == 1 && leg.Motion == NavMotion.Climb && c.Kind == NavGripKind.RailTransfer &&
                saved[index - 1].Climb?.Kind == NavGripKind.Alternating)
            {
                var transfer = Transfer(map, nodeId, leg.Points[0], lip,
                    Vector2.Normalize(target - XY(gripOrigin)), map.GripSection(gripOrigin, target));
                if (!leg.Points.SequenceEqual(transfer.Pull.Points) || c.Lip != transfer.Rail.Front.High ||
                    !c.Walls.SequenceEqual(transfer.Pull.Climb!.Walls) || !c.Hands.SequenceEqual(transfer.Pull.Climb.Hands))
                    throw new InvalidDataException("贴边栏杆的交替攀附接续不成立。");
                rail = transfer.Rail;
                stage = 4;
            }
            else if (stage is 3 or 4 && leg.Motion == NavMotion.Vault && c.Kind == NavGripKind.Parapet &&
                rail is { } obstacleRail)
            {
                CheckParapet(map, leg, c, obstacleRail, stage == 4);
                if (stage == 4)
                {
                    // The exact cross-rail normal and exit were verified
                    // above. Ground steering resumes at this supported foot.
                    from = foot;
                    axis = target - XY(from);
                    length = axis.Length();
                    dir = length > 0 ? axis / length : Vector2.Zero;
                }
                stage = 2;
            }
            else throw new InvalidDataException("攀附动作顺序不成立。");
        }
        if (saved.Count == 0 || stage is 1 or 3 or 4)
            throw new InvalidDataException("未在攀爬目标站稳。");
        map.CheckGround(foot, foot);
        return foot;
    }

    // The first hit may belong to a neighbouring triangle just below the
    // hands. Require a connected wall down to the actual hit, with no gap.
    private static void CheckCatch(NavSurface map, List<Grip> section, Grip first, NavFace hit, Vector3 foot,
        Vector2 dir, ImmutableArray<NavFace> stroke)
    {
        var contact = section.Find(s => s.MayGrip && s.Face == hit);
        if (!contact.MayGrip || contact.High.Z < foot.Z ||
            contact.Low.Z > foot.Z + map.GripBodyHeight ||
            Math.Abs(Vector2.Dot(XY(At(contact, Math.Max(foot.Z, contact.Low.Z))) - XY(foot), dir)
                - contact.Clearance) > .04f)
            throw new InvalidDataException("空中首次接触与可攀附墙面不符。");
        if (stroke.Contains(hit)) return;
        while (first.Low.Z > foot.Z)
        {
            var below = section.Where(s => s.MayGrip && s.High == first.Low).Distinct().ToArray();
            if (below.Length != 1) break;
            first = below[0];
            if (first.Face == hit) return;
        }
        throw new InvalidDataException("首次接触与抓点不在同一连续墙面。");
    }

    // The hand-to-body strip sweeps continuously. An intervening sheet can
    // occlude a grip without ever touching the torso. Clip the sheet's cut
    // against the stroke, then compare affine depths at both extremes.
    private static void CheckReach(List<Grip> section, Vector3 a, Vector3 b,
        Vector3 low, Vector3 high, Vector2 dir, NavFace wall)
    {
        float Depth(Vector3 p) => Vector2.Dot(XY(p) - XY(a), dir);
        foreach (var s in section)
        {
            if (s.Face == wall) continue;
            float bottom = Math.Max(low.Z, s.Low.Z), top = Math.Min(high.Z, s.High.Z);
            if (bottom > top) continue;
            (double Front, double Behind) Gaps(Vector3 p)
            {
                double t = ((double)p.Z - low.Z) / ((double)high.Z - low.Z);
                return (Depth(p) - t * Depth(b), double.Lerp(Depth(low), Depth(high), t) - Depth(p));
            }
            var x = Gaps(s.Low.Z == s.High.Z ? s.Low : At(s, bottom));
            var y = Gaps(s.Low.Z == s.High.Z ? s.High : At(s, top));
            // Both bounds are affine and the hand is strictly in front of
            // the body. If neither side separates the whole cut, it crosses
            // the strip even when both endpoints individually lie outside.
            if (Math.Max(x.Front, y.Front) > 0 && Math.Max(x.Behind, y.Behind) > 0)
                throw new InvalidDataException("墙面抓点被靠近角色的碰撞面遮挡。");
        }
    }
}
