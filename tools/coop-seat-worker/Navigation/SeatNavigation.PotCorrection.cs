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
        MavuikaTravel? travel, Func<Task> steer, SeatWaypoint? next = null)
    {
        var origin = _lastPosition;
        var layer = _confirmedMapLayer;
        bool nearStop = false, restoreCamera = false;
        var precision = new PrecisionAttempts();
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
                    if (course != null && layer != null && SameMeasuredFloor(layer) &&
                        course.CanContinueFrom(node, next, fix.Point))
                    {
                        _bearing.Reset();
                        Diagnostic?.Invoke("pot-local-continue");
                        return;
                    }
                    if (course != null && CanReturnLocally(node, course, fix.Point) &&
                        (GroundTarget.Past(course.Segment, fix.Point) ||
                         fix.Point.DistanceTo(node.Point) <= GroundTarget.ApproachDistance))
                        nearStop = true;
                    if (nearStop)
                    {
                        if (course == null || layer == null || !SameMeasuredFloor(layer))
                            throw new NavigationFailure("就地回正前未确认所在地图层。") { RetryMotion = true };
                        await ReturnToStopAsync(node, course, movement, layer, fix, precision);
                        return;
                    }
                    switch (PotRejoin(node, course, origin, fix.Point))
                    {
                        case PotCorrection.Resume when restoreCamera && course != null &&
                            layer != null && SameMeasuredFloor(layer):
                            await PivotOnGroundAsync(course, movement, fix, layer);
                            break;
                        case PotCorrection.Replay:
                            throw new NavigationFailure("重新定位后无法安全接回当前路段。") { RetryMotion = true };
                        case PotCorrection.Rejoin when restoreCamera && course != null && layer != null &&
                            SameMeasuredFloor(layer) && course.Segment.Offset(fix.Point) <= RouteCourse.SoftHalfWidth:
                            // The normal controller already aims ahead of the current projection.
                            // Do not arrest a recovering actor to chase the old cross-track point.
                            await PivotOnGroundAsync(course, movement, fix, layer);
                            break;
                        case PotCorrection.Rejoin:
                            await CorrectGroundAsync(new GroundTrack(course!.Segment, followFile: true,
                                allowRelease: Rendezvous == null && !FullPotSync && node.LandingDelay == 0 && node.TravelInterrupt == null), movement);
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
                // A missed camera, knockback or an actor still on the same
                // leg cannot invalidate completed actions behind us.
                restoreCamera |= ex.CameraUnconfirmed;
                if (retry >= PotMotionRetries && (nearStop || restoreCamera ||
                    course != null && _lastPosition is { } last &&
                    (last.DistanceTo(node.Point) <= GroundTarget.RestartDistance ||
                     origin is { } start && start.DistanceTo(last) <= GroundTarget.RestartDistance ||
                     course.Segment.Offset(last) <= course.Segment.Tolerance)))
                    throw new NavigationFailure("就地回正后仍未确认停稳，保留当前进度，未重新传送。");
                if (retry >= PotMotionRetries || travel?.Engaged == true || _liftPickup != null) throw;
                _bearing.Reset();
                _weatherMap?.Interrupt();
                groundPace.ForgetSpeed();
            }
        }
    }

    // A stationary U-turn can lose the minimap fan against a bright background.
    // Re-establish the actor axis with one bounded step, then center on the
    // observed result. Never repeat the previous, unconfirmed mouse delta.
    private async Task PivotOnGroundAsync(RouteCourse course, SeatMovement movement, Pose fix, string layer)
    {
        var line = course.Segment;
        if (fix.Arrow is not double facing || line.Remaining(fix.Point) <= GroundTarget.ApproachDistance ||
            line.Curve != null || line.Corridor != null || course.ScriptedEntry) return;
        await CenterAsync(facing);
        var start = await StablePotFixAsync(line.End, movement, layer);
        if (!SameMeasuredFloor(layer) || start.Point.DistanceTo(fix.Point) > .3 ||
            start.Arrow is not double axis || Math.Abs(SeatVision.AngleDifference(axis, facing)) > 10 ||
            start.Point.DistanceTo(line.End) <= GroundTarget.ApproachDistance) return;
        await TapAndCenterAsync(course, movement, start, layer, axis,
            TargetHeading(start.Point, line.End));
    }

    private async Task<bool> TapAndCenterAsync(RouteCourse course, SeatMovement movement,
        Pose start, string layer, double axis, double desired)
    {
        var line = course.Segment;
        if (!SameMeasuredFloor(layer) || start.Motion != SeatMotion.Normal ||
            line.Curve != null || line.Corridor != null || course.ScriptedEntry ||
            start.Point.DistanceTo(line.End) <= GroundTarget.ApproachDistance ||
            GroundTarget.Past(line, start.Point) || line.Offset(start.Point) > RouteCourse.SoftHalfWidth)
            return false;
        double chord = Math.Round(SeatVision.AngleDifference(desired, axis) / 45) * 45, trim = 0;
        if (!course.SafeChord(start.Point, axis, desired, 1.5, ref chord, ref trim) ||
            Math.Abs(SeatVision.AngleDifference(axis + chord, desired)) > 23) return false;
        var keys = DirectionKeys(chord);
        _ct.ThrowIfCancellationRequested();
        Diagnostic?.Invoke("camera-pivot");
        movement.Hold(keys.First, keys.Second, false);
        try { await Task.Delay(85, _ct); }
        finally { movement.Stop(); }
        var end = await StablePotFixAsync(line.End, movement, layer);
        if (!SameMeasuredFloor(layer) || end.Arrow is not double turned ||
            end.Point.DistanceTo(start.Point) > 2 || line.Offset(end.Point) > RouteCourse.SoftHalfWidth ||
            GroundTarget.Past(line, end.Point))
            throw new NavigationFailure("转身后需要重新确认当前路段。") { RetryMotion = true, CameraUnconfirmed = true };
        await CenterAsync(turned);
        return true;
    }

    private bool SameMeasuredFloor(string layer) =>
        _confirmedMapLayer is { } confirmed && _lastMeasuredLayer is { } observed &&
        PotMinimapWeather.SamePositionLayer(layer, confirmed) &&
        PotMinimapWeather.SamePositionLayer(layer, observed);

    private static bool CanReturnLocally(SeatWaypoint node, RouteCourse course, WorldPoint here) =>
        CanCorrectPotLeg(node, course) && node is { TravelInterrupt: null, LandingDelay: 0 } &&
        here.DistanceTo(node.Point) <= GroundTarget.RestartDistance + .5;

    private async Task ReturnToStopAsync(SeatWaypoint node, RouteCourse course, SeatMovement movement,
        string layer, Pose fix, PrecisionAttempts precision)
    {
        double prior = double.PositiveInfinity;
        bool pressed = false;
        for (int i = 0; i <= 16; i++)
        {
            _ct.ThrowIfCancellationRequested();
            double distance = fix.Point.DistanceTo(node.Point);
            if (!SameMeasuredFloor(layer) || fix.Motion != SeatMotion.Normal ||
                !CanReturnLocally(node, course, fix.Point)) break;
            bool target = node.Type == "target";
            bool done = target && precision.Confirm(pressed, distance, _lastMapFix);
            pressed = false;
            if (done || distance <= (target ? GroundTarget.Radius : 1.35))
            {
                var end = await StablePotFixAsync(node.Point, movement, layer);
                if (SameMeasuredFloor(layer) && end.Point.DistanceTo(node.Point) <=
                    (target && !done ? GroundTarget.Radius : 1.35) && fix.Point.DistanceTo(end.Point) <= .2)
                {
                    Diagnostic?.Invoke(done ? "pot-local-three" : "pot-local-settled");
                    _bearing.Reset();
                    return;
                }
                fix = end;
                continue;
            }
            if (i == 16 || distance > prior + .3 || fix.Arrow is not double arrow) break;
            if (_bearing.Forward == null)
            {
                await CenterAsync(arrow);
                fix = await StablePotFixAsync(node.Point, movement, layer);
                continue;
            }
            var keys = DirectionKeys(SeatVision.AngleDifference(TargetHeading(fix.Point, node.Point), _bearing.Forward.Value));
            int pulse = (int)Math.Clamp((distance - .48) * 85, 35, 145);
            prior = distance;
            pressed = true;
            Diagnostic?.Invoke($"pot-local-step-{pulse}");
            Overlay?.Log($"就地回正 · 距节点 {distance:F2} 米");
            movement.Hold(keys.First, keys.Second, false);
            try { await Task.Delay(pulse, _ct); }
            finally { movement.Stop(); }
            fix = await StablePotFixAsync(node.Point, movement, layer);
        }
        throw new NavigationFailure("就地回正未确认停稳，重新测量当前位置。") { RetryMotion = true };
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
