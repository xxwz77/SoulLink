using System.Numerics;

namespace SoulLink.CoopSeat;

internal static partial class NavFall
{
    private const string AttackWarning = Warning + "按首击触发下落攻击试算，下落速度和后续普攻响应未标定。";

    internal static IReadOnlyList<NavLeg> BuildAttack(NavSurface map, SeatWaypoint node,
        SeatWaypoint? next, Vector3 from, Vector2 target)
    {
        var plan = NavActions.Read(node, next);
        if (node is not { Type: "path", Mode: "walk" or "run" or "dash", Action: "combat_script",
                Curve: null, Corridor: null, SyncPoint: "", DirectGlide: false } ||
            plan.After is not [{ Command: { Name: "attack" or "bgi-attack", Key: "", A: >= 0 and <= 10000 } attack }])
            throw new NotSupportedException("缺少可独立复验的路径攻击输入。");
        if (map.FallEdge(from, target) is not { } edge)
            throw new NotSupportedException("攻击前没有可确认的离台边缘。");
        List<NavLeg> legs = [];
        if (XY(from) != edge)
        {
            legs.AddRange(NavGround.Build(map, node.Id, from, edge));
            from = legs[^1].Points[^1];
        }
        legs.AddRange(Flight(map, node.Id, from, target, node.Mode, false, false, null, null,
            NavCompiler.Target(node)));
        var foot = legs[^1].Points[^1];
        var incoming = legs[^1].Air!.ExitVelocity;
        if (XY(foot) != target || XY(incoming) != default || incoming.Z >= 0 ||
            !map.CanOpenAt(foot, Profile.OpeningClearance))
            throw new NotSupportedException("攻击时缺少已减速的下落状态或离地净空。");

        // Both ExecutionCommands and bgi-attack click at 0, 200, ... <= A,
        // including a complete interval after the last click. Preserve the
        // single source command. Only its first click changes velocity.
        double window = (attack.A / 200 + 1) * .2;
        var down = -Vector3.UnitZ * Profile.PlungeSpeed;
        legs.Add(new(node.Id, NavMotion.Interact, [foot, foot])
        {
            ActionIndex = 0, Command = attack, DurationMs = 0, Uncertainty = AttackWarning,
            Air = new(incoming, down, 0, Profile.GlideSeconds, NavContact.Air, NavContact.Air,
                NavSpaceEffect.None, "attack")
        });
        var time = map.AirTouch(foot, target, window, down.Z, 0) ??
            throw new NotSupportedException("原攻击时段结束前未找到落地接续。");
        var end = map.AirLanding(foot, target, time / window, foot.Z + down.Z * time);
        map.CheckArc(foot, end, time, 0);
        map.CheckAirCoverage(foot, end, time, 0);
        map.CheckGround(end, end);
        map.CheckFallCoverage(from, end, Profile);
        legs.Add(new(node.Id, NavMotion.Plunge, [foot, end])
        {
            ActionIndex = 0, DurationMs = (int)Math.Round(time * 1000), Uncertainty = AttackWarning,
            Air = new(down, down, time, Profile.GlideSeconds, NavContact.Air, NavContact.Ground,
                NavSpaceEffect.None, "attack")
        });
        if (time < window)
            legs.Add(new(node.Id, NavMotion.Interact, [end, end])
            {
                ActionIndex = 0, DurationMs = (int)Math.Round(window * 1000) - legs[^1].DurationMs,
                Uncertainty = AttackWarning,
                Air = new(default, default, window - time, Profile.GlideSeconds, NavContact.Ground,
                    NavContact.Ground, NavSpaceEffect.None, "attack-tail")
            });
        return legs.AsReadOnly();
    }

    internal static void CheckAttack(NavSurface map, SeatWaypoint node, SeatWaypoint? next,
        Vector3 from, Vector2 target, IReadOnlyList<NavLeg> saved)
    {
        var expected = BuildAttack(map, node, next, from, target);
        if (expected.Count != saved.Count) throw new InvalidDataException("离台攻击接续不完整。");
        var state = NavContact.Ground;
        var velocity = Vector3.Zero;
        for (int i = 0; i < saved.Count; i++)
        {
            var leg = saved[i];
            if (leg.Points.IsDefaultOrEmpty || leg.Points[0] != from ||
                (leg with { Points = expected[i].Points }) != expected[i] ||
                !leg.Points.SequenceEqual(expected[i].Points))
                throw new InvalidDataException("离台攻击输入、时序或首次着地不符。");
            var end = leg.Points[^1];
            if (leg.Air is not { } air)
            {
                if (state != NavContact.Ground) throw new InvalidDataException("离台攻击缺少地面接续。");
                NavGround.Check(map, leg);
            }
            else
            {
                if (state != air.Entry || state == NavContact.Air && air.EntryVelocity != velocity)
                    throw new InvalidDataException("离台攻击接触或速度不连续。");
                if (leg.Motion is NavMotion.Fall or NavMotion.Plunge)
                {
                    double g = leg.Motion == NavMotion.Fall ? Profile.Gravity : 0;
                    double dt = air.Seconds;
                    double rate = NavSurface.AirRate(air.EntryVelocity, air.ExitVelocity);
                    if (state == NavContact.Ground) map.CheckFallDeparture(from, target);
                    if (Vector3.Distance(end - from, (air.EntryVelocity + air.ExitVelocity) * (float)(dt / 2)) > .003 ||
                        Math.Abs(air.ExitVelocity.Z - air.EntryVelocity.Z + g * dt) > .0001)
                        throw new InvalidDataException("离台攻击运动与速度积分不一致。");
                    map.CheckArc(from, end, dt, g, rate);
                    map.CheckAirCoverage(from, end, dt, g, rate);
                }
                else if (from != end || state == NavContact.Air &&
                    (air.Seconds != 0 || !map.CanOpenAt(from, Profile.OpeningClearance)))
                    throw new InvalidDataException("离台攻击的按键状态或首次净空无效。");
                state = air.Exit;
                velocity = air.ExitVelocity;
            }
            from = end;
        }
        if (state != NavContact.Ground || XY(from) != target)
            throw new InvalidDataException("离台攻击后没有站稳。");
        map.CheckGround(from, from);
    }
}
