using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

// Offline, from the shared BGI movement and action stream. No pose history, input
// device, controller or clock is available during conversion.
internal sealed class NavCompiler(NavAnchorCatalog catalog, NavSurface surface, float anchorTolerance)
{
    internal const float LandingRadiusLimit = .10f;

    // The radius of a single triangle cannot describe a landing near a seam.
    // Build a conservative union of supported disks before reading any fixes.
    // Every centre is connected directly to the original anchor by a swept,
    // step-free ground path. No disconnected floor or gap may seed another disk.
    internal static ImmutableArray<NavLandingDisk> LandingArea(NavSurface surface, Vector3 anchor)
    {
        const float spacing = .05f, extent = .8f;
        var disks = ImmutableArray.CreateBuilder<NavLandingDisk>();
        for (int y = -16; y <= 16; y++)
        for (int x = -16; x <= 16; x++)
        {
            var d = new Vector2(x * spacing, y * spacing);
            float length = d.Length();
            if (length == 0 || length >= extent) continue;
            var goal = new Vector2(anchor.X, anchor.Y) + d;
            try
            {
                var end = surface.Trace(anchor, goal)[^1];
                if (end.X != goal.X || end.Y != goal.Y) continue;
                float clearance = surface.VerifiedLandingRadius(end, Math.Min(spacing, extent - length));
                if (clearance > 0) disks.Add(new(end, clearance));
            }
            catch (Exception ex) when (ex is InvalidDataException or NavCollisionException or NotSupportedException)
            { /* Uncovered patches stay outside the union. */ }
        }
        return disks.ToImmutable();
    }
    internal NavRoute Compile(SeatWaypoint[] nodes, CancellationToken ct = default)
    {
        if (nodes.Length == 0 || nodes[0].Type != "teleport")
            throw new InvalidDataException("缺少起始传送点。");
        if (!(anchorTolerance >= 0) || !float.IsFinite(anchorTolerance))
            throw new ArgumentOutOfRangeException(nameof(anchorTolerance));
        var sections = ImmutableArray.CreateBuilder<NavSectionResult>();
        for (int first = 0, end; first < nodes.Length; first = end)
        {
            ct.ThrowIfCancellationRequested();
            end = first + 1;
            while (end < nodes.Length && nodes[end].Type != "teleport") end++;
            sections.Add(CompileSection(nodes, first, end, ct));
        }
        return new(sections.ToImmutable());
    }

    private NavSectionResult CompileSection(SeatWaypoint[] nodes, int first, int end, CancellationToken ct)
    {
        var tp = nodes[first];
        var node = tp;
        var legs = ImmutableArray.CreateBuilder<NavLeg>();
        Vector3? arrival = null, anchor = null, last = null;
        float landingRadius = 0;
        ImmutableArray<NavLandingDisk> area = [];
        NavSection? Snapshot() => anchor is { } a ? new(tp.Id, a, legs.ToImmutable())
            { VerifiedLandingRadius = landingRadius, LandingArea = area } : null;
        string stage = "anchor";
        NavSection? confirmed = null;
        NavBreak? assumption = null, failure = null;
        try
        {
            arrival = catalog.Resolve(tp);
            var point = NavAnchorSupport.Resolve(surface, arrival.Value, anchorTolerance);
            landingRadius = surface.VerifiedLandingRadius(point, LandingRadiusLimit);
            area = LandingArea(surface, point);
            anchor = last = point;
            stage = "movement-policy";
            if (nodes[0].MavuikaTravel || nodes[0].TravelInterrupt != null)
                throw new NotSupportedException("特殊赶路策略尚未建立三维模型。");
            for (int i = first + 1; i < end;)
            {
                ct.ThrowIfCancellationRequested();
                node = nodes[i];
                int after = GroupEnd(nodes, i, end);
                var group = nodes[i..after];
                var next = after < end ? nodes[after] : null;
                stage = node.Type == "orientation" ? "orientation" : node.Mode;
                var candidate = BuildGroup(surface, group, next, point, ct);
                stage = "verification";
                NavVerifier.CheckGroup(surface, point, group, next, candidate);
                if (assumption == null && candidate.FirstOrDefault(l => l.Uncertainty != null) is { } trial)
                {
                    confirmed = Snapshot();
                    assumption = new(tp.Id, node.Id, "uncalibrated", node.Mode, node.Action,
                        point, trial.Uncertainty!);
                }
                legs.AddRange(candidate);
                last = point = candidate[^1].Points[^1];
                i = after;
            }
        }
        catch (Exception error) when (IsBreak(error))
        {
            failure = new(tp.Id, node.Id, stage, node.Mode, node.Action, last,
                error.Message, (error as NavCollisionException)?.Hit)
                { EncounteredAt = error.Data["NavAirNodeId"] is int at ? at : node.Id };
        }
        return assumption == null ? new(tp.Id, arrival, Snapshot(), failure) :
            new(tp.Id, arrival, confirmed, assumption) { Diagnostic = Snapshot(), DiagnosticBreak = failure };
    }

    internal static bool IsBreak(Exception e) =>
        e is NavCollisionException or InvalidDataException or NotSupportedException;

    internal static bool AirbornePlan(SeatWaypoint n) =>
        n.Type is "path" or "target" && n.Mode is "jump" or "fly";

    // Consecutive gliding targets share one velocity and stamina history.
    internal static int GroupEnd(SeatWaypoint[] nodes, int i, int end)
    {
        int j = i + 1;
        if (AirbornePlan(nodes[i]) && nodes[i].Mode == "fly")
            while (j < end && nodes[j - 1].Action != "stop_flying" &&
                AirbornePlan(nodes[j]) && nodes[j].Mode == "fly") j++;
        return j;
    }

    internal static NavLeg[] BuildGroup(NavSurface map, SeatWaypoint[] group, SeatWaypoint? next,
        Vector3 from, CancellationToken ct = default, Vector2? contact = null, Vector2? firstContact = null)
    {
        var node = group[0];
        var plan = NavActions.Read(node, next);
        if (AirbornePlan(node) && plan.Moves)
            return [.. NavAir.Build(map, group, from, next, contact, firstContact)];
        if (node.Type == "path" && NavApproach.Plain(node) &&
            plan.After is [{ Command.Name: "attack" or "bgi-attack" }])
        {
            try { return [.. NavFall.BuildAttack(map, node, next, from, contact ?? Target(node))]; }
            catch (NotSupportedException) { /* A grounded attack still needs a full surface proof. */ }
        }
        List<NavLeg> result = [];
        if (plan.Moves)
        {
            if (node.Mode == "climb")
            {
                if (node.Curve != null || node.Corridor != null)
                    throw new NotSupportedException("攀爬尚未覆盖指定曲线或走廊。");
                result.AddRange(NavClimb.Build(map, node.Id, from, contact ?? Target(node), Target(node)));
            }
            else if (node.Mode is "walk" or "run" or "dash")
            {
                var p = from;
                foreach (var target in GroundProjection(node, from, contact))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Horizontal(p) == target) continue;
                    try
                    {
                        result.AddRange(NavFall.Build(map, node.Id, p, target, node.Mode,
                            preciseTarget: node.Type == "target" && target == (contact ?? Target(node)),
                            stopCenter: Target(node)));
                    }
                    catch (NavCollisionException hit) when (NavApproach.Plain(node))
                    {
                        try { result.AddRange(NavSlide.Build(map, node, p, target, hit)); }
                        catch (NavCollisionException)
                        {
                            try { result.AddRange(NavLowLedge.Build(map, node, p, target, hit)); }
                            catch (Exception e) when (IsBreak(e)) { throw hit; }
                        }
                    }
                    p = result[^1].Points[^1];
                }
                if (result.Count == 0) result.Add(new(node.Id, NavMotion.Ground, [from, from]));
            }
            else throw new NotSupportedException($"尚未覆盖移动模式 {node.Mode}。");
            from = result[^1].Points[^1];
        }
        result.AddRange(NavScript.Build(map, node, next, from));
        return [.. result];
    }

    internal static Vector2 Horizontal(Vector3 p) => new(p.X, p.Y);
    internal static Vector2 Target(SeatWaypoint node) => new((float)node.Point.X, (float)node.Point.Y);

    internal static IEnumerable<Vector2> GroundProjection(SeatWaypoint node, Vector3 start, Vector2? contact = null)
    {
        if (contact is { } point)
        {
            if (!NavApproach.Plain(node))
                throw new InvalidDataException("指定曲线、走廊或其他动作不能改用接近区间。");
            yield return point;
            yield break;
        }
        var curve = node.GroundPath(new(start.X, start.Y), out _);
        if (curve != null)
            foreach (var sample in curve.Samples.Skip(1))
                yield return new((float)sample.X, (float)sample.Y);
        yield return Target(node);
    }
}
