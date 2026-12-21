using System.Numerics;

namespace SoulLink.CoopSeat;

internal static class NavMatcherTests
{
    internal static void Run()
    {
        var start = new Vector3(0, 0, 8);
        var top = new Vector3(4, 0, 11);
        var slope = new NavSection(10, start, [
            new(20, NavMotion.Ground, [start, new(2, 0, 9.5f), top]),
            new(42, NavMotion.Wait, [top, top]),
            new(75, NavMotion.Ground, [top, new(14, 0, 11)])]);
        var a = new NavMatcher(slope, 10, .1f);
        var b = new NavMatcher(slope with { VerifiedLandingRadius = .2f }, 10, .1f);
        Check(a.Observe(20, Vector2.Zero, 0).State == NavMatchState.Lost, "尚未核实传送");
        Check(a.Observe(10, new(.1f, 0), 1).Position == null, "未核实落地区");
        Check(b.Observe(10, new(.1f, 0), 0).Position == start, "同层落点偏移");
        Check(a.Observe(10, Vector2.Zero, 2).Position == start, "锚点");
        var mid = a.Observe(20, new(1, 0), 300);
        Check(mid.Position == new Vector3(1, 0, 8.75f) && mid.Fraction == .5f &&
              mid.LegIndex == 0 && mid.EdgeIndex == 0 && mid.Direction?.Z > 0, "同一曲线参数");
        Check(a.Observe(20, new(4, 0), 300).State == NavMatchState.Stale &&
              a.Observe(20, new(0, 0), 299).State == NavMatchState.Stale && a.LastTrusted == mid, "重复与倒序");
        Check(a.Observe(20, new(4, 0), 301) is
            { State: NavMatchState.Lost, Reason: NavMatchReason.OutsideProgressWindow } && a.LastTrusted == mid, "瞬移");
        Check(a.Observe(20, new(1, 7), 302) is
            { State: NavMatchState.Lost, Reason: NavMatchReason.OutsideLocalProjection } &&
              a.LastTrusted == mid, "偏离与进度不符必须分开诊断");
        Check(a.Observe(20, new(2, 0), 500) is { State: NavMatchState.Recovered, BreakBefore: true },
            "相邻端点恢复");
        Check(a.Observe(20, new(1.9f, 0), 550).Position?.X < 2, "小幅回退");
        Check(b.LastTrusted?.Position == start && b.Observe(20, new(2, 0), 500).Position?.Z == 9.5f,
            "不同账号及采样率");
        Check(a.Observe(20, new(4, 0), 1000).Position == top, "坡顶");
        Check(a.Observe(75, new(5, 0), 1200).Position == null, "不得跳过等待节点");
        Check(a.Observe(42, new(4, 0), 1400).Position == top, "原地等待");
        Check(a.Observe(75, new(6, 0), 2000, 4000).State == NavMatchState.Stale, "过期");
        Check(a.Observe(75, new(6, 0), 4001) is { State: NavMatchState.Recovered, BreakBefore: true },
            "失联后保留断点");
        a.Reset();
        Check(a.LastTrusted == null && a.Observe(75, new(6, 0), 4002).Position == null &&
              a.Observe(10, Vector2.Zero, 4003) is { BreakBefore: true, Position.Z: 8 }, "传送清零");

        var ending = new NavMatcher(new NavSection(10, start, [
            new(20, NavMotion.Ground, [start, top]),
            new(20, NavMotion.Wait, [top, top]) { DurationMs = 500 }]), 10, .1f);
        ending.Observe(10, Vector2.Zero, 0);
        Check(ending.Observe(20, new(3.95f, 0), 600) is { LegIndex: 0, Position.X: < 4 } &&
              ending.Observe(20, new(4, 0), 750).LegIndex == 0 &&
              ending.Observe(20, new(4, 0), 1300).LegIndex == 0, "同节点的 XY 不能证明已经开始等待");

        // One BGI node, two projected flights, a shared vertex at the turn.
        var stair = new NavSection(10, start, [
            new(20, NavMotion.Ground, [start, top, new(0, 0, 14)])]);
        var stairs = new NavMatcher(stair, 6, .05f);
        stairs.Observe(10, Vector2.Zero, 0);
        Check(stairs.Observe(20, new(2, 0), 500).Position?.Z == 9.5f, "折返前下层");
        Check(stairs.Observe(20, null, 600).State == NavMatchState.Lost, "平台前中断");
        Check(stairs.Observe(20, new(2, 0), 3000) is
              { State: NavMatchState.Pending, Position: null, MinZ: 9.5f, MaxZ: 12.5f }, "恢复时禁止跨层");
        Check(stairs.Observe(20, new(4, 0), 3500).Position == top, "转角确认");
        Check(stairs.Observe(20, new(2, 0), 4000).Position?.Z == 12.5f, "折返后上层");

        var landing = new Vector3(4, 2, 11);
        var corners = new NavMatcher(new NavSection(10, start, [
            new(20, NavMotion.Ground, [start, top]),
            new(20, NavMotion.Ground, [top, landing]),
            new(20, NavMotion.Ground, [landing, new(0, 2, 14)])]), 10, .05f);
        corners.Observe(10, Vector2.Zero, 0);
        Check(corners.Observe(20, new(4, 2), 1000).Position == null, "禁止跳过平台入口");
        Check(corners.Observe(20, new(4, 0), 2000).Position == top &&
              corners.Observe(20, new(4, 2), 2500).Position == landing &&
              corners.Observe(20, new(2, 2), 3000).Position?.Z == 12.5f, "先进入平台再折返");

        var wall = start + new Vector3(0, 0, 6);
        var climb = new NavSection(10, start, [
            new(20, NavMotion.Climb, [start, wall]),
            new(30, NavMotion.Vault, [wall, wall + Vector3.UnitX])]);
        var vertical = new NavMatcher(climb, 8, .05f);
        vertical.Observe(10, Vector2.Zero, 0);
        Check(vertical.Observe(20, Vector2.Zero, 100) is
            { State: NavMatchState.Pending, Position: null, MinZ: 8, MaxZ: 14 }, "墙面高度范围");
        Check(vertical.Observe(30, Vector2.Zero, 8000).Position == null &&
            vertical.LastTrusted?.Position == start, "切换节点和时间不能证明翻越");
        Check(vertical.Observe(30, Vector2.UnitX, 8500) is
            { State: NavMatchState.Recovered, BreakBefore: true, Position.Z: 14 }, "翻越后确认");
    }

    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidDataException($"三维定位回放失败 · {name}");
    }
}
