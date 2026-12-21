using System.Numerics;

namespace SoulLink.CoopSeat;

// An uninterrupted move can run out of supporting floor, without a jump
// input. This case cannot open wings or consume a pending space command.
internal static partial class NavFall
{
    private static readonly NavAirProfile Profile = NavAirProfile.Diagnostic;
    private const string Warning = NavAirProfile.Uncalibrated + "离台水平速度和松键后的惯性为参考值，外表面覆盖仍需确认。";

    internal static IReadOnlyList<NavLeg> Build(NavSurface map, int nodeId, Vector3 from,
        Vector2 target, string mode, bool preciseTarget = false, bool stopAtClimbTarget = true,
        Vector2? stopCenter = null, double? vaultBudget = null, Vector2? plungeCenter = null)
    {
        RequireMode(mode);
        var legs = new List<NavLeg>();
        for (;;)
        {
            Vector2 edge;
            try
            {
                legs.AddRange(NavGround.Build(map, nodeId, from, target));
                return legs.AsReadOnly();
            }
            catch (NotSupportedException)
            {
                // Failure of a step, collision or an imprecise vertex does
                // not grant permission to leave a still continuous floor.
                if (map.FallEdge(from, target) is not { } lip) throw;
                edge = lip;
            }
            if (XY(from) != edge)
            {
                legs.AddRange(NavGround.Build(map, nodeId, from, edge));
                from = legs[^1].Points[^1];
            }
            legs.AddRange(Move(map, nodeId, from, target, mode, preciseTarget, stopAtClimbTarget, stopCenter,
                vaultBudget, plungeCenter));
            from = legs[^1].Points[^1];
            if (XY(from) == target) return legs.AsReadOnly();
        }
    }

    // Read the supplied ground/step legs independently. Establish support loss
    // at the actual saved foot, and replay the flight up to its first contact.
    internal static void Check(NavSurface map, int nodeId, Vector3 from, Vector2 target, string mode,
        IReadOnlyList<NavLeg> saved, bool preciseTarget = false, bool stopAtClimbTarget = true,
        Vector2? stopCenter = null, double? vaultBudget = null, Vector2? plungeCenter = null)
    {
        RequireMode(mode);
        var origin = XY(from);
        double dx = (double)target.X - origin.X, dy = (double)target.Y - origin.Y;
        double length = double.Hypot(dx, dy), previous = 0;
        var pending = new Queue<NavLeg>();
        foreach (var leg in saved)
        {
            if (leg.NodeId != nodeId || leg.Points.IsDefaultOrEmpty || leg.Points.Length < 2 ||
                leg.Points[0] != from || leg.Command != null || leg.ActionIndex != null ||
                leg.Climb != null)
                throw new InvalidDataException("离台下落动作未按原节点连续衔接。");
            if (leg.Motion == NavMotion.Fall)
            {
                if (pending.Count == 0)
                    pending = new(Move(map, nodeId, from, target, mode, preciseTarget, stopAtClimbTarget, stopCenter,
                        vaultBudget, plungeCenter));
                var expected = pending.Dequeue();
                if (leg.Air != expected.Air || leg.DurationMs != expected.DurationMs ||
                    leg.Uncertainty != Warning || !leg.Points.SequenceEqual(expected.Points))
                    throw new InvalidDataException("下落轨迹、离台速度或首次接触与保存记录不符。");
                var air = leg.Air!;
                var integrated = (air.EntryVelocity + air.ExitVelocity) * (float)(air.Seconds / 2);
                if (Vector3.Distance(leg.Points[^1] - from, integrated) > .003 ||
                    Math.Abs(air.ExitVelocity.Z - air.EntryVelocity.Z + Profile.Gravity * air.Seconds) > .0001)
                    throw new InvalidDataException("离台下落与速度积分不一致。");
            }
            else
            {
                if (pending.Count != 0 || leg.Air != null || leg.DurationMs != null)
                    throw new InvalidDataException("接地时仍有空中状态或多余的时长。");
                NavGround.Check(map, leg);
            }
            foreach (var point in leg.Points)
            {
                double x = (double)point.X - origin.X, y = (double)point.Y - origin.Y;
                double dot = x * dx + y * dy;
                if (length == 0 ? XY(point) != target :
                    !(dot >= previous && dot <= dx * dx + dy * dy && Math.Abs(dx * y - dy * x) <= .001 * length))
                    throw new InvalidDataException("离台前后偏离原移动方向。");
                previous = dot;
            }
            from = leg.Points[^1];
        }
        if (pending.Count != 0 || saved.Count == 0 || XY(from) != target)
            throw new InvalidDataException("离台下落及地面接续没有抵达原目标。");
    }

    private static void RequireMode(string mode)
    {
        // NavClimb may approach a wall or leave an already grounded vault.
        if (mode is not ("walk" or "run" or "dash" or "climb"))
            throw new NotSupportedException("仅地面移动或攀爬前的接近允许按走出边缘解释下落。");
    }

    private static Vector2 XY(Vector3 p) => new(p.X, p.Y);

    private static List<NavLeg> Move(NavSurface map, int nodeId, Vector3 from, Vector2 target,
        string mode, bool preciseTarget, bool stopAtClimbTarget, Vector2? stopCenter,
        double? vaultBudget, Vector2? plungeCenter)
    {
        try { return Flight(map, nodeId, from, target, mode, preciseTarget, stopAtClimbTarget, stopCenter, vaultBudget); }
        catch (NotSupportedException) when (vaultBudget.HasValue && plungeCenter.HasValue)
        {
            // Only the caller with an actual stop_flying command may
            // consume this airborne exit. This is never a landing.
            return Flight(map, nodeId, from, target, mode, preciseTarget, stopAtClimbTarget, stopCenter,
                vaultBudget, plungeCenter);
        }
    }

    private static List<NavLeg> Flight(NavSurface map, int nodeId, Vector3 from,
        Vector2 target, string mode, bool preciseTarget, bool stopAtClimbTarget, Vector2? stopCenter,
        double? vaultBudget, Vector2? attackCenter = null)
    {
        if (vaultBudget is { } carried && (mode != "climb" || stopAtClimbTarget ||
            !(carried >= 0 && carried <= Profile.GlideSeconds)))
            throw new InvalidDataException("翻越后下落的体力或接续方式无效。");
        var delta = target - XY(from);
        double distance = double.Hypot(delta.X, delta.Y);
        if (!(distance > 0)) throw new InvalidDataException("离台方向无效。");
        map.CheckFallDeparture(from, target);
        // MoveNodeAsync stops a non-rolling climb approach at its 1.35 m
        // gate. GroundTarget.ShouldSettle enters the precise stop at 3.6 m.
        // Intermediate path samples and a wall approach have no such gate.
        double gate = mode == "climb" ? (stopAtClimbTarget ? 1.35 : 0) : preciseTarget ? 3.6 : 0;
        double run = Math.Max(0, distance - gate);
        // Brake on first entry into the original node's disk. Sampling a
        // different accepted foot inside the disk cannot move the disk itself.
        if (gate > 0 && stopCenter is { } centre && centre != target)
        {
            var d = centre - XY(from);
            double along = ((double)d.X * delta.X + (double)d.Y * delta.Y) / distance;
            double side = ((double)d.X * delta.Y - (double)d.Y * delta.X) / distance;
            if (!double.IsFinite(along) || Math.Abs(side) > gate || Vector2.Distance(centre, target) > gate)
                throw new InvalidDataException("接近轨迹未进入原节点的停步范围。");
            run = Math.Max(0, along - Math.Sqrt(gate * gate - side * side));
        }
        double speed = Profile.HorizontalSpeed;
        var foot = from;
        var velocity = new Vector3(delta * (float)(speed / distance), 0);
        List<NavLeg> arcs = [];
        Vector2 Along(double length) => length >= distance ? target : new(
            (float)(from.X + delta.X * (length / distance)), (float)(from.Y + delta.Y * (length / distance)));
        bool Advance(Vector2 goal, double duration, Vector2 final, string phase)
        {
            double rate = NavSurface.AirRate(velocity, new(final, 0));
            var touch = map.AirTouch(foot, goal, duration, velocity.Z, Profile.Gravity, rate);
            // A far target or an absent floor can put the predicted end
            // beyond the reference fall regime. Audit the known portion
            // first so an earlier wall contact cannot be hidden by that.
            double limit = (Profile.MaxFallSpeed + (double)velocity.Z) / Profile.Gravity;
            bool exceeds = (touch ?? duration) > limit;
            double dt = exceeds ? limit : touch ?? duration;
            if (!(dt > 0)) throw new NotSupportedException("下落进入尚未验证的终端速度区间。");
            double vz = velocity.Z - Profile.Gravity * dt;
            double z = foot.Z + (velocity.Z + vz) * dt / 2;
            double fraction = NavSurface.AirDistance(dt / duration, rate);
            var end = exceeds ? new Vector3(Vector2.Lerp(XY(foot), goal, (float)fraction), (float)z) :
                touch.HasValue ? map.AirLanding(foot, goal, fraction, z) : new Vector3(goal, (float)z);
            var exit = new Vector3(Vector2.Lerp(XY(velocity), final, (float)(dt / duration)), (float)vz);
            rate = NavSurface.AirRate(velocity, exit);
            map.CheckArc(foot, end, dt, Profile.Gravity, rate);
            if (exceeds || vz < -Profile.MaxFallSpeed)
                throw new NotSupportedException("下落进入尚未验证的终端速度区间。");
            if (attackCenter.HasValue) map.CheckAirCoverage(foot, end, dt, Profile.Gravity, rate);
            var points = NavSurface.AirSamples(foot, end, dt, Profile.Gravity, rate);
            arcs.Add(new(nodeId, NavMotion.Fall, points)
            {
                Air = new(velocity, exit, dt, vaultBudget ?? Profile.GlideSeconds,
                    arcs.Count == 0 ? NavContact.Ground : NavContact.Air,
                    touch.HasValue ? NavContact.Ground : NavContact.Air, NavSpaceEffect.None,
                    $"{(vaultBudget.HasValue ? "vault" : mode)}:{phase}"),
                DurationMs = (int)Math.Round(dt * 1000), Uncertainty = Warning
            });
            foot = end;
            velocity = exit;
            if (!touch.HasValue) return false;
            map.CheckFallCoverage(from, foot, Profile);
            map.CheckGround(foot, foot);
            return true;
        }
        const double coast = .09;
        if (attackCenter is { } authored)
        {
            // A non-rolling path action releases movement on a near fix,
            // waits 90 ms, then requires another fix. The diagnostic coast
            // finishes 180 ms after release, within that confirmation window.
            // Both fixes must be in the original disk. No movement after
            // the attack is used to manufacture a valid approach.
            run = distance - speed * coast;
            if (!(run > 0 && Vector2.Distance(Along(run), authored) <= 1.35f &&
                Vector2.Distance(target, authored) <= 1.35f))
                throw new NotSupportedException("离台后缺少攻击前的原节点停步区间。");
            if (Advance(Along(run), run / speed, XY(velocity), "edge") ||
                Advance(target, 2 * coast, Vector2.Zero, "release"))
                throw new NotSupportedException("攻击前已触地。");
            return arcs;
        }
        if (run > 0 && Advance(Along(run), run / speed, XY(velocity), "edge")) return arcs;
        if (gate > 0)
        {
            // PaceMemory defines the nominal coast as distance / initial
            // speed. A linear deceleration takes twice that equivalent time.
            // Never instant-stop or adjust acceleration to fit the endpoint.
            double stopping = speed * coast;
            if (run + stopping > distance)
                throw new NotSupportedException("离台后按参考滑行距离无法在目标前停止。");
            if (Advance(Along(run + stopping), 2 * coast, Vector2.Zero, "release")) return arcs;
            double remaining = (Profile.MaxFallSpeed + velocity.Z) / Profile.Gravity;
            if (remaining > 0 && Advance(XY(foot), remaining, Vector2.Zero, "vertical")) return arcs;
        }
        throw new NotSupportedException($"从 {from} 离台后到原节点前没有已确认的落点。");
    }
}

internal sealed partial class NavSurface
{
    // The last exact clipped support interval supplies the edge. When its
    // projection rounds outwards, move at most one XY float cell back along
    // the original projection, never to a different lateral route.
    internal Vector2? FallEdge(Vector3 from, Vector2 target)
    {
        Interval? last = null;
        try
        {
            foreach (var band in WalkBands(from, target, steps: true)) last = band;
            return null;
        }
        catch (NotSupportedException)
        {
            if (last is not { } floor) return new(from.X, from.Y);
            double z = floor.At(floor.To);
            var p = AtXY(from, target, floor.To, z);
            double length = double.Hypot((double)target.X - from.X, (double)target.Y - from.Y);
            double cell = FallCell(p);
            for (int i = 0; i <= 4; i++)
            {
                double t = floor.To - i * .25 * cell / length;
                if (t < floor.From) break;
                var q = AtXY(from, target, t, floor.At(t));
                if (Floors(q, new(q.X, q.Y), float.NegativeInfinity, float.PositiveInfinity)
                    .Any(f => Math.Abs(f.Z - q.Z) <= FootError + maxGrade * cell))
                    return new(q.X, q.Y);
            }
            return null;
        }
    }

    private static double FallCell(Vector3 p) => double.Hypot(
        MathF.BitIncrement(Math.Abs(p.X)) - Math.Abs(p.X),
        MathF.BitIncrement(Math.Abs(p.Y)) - Math.Abs(p.Y));

    internal void CheckFallDeparture(Vector3 from, Vector2 target)
    {
        CheckGround(from, from);
        var xy = new Vector2(from.X, from.Y);
        var delta = target - xy;
        double length = double.Hypot(delta.X, delta.Y);
        double rounding = 1.5 * FallCell(from);
        var back = xy - Vector2.Normalize(delta) * halfWidth;
        if (!Floors(from, back, float.NegativeInfinity, float.PositiveInfinity)
            .Any(f => f.From == 0 && f.To > 0 && Math.Abs(f.Z - from.Z) <= FootError))
            throw new NotSupportedException($"离台处没有来向支撑 {from}。");
        foreach (var f in Floors(from, target, float.NegativeInfinity, float.PositiveInfinity))
        {
            if (f.From * length >= 2 * halfWidth) break;
            if (f.To * length <= rounding) continue;
            if (Math.Abs(f.At(f.From) - from.Z) <= StepLimit)
                throw new NotSupportedException($"离台处仍有邻近踏面或狭缝 {from}。");
        }
    }

    // SLM2 has no per-tile completeness flags. Require geometry beneath the
    // entire approach to landing. A low rock may have no standing clearance
    // but still indicates mapped terrain below an unobstructed airborne body.
    // Only AirTouch, CheckArc and CheckGround can establish a contact.
    internal void CheckFallCoverage(Vector3 from, Vector3 end, NavAirProfile profile)
    {
        if (from.Z <= end.Z || (from.X == end.X && from.Y == end.Y))
            throw new NotSupportedException($"离台落差或水平空间不足 {from}。");
        double maxDrop = .5 * profile.MaxFallSpeed * profile.MaxFallSpeed / profile.Gravity;
        if (from.Z - end.Z <= StepLimit)
        {
            // The drop at the departing edge can exceed a step even when
            // an uphill landing closes most of it before touchdown. Require
            // the actual landing surface to continue downhill all the way
            // back under the edge. No gap, flat shelf or layer change.
            CheckFallDeparture(from, new(end.X, end.Y));
            // Only the touchdown needs standing headroom. Near the lip the
            // same ramp may run beneath a trim or the departing tread. This
            // is a coverage proof, never permission to stand under either.
            CheckGround(end, end);
            var ramp = ProjectedFaces(end, new(from.X, from.Y), (float)(from.Z - maxDrop), from.Z)
                .Where(s => !s.CollisionOnly).ToList();
            double z = end.Z;
            foreach (var (left, right, active) in Slices(ramp))
            {
                double? next = null;
                foreach (var s in active)
                {
                    if (Math.Abs(s.At(left) - z) > (left == 0 ? FootError : JoinError)) continue;
                    if (s.Dz >= 0 || next.HasValue && Math.Abs(next.Value - s.At(right)) > JoinError)
                        throw new NotSupportedException($"离台落点不是连续上坡 {end}。");
                    next = s.At(right);
                }
                z = next ?? throw new NotSupportedException($"离台下方坡面不连续 {end}。");
            }
            if (from.Z - z <= StepLimit || from.Z - z > maxDrop)
                throw new NotSupportedException($"离台边缘下方落差不足或超出下落能力 {from}。");
            return;
        }
        double covered = 0;
        foreach (var floor in ProjectedFaces(from, new(end.X, end.Y), (float)(from.Z - maxDrop), from.Z))
        {
            if (floor.From > covered) break;
            double a = floor.At(floor.From), b = floor.At(floor.To);
            if (Math.Max(a, b) >= from.Z - StepLimit || Math.Min(a, b) < from.Z - maxDrop) continue;
            covered = Math.Max(covered, floor.To);
            if (covered == 1) return;
        }
        throw new NotSupportedException($"离台下方几何覆盖中断 {AtXY(from, new(end.X, end.Y), covered, from.Z)}。");
    }
}
