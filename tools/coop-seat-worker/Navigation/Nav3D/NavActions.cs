using System.Collections.Immutable;

namespace SoulLink.CoopSeat;

// Authored inputs only. Neither a mode nor a key changes the support, velocity
// or position. The geometry solver must establish those at each input edge.
internal enum NavActionKind { Script, Wait, KeyDown, KeyUp, KeyPress, Hold, StopFlying }
internal readonly record struct NavActionEvent(NavActionKind Kind, int DurationMs, SeatCommand Command);

internal sealed record NavActionPlan(int NodeId, string Type, string Mode, string Action, string SyncPoint,
    ImmutableArray<NavActionEvent> BeforeFacing, ImmutableArray<NavActionEvent> After,
    bool SkippedAvatarBranch, NavLanding? Landing)
{
    // Identifies an incoming movement constraint, not evidence of displacement.
    // A same-point wait still needs the correct support at its destination.
    internal bool Moves => Type is "path" or "target" && Action != "up_down_grab_leaf";
    internal bool WaitBeforeFacing => !BeforeFacing.IsEmpty;
}

// LandAsync only enters this branch under its motion guard. A Normal indicator
// can also mean free fall. It does not prove ground contact. Conditional retries
// and the eventual first contact must not be scheduled as known inputs.
internal readonly record struct NavLanding(int? DelayMs, bool FollowedByGround)
{
    internal ImmutableArray<SeatCommand> InitialInputs(SeatMotion indicator, bool hasController)
    {
        if (indicator != SeatMotion.Flying &&
            !(indicator == SeatMotion.Normal && hasController && FollowedByGround))
            return [];
        SeatCommand plunge = new("mousehold", "left", 65);
        if (DelayMs is not int delay) return [plunge];
        return [new("keypress", "SPACE"), new("wait", A: delay),
            new("keypress", "SPACE"), new("wait", A: 300), plunge];
    }
}

internal enum NavContact { Unknown, Ground, Air, Glide, Climb }
internal enum NavSpaceEffect { None, Jump, OpenWings, CloseWings, ClimbJump, Unverified }
internal readonly record struct NavSpaceResult(bool Held, NavSpaceEffect Effect);

internal static class NavActions
{
    // The offline file parser uses the empty avatar. If a caller supplies a
    // node already specialised for an executor, recover the same common input
    // stream from the preserved strategy, without mutating the executor node.
    internal static NavActionPlan Read(SeatWaypoint node, SeatWaypoint? next = null)
    {
        var commands = node is { Action: "combat_script", Strategy: { } raw }
            ? SeatRoute.Compile(raw, "", file: true) : node.Commands;
        bool skipped = node.Action == "combat_script" && node.Strategy != null && commands.Count == 0;
        NavLanding? landing = null;
        var events = ImmutableArray.CreateBuilder<NavActionEvent>();
        if (node.Action == "stop_flying")
        {
            if (node.Mode != "fly" || node.Type is not ("path" or "target") ||
                node.LandingDelay is < 0 or > 10000 || node.Commands.Count != 0)
                throw new InvalidDataException($"节点 {node.Id} 的收翼动作无效。");
            int? delay = node.LandingDelaySpecified || node.LandingDelay > 0 ? node.LandingDelay : null;
            landing = new NavLanding(delay, !node.DirectGlide &&
                next is { Type: "path" or "target", Mode: "walk" or "run" or "dash" });
            events.Add(new(NavActionKind.StopFlying, 0, new("stop_flying")));
        }
        else
        {
            foreach (var command in commands) events.Add(Describe(command));
            if (events.Count == 0 && !skipped && node.Action is not ("" or "force_tp" or "log_output"))
                throw new NotSupportedException($"节点 {node.Id} 缺少动作 {node.Action} 的解析结果。");
        }

        bool waitFirst = node is { Type: "orientation", SyncPoint: "" } && commands is [{ Name: "wait" }] &&
            next is { DirectGlide: true } && next.Point == node.Point;
        return new(node.Id, node.Type, node.Mode, node.Action, node.SyncPoint,
            waitFirst ? events.ToImmutable() : [], waitFirst ? [] : events.ToImmutable(), skipped, landing);
    }

    // DurationMs is an explicit wait or hold only. Other operations retain
    // their raw arguments, including offsets, counts and conditional timeouts.
    private static NavActionEvent Describe(SeatCommand command)
    {
        var kind = command.Name switch
        {
            "wait" => NavActionKind.Wait,
            "keydown" => NavActionKind.KeyDown,
            "keyup" => NavActionKind.KeyUp,
            "keypress" => NavActionKind.KeyPress,
            "hold" => NavActionKind.Hold,
            _ => NavActionKind.Script
        };
        int duration = command.Name is "wait" or "hold" or "mousehold" or "bgi-charge" ? command.A : 0;
        if (duration < 0) throw new InvalidDataException("动作时长为负。");
        return new(kind, duration, command);
    }

    // A fresh physical press can mean jump, open wings, close wings or a
    // climbing jump. Press() on an already held key is ignored by GameWindow.
    // Keep this latch across commands and nodes until an actual release/reset.
    internal static NavSpaceResult Space(SeatCommand input, bool held, NavContact contact, bool canOpenWings)
    {
        if (input.Key != "SPACE") return new(held, NavSpaceEffect.None);
        if (input.Name == "keyup") return new(false, NavSpaceEffect.None);
        if (input.Name is not ("keydown" or "keypress" or "hold"))
            return new(held, NavSpaceEffect.Unverified);
        if (held) return new(input.Name != "hold", NavSpaceEffect.None);
        var effect = contact switch
        {
            NavContact.Ground => NavSpaceEffect.Jump,
            NavContact.Air when canOpenWings => NavSpaceEffect.OpenWings,
            NavContact.Glide => NavSpaceEffect.CloseWings,
            NavContact.Climb => NavSpaceEffect.ClimbJump,
            _ => NavSpaceEffect.Unverified
        };
        return new(input.Name == "keydown", effect);
    }
}
