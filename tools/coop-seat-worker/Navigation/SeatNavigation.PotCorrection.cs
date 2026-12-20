namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // The call site encloses steering only. Teleports, scripts, rendezvous,
    // and collection must never be invoked from a local retry.
    private static bool IsRecoverablePotMotion(Exception ex) =>
        ex is NavigationFailure { Stuck: true } or NavigationFailure { RetryMotion: true };

    private const int PotMotionRetries = 3;

    private static bool CanCorrectPotLeg(SeatWaypoint node, RouteCourse? course) =>
        node is { Type: "target" or "path", Mode: "walk" or "dash" or "run", DirectGlide: false } &&
        course is { ScriptedEntry: false, Segment: { Corridor: null, Curve: null } } &&
        course.Segment.End == node.Point;

    private enum PotCorrection { Replay, Resume, Rejoin }

    // A stationary fix is evidence for steering only. Never claim passage,
    // cross a stop plane backwards or switch to a nearby parallel leg.
    private static PotCorrection PotRejoin(SeatWaypoint node, RouteCourse? course, WorldPoint? origin,
        WorldPoint here)
    {
        if (!double.IsFinite(here.X) || !double.IsFinite(here.Y)) return PotCorrection.Replay;
        if (node.Type == "orientation")
            return origin is { } start && here.DistanceTo(start) <= 1.5 && here.DistanceTo(node.Point) > 1.3
                ? PotCorrection.Resume : PotCorrection.Replay;
        if (!CanCorrectPotLeg(node, course)) return PotCorrection.Replay;
        var line = course!.Segment;
        if (GroundTarget.Past(line, here)) return PotCorrection.Replay;
        double offset = line.Offset(here);
        if (offset <= line.Tolerance) return PotCorrection.Resume;
        if (offset > GroundTrack.ReturnDistance(line.Tolerance, 0)) return PotCorrection.Replay;
        // Don't issue a forward merge pulse near the end gate. Let the
        // regular short approach measure every tap to a precise target.
        if (line.Length - line.Along(here) <= offset + 1.5)
            return node.Type == "target" && line.Remaining(here) <= GroundTarget.RestartDistance
                ? PotCorrection.Resume : PotCorrection.Replay;
        return PotCorrection.Rejoin;
    }

    private async Task RunPotMotionAsync(SeatWaypoint node, SeatMovement movement, RouteCourse? course,
        MavuikaTravel? travel, Func<Task> steer)
    {
        var origin = _lastPosition;
        var layer = _confirmedMapLayer;
        for (int retry = 0; ; retry++)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                if (retry > 0)
                {
                    bool facing = node.Type == "orientation";
                    Diagnostic?.Invoke(facing ? "pot-face-retry" : "pot-move-retry");
                    var status = $"节点 {node.Id} · 重新定位并{(facing ? "核对朝向" : "纠偏")} · {retry}/{PotMotionRetries}";
                    (PotRestartProgress ?? SoloProgress)?.Invoke(status);
                    Overlay?.Log(status);
                    await Task.Delay(150 * retry, _ct);
                    var fix = await StablePotFixAsync(node.Point, movement, layer);
                    switch (PotRejoin(node, course, origin, fix.Point))
                    {
                        case PotCorrection.Replay:
                            throw new NavigationFailure("重新定位后无法安全接回当前路段。") { RetryMotion = true };
                        case PotCorrection.Rejoin:
                            await CorrectGroundAsync(new GroundTrack(course!.Segment, followFile: true), movement);
                            break;
                    }
                    _ct.ThrowIfCancellationRequested();
                }
                await steer();
                return;
            }
            catch (NavigationFailure ex) when (IsRecoverablePotMotion(ex))
            {
                movement.Stop();
                _game.ReleaseAll();
                movement.RecoverFromStall();
                _ct.ThrowIfCancellationRequested();
                if (retry >= PotMotionRetries || travel?.Engaged == true || _liftPickup != null) throw;
                _bearing.Reset();
                _weatherMap?.Interrupt();
                groundPace.ForgetSpeed();
            }
        }
    }

    private async Task<Pose> StablePotFixAsync(WorldPoint target, SeatMovement movement, string? layer)
    {
        Pose? previous = null;
        long since = Environment.TickCount64, priorAt = since;
        for (int sample = 0; sample < 5; sample++)
        {
            await Task.Delay(105, _ct);
            var pose = await ReadPositionAsync(false, movement, target);
            long stamp = _lastMapFix;
            if (stamp <= since || Environment.TickCount64 - stamp is < 0 or > 250 ||
                layer != _confirmedMapLayer && (layer == null || _confirmedMapLayer == null ||
                    !PotMinimapWeather.SamePositionLayer(layer, _confirmedMapLayer)) ||
                pose is not { Motion: SeatMotion.Normal, WaitMs: 0, Arrow: double heading } ||
                !double.IsFinite(heading))
            {
                previous = null;
                continue;
            }
            if (previous is { } prior && stamp - priorAt is >= 80 and <= 600 &&
                prior.Point.DistanceTo(pose.Point) <= .5 &&
                Math.Abs(SeatVision.AngleDifference(prior.Arrow!.Value, heading)) <= 15)
                return pose;
            previous = pose;
            priorAt = stamp;
        }
        throw new NavigationFailure("回线时无法确认稳定地面与朝向") { RetryMotion = true };
    }
}
