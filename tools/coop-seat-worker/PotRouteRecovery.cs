namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal Func<CancellationToken, Task>? VerifyPotRestart { get; set; }
    internal Action<string>? PotRestartProgress { get; set; }

    // One instance per route. All indexes here count nodes, not authored IDs.
    // A new teleport changes where replay starts, never the route's retry budget.
    private sealed class PotRouteRecovery
    {
        internal const int MaxAttempts = 3;
        internal int Attempts { get; private set; }
        internal int Checkpoint { get; set; }
        internal int ReplayThrough { get; private set; }

        // BGI files compile dash as a timed right hold, other routes as a click.
        private static bool TravelScript(SeatWaypoint node) =>
            node is { Action: "combat_script", SyncPoint: "", Strategy: null, Commands.Count: > 0 } &&
            (node.Type == "orientation" || node.Commands.Any(c => c.Name != "wait")) &&
            node.Commands.All(c => c is { Name: "wait" or "moveby" } or
                { Name: "click" or "mousehold", Key: "right" } or
                { Name: "keydown" or "keyup" or "keypress" or "hold",
                    Key: "W" or "A" or "S" or "D" or "SPACE" or "SHIFT" or "CTRL" });

        // Strip completed work before rider selection, team lookup or command
        // compilation. Keep each authored leg, including the launch and landing.
        internal SeatWaypoint[] TravelNodes(SeatWaypoint[] route, int start)
        {
            var travel = (SeatWaypoint[])route.Clone();
            for (int i = start; i < ReplayThrough; ++i)
            {
                var node = route[i];
                if (node.Type == "teleport") continue;
                bool traversal = node.Action is "stop_flying" or "up_down_grab_leaf" ||
                    TravelScript(node) || node.Strategy == null && i + 1 < route.Length && IsTransform(node, route[i + 1]);
                travel[i] = node with
                {
                    Type = node.Type == "target" && !traversal && (node.SyncPoint.Length > 0 || node.Action.Length > 0)
                        ? "path" : node.Type,
                    Action = traversal || node.Action == "log_output" ? node.Action : "",
                    SyncPoint = "", Strategy = null, RouteLog = null,
                    Commands = traversal ? node.Commands : []
                };
            }
            return travel;
        }

        internal bool CanRestart(Exception error, bool traversing, bool scanning, CancellationToken ct,
            bool soloTeleport = false)
        {
            if (error is not NavigationFailure { CameraUnconfirmed: false } || ct.IsCancellationRequested || scanning ||
                Attempts >= MaxAttempts)
                return false;
            // Only a confirmed nearby revival can interrupt a pending solo teleport.
            // A slow or unconfirmed transition must never issue a second click.
            if (soloTeleport) return NavigationFailure.CanRetryAfterRevival(error);
            return traversing && Checkpoint > 0 &&
                (IsRecoverablePotMotion(error) || NavigationFailure.CanRetryAfterRevival(error));
        }

        internal async Task<int> RestartAsync(Func<CancellationToken, Task> verify, CancellationToken ct, int restart, int failed)
        {
            ct.ThrowIfCancellationRequested();
            await verify(ct);
            ct.ThrowIfCancellationRequested();
            Attempts++;
            // Failing again on the way back must not resurrect intermediate work.
            ReplayThrough = Math.Max(ReplayThrough, failed - 1);
            return restart - 1;
        }
    }
}

internal sealed partial class PotParty
{
    // Unlike initial preparation, recovery must never leave or reassemble a party.
    internal async Task VerifyPotRestartAsync(bool solo, string self, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (self.Length != 0) await VerifyRoundAccountAsync(self, ct);
        int player = await VerifyWorldAsync(ct);
        if (solo)
        {
            if (player != 0) throw RosterMismatch("单人调试期间进入联机世界，已停止重试。");
            return;
        }

        if (_round is not { } round || round.Self != self || player == 0 ||
            (player == 1) != (self == round.Host))
            throw RosterMismatch("重试前核对联机身份与本轮派单不符。");
        for (int check = 0; check < 2; check++)
        {
            var roster = await ReadRosterAsync(round, player, panelOpen: false, ct);
            if (roster != null)
            {
                if (!roster.SetEquals(round.Members))
                    throw RosterMismatch("重试前核对队伍成员与本轮派单不符。");
                return;
            }
            if (check == 0 && await VerifyWorldAsync(ct) != player)
                throw RosterMismatch("重试前联机身份已变化。");
        }
        throw RosterMismatch("重试前无法核实完整联机名单。");
    }
}
