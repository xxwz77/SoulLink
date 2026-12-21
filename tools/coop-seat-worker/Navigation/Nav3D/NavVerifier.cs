using System.Numerics;
using static SoulLink.CoopSeat.NavCompiler;

namespace SoulLink.CoopSeat;

// Read the saved edges and input constraints. Never fill a gap, reposition a
// vertex or silently promote a diagnostic branch to a confirmed prefix.
internal static class NavVerifier
{
    internal static void CheckComplete(NavRoute saved, SeatWaypoint[] nodes,
        NavAnchorCatalog catalog, NavSurface surface, float tolerance)
    {
        if (!saved.GroundGeometryComplete) throw new InvalidDataException("不能将诊断前缀作为完整路线。");
        CheckPrefixes(saved, nodes, catalog, surface, tolerance);
    }

    internal static void CheckPrefixes(NavRoute saved, SeatWaypoint[] nodes,
        NavAnchorCatalog catalog, NavSurface surface, float tolerance)
    {
        if (nodes.Length == 0 || saved.Sections.IsDefaultOrEmpty)
            throw new InvalidDataException("没有可复验的传送区段。");
        int index = 0;
        foreach (var result in saved.Sections)
        {
            if (index >= nodes.Length || nodes[index].Type != "teleport" || result.TeleportNodeId != nodes[index].Id)
                throw new InvalidDataException("传送区段缺失或顺序错误。");
            int end = index + 1;
            while (end < nodes.Length && nodes[end].Type != "teleport") end++;
            CheckSection(result.Geometry, result.Failure, false);
            if (result.Diagnostic is { } trial)
            {
                if (result.Geometry is not { } confirmed || result.Failure is not { Stage: "uncalibrated" } ||
                    trial.Legs.IsDefault || trial.Legs.Length <= confirmed.Legs.Length ||
                    !trial.Legs.Skip(confirmed.Legs.Length).Any(l => l.Uncertainty != null))
                    throw new InvalidDataException("诊断轨迹缺少已核实前缀或不确定性。");
                CheckSection(trial, result.DiagnosticBreak, true);
            }
            else if (result.DiagnosticBreak != null || result.Failure?.Stage == "uncalibrated")
                throw new InvalidDataException("缺少诊断轨迹。");
            index = end;

            void CheckSection(NavSection? section, NavBreak? failure, bool diagnostic)
            {
                int stop = failure == null ? end :
                    Array.FindIndex(nodes, index, end - index, n => n.Id == failure.NodeId);
                if (stop < index || failure != null && (failure.TeleportNodeId != result.TeleportNodeId ||
                    failure.Mode != nodes[stop].Mode || failure.Action != nodes[stop].Action ||
                    !nodes[stop..GroupEnd(nodes, stop, end)].Any(n => n.Id == failure.EncounteredAt)))
                    throw new InvalidDataException("首断不在原传送区段内或动作不一致。");
                if (section == null)
                {
                    if (stop != index || failure?.LastChecked != null)
                        throw new InvalidDataException("无支撑锚点却存在已验证前缀。");
                    return;
                }
                if (section.Legs.IsDefault || section.TeleportNodeId != nodes[index].Id ||
                    (nodes[0].MavuikaTravel || nodes[0].TravelInterrupt != null) && stop != index)
                    throw new InvalidDataException("缺少可复验的标准路线。");
                var arrival = catalog.Resolve(nodes[index]);
                if (arrival != result.Arrival || section.Anchor != NavAnchorSupport.Resolve(surface, arrival, tolerance) ||
                    section.VerifiedLandingRadius != surface.VerifiedLandingRadius(section.Anchor, LandingRadiusLimit) ||
                    section.LandingArea.IsDefault ||
                    !section.LandingArea.SequenceEqual(NavCompiler.LandingArea(surface, section.Anchor)))
                    throw new InvalidDataException("落点与原传送设施或实际支撑不一致。");
                Vector3 foot = section.Anchor;
                int cursor = 0;
                for (int i = index + 1; i < stop;)
                {
                    int after = GroupEnd(nodes, i, end);
                    if (after > stop) throw new InvalidDataException("不能截断连续空中动作。");
                    int begin = cursor;
                    for (int j = i; j < after; j++)
                    {
                        int at = cursor;
                        while (cursor < section.Legs.Length && section.Legs[cursor].NodeId == nodes[j].Id) cursor++;
                        if (cursor == at) throw new InvalidDataException($"遗漏原节点 {nodes[j].Id}。");
                    }
                    var group = section.Legs[begin..cursor].ToArray();
                    if (!diagnostic && group.Any(l => l.Uncertainty != null))
                        throw new InvalidDataException("已验证区段含未标定动作。");
                    CheckGroup(surface, foot, nodes[i..after], after < end ? nodes[after] : null, group);
                    foot = group[^1].Points[^1];
                    i = after;
                }
                if (cursor != section.Legs.Length || failure != null && failure.LastChecked != foot)
                    throw new InvalidDataException("多余动作或中断位置与已验证前缀不符。");
            }
        }
        if (index != nodes.Length) throw new InvalidDataException("传送区段未覆盖整条路线。");
    }

    internal static void CheckGroup(NavSurface map, Vector3 start, SeatWaypoint[] group,
        SeatWaypoint? next, NavLeg[] legs, Vector2? contact = null, Vector2? firstContact = null)
    {
        var node = group[0];
        var foot = start;
        int g = 0;
        foreach (var leg in legs)
        {
            if (leg.NodeId != group[g].Id) g++;
            if (g >= group.Length || leg.NodeId != group[g].Id || leg.DurationMs is < 0 || leg.Points.IsDefaultOrEmpty ||
                leg.Slide != null && (leg != legs[0] || !NavApproach.Plain(node)) ||
                leg.AvatarBranchOnly && (leg.Motion != NavMotion.Interact || leg.Command != null ||
                    leg.Points.Any(p => p != foot)) ||
                leg.Points.Length < 2 || leg.Points[0] != foot ||
                leg.Points.Any(p => !float.IsFinite(p.LengthSquared())))
                throw new InvalidDataException($"节点 {node.Id} 轨迹、时序或动作接续错误。");
            foot = leg.Points[^1];
        }
        if (legs.Length == 0 || g != group.Length - 1 || legs[0].NodeId != node.Id)
            throw new InvalidDataException($"节点 {node.Id} 轨迹为空或未覆盖所有输入。");
        var plan = NavActions.Read(node, next);
        if (legs.Any(l => l.Air?.Trigger == "attack"))
        {
            NavFall.CheckAttack(map, node, next, start, contact ?? Target(node), legs);
            return;
        }
        if (AirbornePlan(node) && plan.Moves)
        {
            NavAir.Check(map, group, start, legs, next, contact, firstContact);
            return;
        }
        int count = 0;
        foot = start;
        if (plan.Moves)
        {
            while (count < legs.Length && legs[count].ActionIndex == null && legs[count].Motion != NavMotion.Face)
                count++;
            if (count == 0) throw new InvalidDataException($"节点 {node.Id} 缺少移动段。");
            if (legs[0].Slide != null)
                NavSlide.Check(map, node, start, contact ?? Target(node), legs[..count]);
            else if (legs.Take(count).Any(NavLowLedge.IsPull))
                NavLowLedge.Check(map, node, start, contact ?? Target(node), legs[..count]);
            else if (node.Mode == "climb" && node.Curve == null && node.Corridor == null)
                NavClimb.Check(map, node.Id, start, contact ?? Target(node), legs[..count], Target(node));
            else if (node.Mode is "walk" or "run" or "dash")
            {
                int cursor = 0;
                foreach (var target in GroundProjection(node, start, contact))
                {
                    if (Horizontal(foot) == target) continue;
                    int begin = cursor;
                    while (cursor < count)
                    {
                        var edge = legs[cursor++];
                        if (Horizontal(edge.Points[^1]) == target && edge.Air?.Exit is null or NavContact.Ground)
                            break;
                    }
                    NavFall.Check(map, node.Id, foot, target, node.Mode, legs[begin..cursor],
                        preciseTarget: node.Type == "target" && target == (contact ?? Target(node)),
                        stopCenter: Target(node));
                    foot = legs[cursor - 1].Points[^1];
                }
                if (cursor == 0 && count == 1 && legs[0].Motion == NavMotion.Ground)
                {
                    NavFall.Check(map, node.Id, start, contact ?? Target(node), node.Mode, legs[..1]);
                    cursor = 1;
                }
                if (cursor != count) throw new InvalidDataException("到点后出现多余路径。");
            }
            else throw new NotSupportedException("未支持的原路径约束。");
            foot = legs[count - 1].Points[^1];
        }
        NavScript.Check(map, node, next, foot, legs[count..]);
    }
}
