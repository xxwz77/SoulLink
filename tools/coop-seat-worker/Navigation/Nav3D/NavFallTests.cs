using System.Numerics;
using static SoulLink.CoopSeat.NavSurface;

namespace SoulLink.CoopSeat;

internal static class NavFallTests
{
    internal static void Run()
    {
        static Triangle[] Floor(float a, float b, float z) =>
        [
            new(new(a, -2, z), new(b, -2, z), new(b, 2, z)),
            new(new(a, -2, z), new(b, 2, z), new(a, 2, z))
        ];
        static Triangle[] Wall(float x, float low, float high) =>
        [
            new(new(x, -2, low), new(x, 2, low), new(x, 2, high), false),
            new(new(x, -2, low), new(x, 2, high), new(x, -2, high), false)
        ];
        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException or NavCollisionException)
            {
                return;
            }
            throw new InvalidDataException("错误放行了未验证的离台下落。");
        }
        var start = new Vector3(0, 0, 4);
        var target = new Vector2(9, 0);
        Triangle[] deck = [.. Floor(-1, 2, 4), .. Wall(2, 3.7f, 4)];
        Triangle[] room = [.. deck, .. Floor(-1, 10, 0)];
        var map = new NavSurface(room);
        IReadOnlyList<NavLeg> Build(NavSurface m) => NavFall.Build(m, 1, start, target, "walk");
        var path = Build(map).ToArray();
        NavFall.Check(map, 1, start, target, "walk", path);
        if (path is not [{ Motion: NavMotion.Ground }, { Motion: NavMotion.Fall, Air: { } air },
                    { Motion: NavMotion.Ground }] || path[1].Points[0] != new Vector3(2, 0, 4) ||
            path[1].Points[^1].Z != 0 || path[1].Uncertainty == null || air.Space != NavSpaceEffect.None ||
            air.EntryVelocity.Z != 0 || air.ExitVelocity.Z >= 0 || Math.Abs(air.Seconds - Math.Sqrt(.4)) > 1e-6)
            throw new InvalidDataException("失去支撑、重力下落与首个着陆点不符。");

        var fall = path[1];
        void Invalid(NavLeg leg) => Reject(() =>
            NavFall.Check(map, 1, start, target, "walk", [path[0], leg, path[2]]));
        Invalid(fall with { Air = air with { Seconds = air.Seconds + .1 } });
        Invalid(fall with { DurationMs = 1 });
        Invalid(fall with { Uncertainty = null });
        Invalid(fall with { Points = fall.Points.SetItem(1, fall.Points[1] + Vector3.UnitZ) });
        Invalid(fall with { Points = [fall.Points[0], fall.Points[^1]] });
        var closed = new NavSurface([.. room, .. Wall(4, 0, 6)]);
        Reject(() => Build(closed));
        Reject(() => NavFall.Check(closed, 1, start, target, "walk", path));
        var far = new Vector2(30, 0);
        Reject(() => NavFall.Build(new(deck), 1, start, far, "run"));
        try
        {
            NavFall.Build(new([.. deck, .. Wall(4, 0, 6)]), 1, start, far, "run");
            throw new InvalidDataException("缺失下层地面时跳过了离台后的首面墙。");
        }
        catch (NavCollisionException hit) when (hit.Hit.Face.A.X == 4) { }
        Reject(() => Build(new([.. room, .. Wall(4, 4.7f, 5)])));
        Reject(() => Build(new([.. deck, .. Floor(3, 10, 0)])));
        Reject(() => Build(new([.. room, .. Floor(2.01f, 10, 4)])));
        // Geometry far below the falling body can prove a mapped interval
        // without supplying a valid standing floor or landing there.
        var rock = Floor(2, 3, .5f).Select(f => f with { Support = false });
        var overRock = new NavSurface([.. deck, .. rock, .. Floor(3, 10, 0)]);
        NavFall.Check(overRock, 1, start, target, "walk", Build(overRock));
        Reject(() => Build(new([.. deck, .. Floor(2, 10, 0).Select(f => f with { Support = false })])));
        Reject(() => NavFall.Build(map, 1, start, new(3, 0), "dash"));
        Reject(() => NavFall.Build(map, 1, start, target, "jump"));
        var balcony = new NavSurface([.. room, .. Floor(2.5f, 10, 2)]);
        var first = Build(balcony);
        if (first.Single(x => x.Motion == NavMotion.Fall).Points[^1].Z != 2)
            throw new InvalidDataException("跳过更早可达的阳台，错误接入下层。");
        Reject(() => NavFall.Check(balcony, 1, start, target, "walk", path));
        var bridge = new NavSurface([.. room, .. Floor(2, 10, 4)]);
        if (Build(bridge).Any(x => x.Motion == NavMotion.Fall))
            throw new InvalidDataException("连续地面不应产生离台下落。");
        Reject(() => NavFall.Check(bridge, 1, start, target, "walk", path));
        var landing = new NavSurface([.. room, .. Floor(2, 5.5f, 2)]);
        var doubleDrop = Build(landing);
        NavFall.Check(landing, 1, start, target, "walk", doubleDrop);
        if (doubleDrop.Count(x => x.Motion == NavMotion.Fall) != 2)
            throw new InvalidDataException("连续两次离台缺少中间落地。");
        var lip = new Vector3(2, 0, 4);
        var approach = NavFall.Build(map, 1, lip, target, "climb");
        NavFall.Check(map, 1, lip, target, "climb", approach);
        Reject(() => NavFall.Check(map, 1, lip, target, "walk", approach));
        Reject(() => NavFall.Build(map, 1, lip + Vector3.UnitZ, target, "climb"));

        var nearby = new Vector2(4, 0);
        var stop = NavFall.Build(map, 1, start, nearby, "dash", preciseTarget: true).ToArray();
        NavFall.Check(map, 1, start, nearby, "dash", stop, preciseTarget: true);
        if (stop is not [{ Motion: NavMotion.Ground }, { Motion: NavMotion.Fall, Air: { } brake },
                    { Motion: NavMotion.Fall, Air: { } drop }, { Motion: NavMotion.Ground }] ||
            brake.Exit != NavContact.Air || brake.ExitVelocity != drop.EntryVelocity ||
            brake.EntryVelocity.X <= 0 || brake.ExitVelocity.X != 0 || drop.EntryVelocity.Z >= 0 ||
            drop.Exit != NavContact.Ground || stop[1].Points[^1].X <= lip.X ||
            stop[2].Points.Any(p => p.X != stop[1].Points[^1].X))
            throw new InvalidDataException("接近终点的松键惯性或竖直下落不连续。");
        Reject(() => NavFall.Check(map, 1, start, nearby, "dash", stop));
        Reject(() => NavFall.Check(map, 1, start, nearby, "dash", stop[..2], preciseTarget: true));
        Reject(() => NavFall.Check(map, 1, start, nearby, "dash",
            [stop[0], stop[1], stop[2] with { Air = drop with { EntryVelocity = default } }, stop[3]], true));
        Reject(() => NavFall.Build(map, 1, start, new(2.2f, 0), "dash", preciseTarget: true));
        Reject(() => NavFall.Build(new([.. room, .. Wall(2.4f, 0, 6)]),
            1, start, nearby, "dash", preciseTarget: true));
        var duringBrake = new Vector2(8.6f, 0);
        var early = NavFall.Build(map, 1, start, duringBrake, "run", preciseTarget: true);
        NavFall.Check(map, 1, start, duringBrake, "run", early, preciseTarget: true);
        if (early is not [_, { Motion: NavMotion.Fall }, { Motion: NavMotion.Fall,
                Air: { Exit: NavContact.Ground, ExitVelocity.X: > 0 } }, { Motion: NavMotion.Ground }])
            throw new InvalidDataException("制动尚未完成就已触地，不能悬空等到水平速度归零。");
        var shortClimb = NavFall.Build(map, 1, start, nearby, "climb");
        NavFall.Check(map, 1, start, nearby, "climb", shortClimb);
        Reject(() => NavFall.Check(map, 1, start, nearby, "climb", shortClimb, stopAtClimbTarget: false));

        // A metre of initial drop can close to less than one step while
        // airborne. Removing the start of that ramp leaves unknown space.
        NavSurface UpSlope(float gap) => new([.. deck,
            new(new(2 + gap, -2, 3 + gap * .5f), new(10, -2, 7), new(10, 2, 7)),
            new(new(2 + gap, -2, 3 + gap * .5f), new(10, 2, 7), new(2 + gap, 2, 3 + gap * .5f))]);
        var ramp = UpSlope(0);
        var toRamp = Build(ramp);
        NavFall.Check(ramp, 1, start, target, "walk", toRamp);
        var touch = toRamp.Single(l => l.Motion == NavMotion.Fall).Points[^1];
        if (!(touch.Z > 3.51f && touch.Z < 4))
            throw new InvalidDataException("未在离台后的上坡首次着地。");
        Reject(() => Build(UpSlope(.05f)));
        Reject(() => NavFall.Check(UpSlope(.05f), 1, start, target, "walk", toRamp));

        // The attack is the original script, not a substitute for a
        // missing landing. Its 0 and 200 ms clicks consume a 400 ms window.
        var action = new SeatWaypoint(7, new(4, 0), "path", "dash", "combat_script", "", 0,
            [new("attack", A: 300)]);
        var attack = NavFall.BuildAttack(map, action, null, start, nearby).ToArray();
        void Replay(NavLeg[] saved) => NavFall.CheckAttack(map, action, null, start, nearby, saved);
        Replay(attack);
        if (attack is not [_, { Motion: NavMotion.Fall }, { Motion: NavMotion.Fall, DurationMs: 180,
                Air: { Exit: NavContact.Air, ExitVelocity.X: 0 } }, { Command.Name: "attack" },
                { Motion: NavMotion.Plunge, Air: { Exit: NavContact.Ground } plunge },
                { Motion: NavMotion.Interact, Air.Trigger: "attack-tail" }] ||
            attack[^1].Points[^1] != new Vector3(nearby, 0) ||
            attack[4].DurationMs + attack[5].DurationMs != 400 || attack.Count(l => l.Command.HasValue) != 1)
            throw new InvalidDataException("离台攻击没有保留原攻击输入、首次着地或动作时长。");
        Reject(() => Replay(attack[..^1]));
        Reject(() => Replay([.. attack[..4], attack[4] with { Air = plunge with { EntryVelocity = default } }, attack[5]]));
        Reject(() => Replay([.. attack[..3], attack[3] with { Command = null }, .. attack[4..]]));
        Reject(() => NavFall.BuildAttack(bridge, action, null, start, nearby));
        Reject(() => NavFall.BuildAttack(closed, action, null, start, nearby));
        Reject(() => NavFall.BuildAttack(new([.. deck, .. Floor(2, 10, 1.5f)]), action, null, start, nearby));
        Reject(() => NavFall.BuildAttack(new([.. deck, .. Floor(2, 10, -10)]), action, null, start, nearby));
        Reject(() => NavFall.BuildAttack(map, action with { Commands = [new("wait", A: 300)] }, null, start, nearby));
        Reject(() => NavFall.BuildAttack(map, action, null, start, new(2.75f, 0)));
        Reject(() => NavFall.CheckAttack(balcony, action, null, start, nearby, attack));
    }
}
