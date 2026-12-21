using System.Numerics;

namespace SoulLink.CoopSeat;

// Grounded commands only. A command's interval may cover several supports.
// Keep its source index on every part, including waits while W is held.
internal static class NavScript
{
    // Diagnostic horizontal speeds, not character stats. Independent V28
    // non-scripted Normal XY windows (300–400 ms, non-predicted, moving
    // towards the goal) gave medians 5.718 m/s (68 ordinary windows) and
    // 8.146 m/s (25 long dash windows). This does not calibrate acceleration,
    // key-up coasting, stamina, or the response to a particular dash press.
    private const float ForwardSpeed = 5.72f, DashSpeed = 8.15f;
    private const string PaceUnknown = "接地脚本使用标称速度，起步、冲刺及松键惯性未标定。";
    private const string SkillUnknown = "只记录通用接地操作的输入时序，普攻及战技实际位移未标定。";

    private readonly record struct Cue(NavMotion Motion, int? Index, SeatCommand? Command, int? DurationMs,
        Vector2? Destination, string? Uncertainty, bool AvatarBranchOnly = false);

    // Interpret only explicit inputs. The direction of W is known after a
    // face instruction. An incoming path tangent alone is not a camera bearing.
    private static IEnumerable<Cue> Timeline(SeatWaypoint node, SeatWaypoint? next, Vector3 from)
    {
        var plan = NavActions.Read(node, next);
        if (!plan.Moves && node.Type != "orientation" || node.Action is not ("" or "log_output" or "combat_script"))
            throw new NotSupportedException($"节点 {node.Id} 不属于接地脚本。");
        int index = 0;
        foreach (var e in plan.BeforeFacing)
            yield return new(NavMotion.Wait, index++, e.Command, e.DurationMs, null, null);
        Vector2 xy = new(from.X, from.Y);
        Vector2? forward = null;
        if (node.Type == "orientation")
        {
            Vector2 delta = new Vector2((float)node.Point.X, (float)node.Point.Y) - xy;
            if (delta.Length() > 1.3f) forward = Vector2.Normalize(delta);
            else if (node.Action != "log_output" || next is not { Type: "path", Action: "", SyncPoint: "" }
                || next.Point != node.Point || node.SyncPoint != "")
                throw new NotSupportedException($"节点 {node.Id} 的朝向参考点过近。");
            // FaceAsync followed by OrientationSettleMs. The special direct
            // glide branch waits before facing and omits this settle.
            yield return new(NavMotion.Face, null, null,
                !plan.WaitBeforeFacing && node.Action == "combat_script" ? 500 : null, null, null);
        }

        if (plan.SkippedAvatarBranch)
        {
            // The original executor retains the named strategy. Record its
            // boundary without inventing a key, time interval or motion.
            yield return new(NavMotion.Interact, index, null, 0, null, null, AvatarBranchOnly: true);
            yield break;
        }

        bool held = false, usedSkill = false, moved = false;
        foreach (var e in plan.After)
        {
            var c = e.Command;
            int ms = e.DurationMs;
            bool move = false, dash = false;
            switch (c)
            {
                case { Name: "wait" }:
                    move = held;
                    break;
                case { Name: "keydown", Key: "W" }:
                    held = true;
                    break;
                case { Name: "keyup", Key: "W" }:
                    held = false;
                    break;
                case { Name: "keypress", Key: "W" }:
                    ms = held ? 0 : 32; // GameWindow.Press ignores an already held key.
                    move = !held;
                    break;
                case { Name: "hold", Key: "W" }:
                    move = true;
                    held = false;
                    break;
                case { Name: "mousehold" or "click", Key: "right" } when held:
                    if (c.Name == "click") ms = 65;
                    move = dash = true;
                    break;
                case { Name: "bgi-attack" or "attack", Key: "", A: >= 0 and <= 10000 }
                     or { Name: "keypress", Key: "E" }
                    when !held && (node.Type == "target" ||
                        node.Type == "path" && c.Name is "attack" or "bgi-attack") && !moved:
                    // ExecuteAsync and ExecutionCommands both include the
                    // click at t=0 and the interval after the last click.
                    ms = c.Name == "keypress" ? 32 : (c.A / 200 + 1) * 200;
                    usedSkill = true;
                    break;
                default:
                    throw new NotSupportedException($"节点 {node.Id} 未建立接地动作 {index} ({c.Name} {c.Key}) 的空间模型。");
            }

            Vector2? target = null;
            if (move)
            {
                if (forward is not { } axis || ms <= 0 || usedSkill)
                    throw new NotSupportedException($"节点 {node.Id} 未确认脚本移动的起点、朝向或时长。");
                xy += axis * ((dash ? DashSpeed : ForwardSpeed) * ms / 1000f);
                target = xy;
                moved = true;
            }
            var motion = move ? NavMotion.Ground : e.Kind == NavActionKind.Wait ? NavMotion.Wait : NavMotion.Interact;
            yield return new(motion, index++, c, ms, target, moved ? PaceUnknown : usedSkill ? SkillUnknown : null);
        }
        if (held) throw new NotSupportedException($"节点 {node.Id} 的 W 释放或跨节点交接尚未验证。");
    }

    internal static IReadOnlyList<NavLeg> Build(NavSurface map, SeatWaypoint node, SeatWaypoint? next,
        Vector3 from)
    {
        List<NavLeg> result = [];
        var foot = from;
        map.CheckGround(foot, foot);
        foreach (var cue in Timeline(node, next, from))
        {
            if (cue.Destination is not { } target)
            {
                result.Add(new(node.Id, cue.Motion, [foot, foot])
                {
                    ActionIndex = cue.Index, Command = cue.Command,
                    DurationMs = cue.DurationMs, Uncertainty = cue.Uncertainty, AvatarBranchOnly = cue.AvatarBranchOnly
                });
                continue;
            }
            var path = NavGround.Build(map, node.Id, foot, target);
            var start = XY(foot);
            int elapsed = 0;
            foreach (var piece in path)
            {
                foot = piece.Points[^1];
                int until = Elapsed(cue.DurationMs!.Value, start, target, XY(foot));
                result.Add(piece with
                {
                    ActionIndex = cue.Index, Command = cue.Command,
                    DurationMs = until - elapsed, Uncertainty = cue.Uncertainty
                });
                elapsed = until;
            }
            if (XY(foot) != target || elapsed != cue.DurationMs)
                throw new InvalidDataException($"节点 {node.Id} 的脚本移动未到达指定进度。");
        }
        return result;
    }

    // Validate saved geometry directly. Do not call Build or Trace here.
    internal static void Check(NavSurface map, SeatWaypoint node, SeatWaypoint? next, Vector3 from,
        IReadOnlyList<NavLeg> saved)
    {
        int cursor = 0;
        var foot = from;
        map.CheckGround(foot, foot);
        InvalidDataException Invalid() => new($"节点 {node.Id} 的脚本、时序或支撑不连续。");
        foreach (var cue in Timeline(node, next, from))
        {
            var start = XY(foot);
            int elapsed = 0;
            double progress = 0;
            do
            {
                if (cursor >= saved.Count || saved[cursor++] is not { } leg ||
                    leg.NodeId != node.Id || leg.Command != cue.Command || leg.ActionIndex != cue.Index ||
                    leg.Uncertainty != cue.Uncertainty || leg.AvatarBranchOnly != cue.AvatarBranchOnly ||
                    leg.Air != null || leg.Climb != null ||
                    leg.Points.IsDefaultOrEmpty || leg.Points.Length < 2 || leg.Points[0] != foot)
                    throw Invalid();
                if (cue.Destination is not { } target)
                {
                    if (leg.Motion != cue.Motion || leg.DurationMs != cue.DurationMs ||
                        leg.Points.Length != 2 || leg.Points[1] != foot) throw Invalid();
                    break;
                }
                if (leg.Motion is not (NavMotion.Ground or NavMotion.Step)) throw Invalid();
                NavGround.Check(map, leg);
                double dx = (double)target.X - start.X, dy = (double)target.Y - start.Y;
                double length2 = dx * dx + dy * dy;
                foreach (var p in leg.Points.AsSpan(1..))
                {
                    double x = (double)p.X - start.X, y = (double)p.Y - start.Y;
                    double dot = x * dx + y * dy;
                    // Only allow float storage error perpendicular to the
                    // intended direction. Every edge still receives a sweep.
                    if (!(dot >= progress && dot <= length2 &&
                        Math.Abs(x * dy - y * dx) <= .001 * Math.Sqrt(length2))) throw Invalid();
                    progress = dot;
                }
                if (leg.Points[^1] == foot) throw Invalid();
                foot = leg.Points[^1];
                int until = Elapsed(cue.DurationMs!.Value, start, target, XY(foot));
                if (leg.DurationMs != until - elapsed) throw Invalid();
                elapsed = until;
            } while (cursor < saved.Count && saved[cursor]?.ActionIndex == cue.Index);
            if (cue.Destination is { } end && (XY(foot) != end || elapsed != cue.DurationMs)) throw Invalid();
        }
        if (cursor != saved.Count) throw Invalid();
    }

    private static Vector2 XY(Vector3 p) => new(p.X, p.Y);
    private static int Elapsed(int duration, Vector2 start, Vector2 target, Vector2 p)
    {
        if (start == target) throw new InvalidDataException("脚本移动低于坐标精度。");
        if (target == p) return duration;
        float t = Vector2.Dot(p - start, target - start) / Vector2.DistanceSquared(target, start);
        return (int)MathF.Round(Math.Clamp(t, 0, 1) * duration);
    }
}
