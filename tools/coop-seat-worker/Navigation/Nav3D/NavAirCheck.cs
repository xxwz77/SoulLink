using System.Numerics;

namespace SoulLink.CoopSeat;

internal static partial class NavAir
{
    internal static void Check(NavSurface map, SeatWaypoint[] group, Vector3 from, IReadOnlyList<NavLeg> saved,
        SeatWaypoint? next = null, Vector2? finalContact = null, Vector2? firstContact = null) =>
        Verify(map, group, from, saved, next, null, finalContact, firstContact);

    internal static void Check(NavSurface map, SeatWaypoint[] group, NavAirEntry entry, IReadOnlyList<NavLeg> saved,
        SeatWaypoint? next = null) => Verify(map, group, entry.Foot, saved, next, entry);

    private static void Verify(NavSurface map, SeatWaypoint[] group, Vector3 from, IReadOnlyList<NavLeg> saved,
        SeatWaypoint? next, NavAirEntry? entry, Vector2? finalContact = null, Vector2? firstContact = null)
    {
        // Re-read the original action stream and its conditional landing inputs.
        // Compare metadata and event order before auditing the supplied XYZ
        // samples, contact states, clock and velocity integrals independently.
        var plan = new Flight(map, from, entry, finalContact, firstContact).Solve(group, next);
        Vector2 Goal(SeatWaypoint node) => firstContact.HasValue && node.Id == group[0].Id ? firstContact.Value :
            finalContact.HasValue && node.Id == group[^1].Id ? finalContact.Value : Target(node);
        if (plan.Count != saved.Count || saved.Count == 0) throw new InvalidDataException("空中动作序列不完整。");
        Vector3 foot = from;
        NavContact state = entry.HasValue ? NavContact.Air : NavContact.Ground;
        double budget = entry?.RemainingGlideSeconds ?? Profile.GlideSeconds;
        Vector3 velocity = entry?.Velocity ?? default;
        Vector3? departure = null;
        for (int i = 0; i < saved.Count; i++)
        {
            var expected = plan[i];
            var leg = saved[i];
            if (leg.NodeId != expected.NodeId || leg.Motion != expected.Motion || leg.Command != expected.Command ||
                leg.ActionIndex != expected.ActionIndex || leg.Air != expected.Air ||
                leg.AvatarBranchOnly != expected.AvatarBranchOnly ||
                leg.Uncertainty != expected.Uncertainty || leg.DurationMs != expected.DurationMs ||
                leg.Points.IsDefaultOrEmpty || leg.Points[0] != foot || !leg.Points.SequenceEqual(expected.Points))
                throw new InvalidDataException($"节点 {leg.NodeId} 空中输入、轨迹或运动时序不符。");
            var end = leg.Points[^1];
            if (state == NavContact.Ground && leg.Air == null && i > 0 &&
                saved[i - 1] is { Motion: NavMotion.Jump, Air.Exit: NavContact.Ground } &&
                group is [{ Mode: "jump" } jump] && saved.Skip(i).Any(l => l.Climb != null))
            {
                if (budget != Profile.GlideSeconds || Vector2.Distance(XY(foot), Target(jump)) > 3.6f)
                    throw new InvalidDataException("落地接近墙脚时仍未进入跳跃收步区。");
                var tail = saved.Skip(i).TakeWhile(l => l.Air == null || l.Motion == NavMotion.Fall).ToArray();
                NavClimb.Check(map, jump.Id, foot, Goal(jump), tail);
                budget -= tail.Sum(l => l.Climb?.StaminaCost ?? 0) * Profile.GlideSeconds / 240;
                foot = tail[^1].Points[^1];
                i += tail.Length - 1;
                continue;
            }
            if (leg.Climb != null || expected.Climb != null)
            {
                if (state != NavContact.Climb || i == 0 || saved[i - 1].Air?.Wall is not { } wall)
                    throw new InvalidDataException("空中攀爬缺少首碰墙面。");
                var chain = saved.Skip(i).TakeWhile(l => l.NodeId == leg.NodeId &&
                    (l.Air == null || l.Motion == NavMotion.Fall)).ToArray();
                var node = group.Single(n => n.Id == leg.NodeId);
                var target = Goal(node);
                int index = Array.IndexOf(group, node);
                var after = index + 1 < group.Length ? group[index + 1] : next;
                NavClimb.CheckAttached(map, node.Id, foot, target, wall,
                    (float)(240 * budget / Profile.GlideSeconds), chain, PlungeCenter(node, NavActions.Read(node, after)));
                budget -= chain.Sum(l => l.Climb?.StaminaCost ?? 0) * Profile.GlideSeconds / 240;
                foot = chain[^1].Points[^1];
                i += chain.Length - 1;
                state = chain[^1].Air?.Exit ?? NavContact.Ground;
                velocity = state == NavContact.Air ? chain[^1].Air!.ExitVelocity : default;
                continue;
            }
            if (leg.Air is not { } air)
            {
                if (state != NavContact.Ground) throw new InvalidDataException("未着陆就开始地面移动。");
                NavGround.Check(map, leg);
                foot = end;
                continue;
            }
            if (air.Entry != state || state != NavContact.Ground && air.EntryVelocity != velocity)
                throw new InvalidDataException($"节点 {leg.NodeId} 空中速度或接触状态断开。");
            if (leg.Motion == NavMotion.Step)
            {
                if (i == 0 || saved[i - 1].Motion != NavMotion.Jump ||
                    saved[i - 1].Air?.Wall is not { } face || air.Wall != face ||
                    air.Trigger != "jump-step" || air.Entry != NavContact.Air || air.Exit != NavContact.Ground ||
                    leg.Command.HasValue || leg.ActionIndex.HasValue || air.ExitVelocity != default)
                    throw new InvalidDataException("跳后踏沿未接在同一次跳跃的首次触沿位置。");
                var node = group.Single(n => n.Id == leg.NodeId);
                var target = Goal(node);
                map.CheckJumpStep(leg.Points, target, velocity, face);
                double distance = Vector2.Distance(XY(foot), XY(end));
                if (Math.Abs(distance - XY(velocity).Length() * air.Seconds) > .001)
                    throw new InvalidDataException("踏沿的进度和起跳速度不吻合。");
            }
            else if (leg.Motion == NavMotion.Interact || leg.Motion == NavMotion.Wait)
            {
                if (foot != end || leg.Motion == NavMotion.Wait && state != NavContact.Ground)
                    throw new InvalidDataException("空中等待不能原地静止。");
                if (state == NavContact.Ground) map.CheckGround(foot, foot);
                if (air.Space == NavSpaceEffect.Jump) departure = foot;
                if (air.Trigger == "slope-contact" &&
                    (i == 0 || saved[i - 1].Motion != NavMotion.Jump || air.Wall is not { } wall ||
                    saved[i - 1].Air?.Wall != wall || air.SideContact is not { } witness ||
                    state != NavContact.Air || air.Exit != NavContact.Air || air.Space != NavSpaceEffect.None ||
                    air.Seconds != 0 || leg.Command.HasValue || leg.ActionIndex.HasValue ||
                    Math.Abs(Vector2.Distance(XY(foot), XY(witness)) - .015f) > .002f ||
                    !map.SlideVelocity(wall, witness, foot, velocity, out var tangent) || tangent != air.ExitVelocity))
                    throw new InvalidDataException("缺少真实上升侧碰面或斜擦后余速不符。");
                if (air.Space == NavSpaceEffect.OpenWings &&
                    (state != NavContact.Air || !map.CanOpenAt(foot, Profile.OpeningClearance)))
                    throw new InvalidDataException("开翼时没有足够的离地空间。");
            }
            else
            {
                double dt = air.Seconds;
                var v0 = air.EntryVelocity;
                var v1 = air.ExitVelocity;
                if (leg.Motion == NavMotion.Plunge) v0 = -Vector3.UnitZ * Profile.PlungeSpeed;
                double g = leg.Motion is NavMotion.Jump or NavMotion.Fall && v0.Z > -Profile.MaxFallSpeed
                    ? Profile.Gravity : 0;
                double rate = NavSurface.AirRate(v0, v1);
                if (leg.Motion == NavMotion.Glide) budget -= dt;
                if (!(dt > 0 && dt <= 90) || Math.Abs(v0.Z - g * dt - v1.Z) > .0001 ||
                    Math.Abs((end.Z - foot.Z) - (v0.Z + v1.Z) * dt / 2) > .0015 ||
                    Vector2.Distance(XY(end) - XY(foot), (XY(v0) + XY(v1)) * (float)(dt / 2)) > .003 ||
                    !leg.Points.SequenceEqual(NavSurface.AirSamples(foot, end, dt, g, rate)))
                    throw new InvalidDataException($"节点 {leg.NodeId} 空中位移与速度积分不符。");
                map.CheckArc(foot, end, dt, g, rate, air.Trigger == "slope-slide" ? departure : null);
                map.CheckAirCoverage(foot, end, dt, g, rate);
                if (air.Exit == NavContact.Ground) map.CheckGround(end, end);
            }
            if (Math.Abs(air.RemainingGlideSeconds - budget) > 1e-6 || budget < -1e-7)
                throw new InvalidDataException("空中体力记录不一致。");
            state = air.Exit;
            velocity = state == NavContact.Ground ? default : air.ExitVelocity;
            foot = end;
        }
        if (state != NavContact.Ground) throw new InvalidDataException("空中动作没有落地接续。");
        map.CheckGround(foot, foot);
    }
}
