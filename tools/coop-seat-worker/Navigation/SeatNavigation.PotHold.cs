using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static bool UsesPotLift(string actor, SeatWaypoint node, IReadOnlyList<SeatCommand> commands) =>
        node.Type == "target" && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        PotRoutes.AvatarKey(actor) == "万叶" &&
        commands.Any(c => c is { Name: "keydown", Key: "E" }) &&
        commands.Any(c => c is { Name: "keyup", Key: "E" });

    // On a normalized 1920x1080 HUD the ready glyph is bright across
    // the middle band. Cooldown digits and the airborne Space icon differ.
    private static bool ReadyGlyph(int upper, int middle, int lower) =>
        upper is >= 24 and <= 90 && middle is >= 208 and <= 340 && lower <= 45;

    private bool LiftStillReady()
    {
        using var frame = GameVision.CaptureIfAvailable(_game, true);
        if (frame == null || !_vision.IsMain(frame) || _vision.Motion(frame) != SeatMotion.Normal ||
            frame.Width != 1920 || frame.Height != 1080) return false;
        using var icon = new Mat(frame, new Rect(1675, 974, 46, 50));
        using var mask = new Mat();
        Cv2.InRange(icon, Scalar.All(176), Scalar.All(255), mask);
        using var top = mask.RowRange(0, 15);
        using var center = mask.RowRange(15, 35);
        using var bottom = mask.RowRange(35, 50);
        return ReadyGlyph(Cv2.CountNonZero(top), Cv2.CountNonZero(center), Cv2.CountNonZero(bottom));
    }

    private async Task ConfirmLiftAsync(WorldPoint target, SeatMovement movement, IReadOnlyList<SeatCommand> commands)
    {
        // Retry only a known miss. An unreadable HUD never causes a second E.
        if (!LiftStillReady()) return;
        await Task.Delay(180, _ct);
        if (!LiftStillReady()) return;
        await HoldPotAsync(target, movement, false);
        if (_lastPosition is not WorldPoint last || last.DistanceTo(target) > 1.5 || !LiftStillReady()) return;
        int key = 0;
        while (key < commands.Count && commands[key] is not { Name: "keydown", Key: "E" }) ++key;
        if (key == commands.Count) return;
        Shots?.Stage("skill-retry");
        SoloProgress?.Invoke("技能仍就绪，原地补放一次");
        await ExecuteAsync(ExecutionCommands(commands.Skip(key).ToArray()), null);
        if (LiftStillReady())
        {
            await Task.Delay(180, _ct);
            if (LiftStillReady())
                throw new NavigationFailure("补放后技能仍就绪，未确认万叶 E");
        }
    }

    // Minimap travel only measures horizontal motion. Allow the plunge to play
    // out before requiring consecutive stable fixes without flight/climb hints.
    private struct LiftLanding
    {
        private WorldPoint? last;
        private long since;
        private long? landed;
        internal bool Grounded => landed.HasValue;
        internal bool Observe(long elapsed, WorldPoint here, SeatMotion motion)
        {
            if (motion != SeatMotion.Normal || elapsed < 750)
            {
                landed = null;
                last = null;
                return false;
            }
            if (landed == null)
            {
                if (last is not WorldPoint origin || origin.DistanceTo(here) > .85)
                {
                    last = here;
                    since = elapsed;
                }
                else if (elapsed - since >= 200)
                    landed = elapsed;
            }
            return landed is long time && elapsed - time >= 1500;
        }
    }

    private async Task HoldPotAsync(WorldPoint target, SeatMovement movement, bool afterLift)
    {
        movement.Stop();
        var start = Environment.TickCount64;
        var landing = new LiftLanding();
        int nudges = 0, still = 0;
        double best = double.MaxValue;
        WorldPoint? prior = null;
        try
        {
            if (afterLift && _liftPickup == null) await Task.Delay(750, _ct);
            else if (afterLift)
            {
                while (Environment.TickCount64 - start < 750)
                {
                    _liftPickup!.Poll(_ct);
                    await Task.Delay(35, _ct);
                }
            }
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                if (afterLift) _liftPickup?.Poll(_ct);
                var fix = await ReadPositionAsync();
                var now = Environment.TickCount64 - start;
                var here = fix.Point;
                var distance = here.DistanceTo(target);
                Shots?.Pose(here, fix.Arrow, distance, movement.Keys);
                bool wasGrounded = landing.Grounded;
                bool done = !afterLift || landing.Observe(now, here, fix.Motion);
                if (!wasGrounded && landing.Grounded) Shots?.Stage("skill-landed");
                bool stable = fix.Motion == SeatMotion.Normal && prior is WorldPoint p && p.DistanceTo(here) <= 1.1;
                prior = fix.Motion == SeatMotion.Normal ? here : null;
                if (afterLift && _liftPickup != null && landing.Grounded && stable && distance <= 2.6) return;
                if (done && stable && distance <= 1.05) return;
                // Being crowded out must not cause repeated jumps or a detour.
                // A following fight/loot barrier rechecks this exact target.
                if (done && stable && (nudges >= 6 || still >= 3 || now > (afterLift ? 5500 : 2300)))
                    return;
                if (now >= 9000)
                    throw new NavigationFailure("未能确认技能点地面位置，已松开方向键");
                if ((!afterLift || landing.Grounded) && stable && distance > 1.05 &&
                    distance < 10 && nudges < 6 && still < 3)
                {
                    if (distance < best - .4) { best = distance; still = 0; }
                    else ++still;
                    if (still == 2) _bearing.Reset();
                    var current = await ReadPositionAsync(true, movement, target, 1.05, checkpoint: true);
                    var remaining = current.Point.DistanceTo(target);
                    if (current.Motion == SeatMotion.Normal && current.Forward is double axis &&
                        current.Point.DistanceTo(here) <= 1.25 && remaining > 1.05 && remaining < 10)
                    {
                        var heading = TargetHeading(current.Point, target);
                        var (first, second) = DirectionKeys(SeatVision.AngleDifference(heading, axis));
                        ++nudges;
                        movement.Hold(first, second, false);
                        try { await Task.Delay(Math.Clamp((int)((remaining - .8) * 120), 90, 230), _ct); }
                        finally { movement.Stop(); }
                        prior = null;
                    }
                }
                await Task.Delay(90, _ct);
            }
        }
        finally { movement.Stop(); }
    }
}
