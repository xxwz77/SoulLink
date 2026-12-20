namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Replay the actual route order without a game, map matcher, capture or input.
    internal static async Task VerifyPotRecoveryAsync(string folder)
    {
        static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (!ok) throw new InvalidDataException($"盗罐路线重试越过进度、重复动作或错误放行（第 {line} 行）。");
        }
        var turn = new NavigationFailure("大角度转向后未能确认镜头方向，已停止后续动作") { RetryMotion = true };
        var stuck = new NavigationFailure("移动无进展", stuck: true);
        var ct = CancellationToken.None;
        Require(PotMotionRetries == 3 && PotRouteRecovery.MaxAttempts == 3);
        foreach (var id in PotRoutes.Hashes.Keys)
        {
            var file = Directory.EnumerateFiles(folder, id + "*.json").Single();
            var route = SeatRoute.ReadFileRoute(File.ReadAllBytes(file), "茜特菈莉", out _);
            if (id == "08")
                foreach (int number in new[] { 6, 12 })
                    Require(route[number - 1] is { SyncPoint: "", Strategy: not null, Commands.Count: > 0 });
            foreach (bool? full in new bool?[] { null, false, true }) // solo, local, rotation
            {
                var baseline = await Trace(-1);
                for (int i = 1; i < route.Length; i++)
                {
                    if (route[i].Type == "teleport") continue;
                    Require((await Trace(i)).SequenceEqual(baseline));
                }

                async Task<List<string>> Trace(int failAt)
                {
                    var progress = new PotRouteRecovery();
                    var result = new List<string>();
                    var nodes = route;
                    int retries = 0, lastTeleport = -1;
                    for (int i = 0; i < route.Length;)
                    {
                        var node = nodes[i];
                        var original = route[i];
                        Require(node.Id == original.Id && node.Point == original.Point && node.Mode == original.Mode);
                        if (i < progress.ReplayThrough)
                        {
                            Require(!LootPoint(nodes, i) && node.SyncPoint == "" && node.Strategy == null);
                            if (original.Action == "stop_flying" || id == "07" && node.Id == 3 ||
                                id == "10" && node.Id is 13 or 14)
                                Require(node == original);
                            else if (node.Type != "teleport")
                                Require(node.Commands.Count == 0 && node.Action == "" &&
                                    (original.SyncPoint.Length == 0 || node.Type == "path"));
                        }
                        else Require(ReferenceEquals(node, original));

                        // Fail once much earlier during the return. The next pass
                        // must still run straight through to the original goal.
                        if (failAt >= 0 && retries < 3 && i == (retries == 1 ? lastTeleport + 1 : failAt))
                        {
                            var cause = node.Type == "orientation" ? turn : stuck;
                            Require(progress.CanRestart(cause, true, false, ct));
                            i = await progress.RestartAsync(_ => Task.CompletedTask, ct, progress.Checkpoint, i + 1);
                            nodes = progress.TravelNodes(route, i);
                            Require(i == lastTeleport && progress.Attempts == ++retries && progress.ReplayThrough == failAt);
                            continue;
                        }
                        if (full.HasValue && PotMeeting(route, i, full.Value, progress.ReplayThrough) is { } point)
                            result.Add(point);
                        if (node.Type == "teleport")
                        {
                            lastTeleport = i;
                            progress.Checkpoint = i + 1;
                        }
                        if (node.Strategy != null || node.SyncPoint.Length != 0) result.Add("action-" + node.Id);
                        if (LootPoint(nodes, i)) result.Add("loot-" + node.Id);
                        i++;
                    }
                    Require(retries == (failAt < 0 ? 0 : 3));
                    return result;
                }
            }
        }

        var guard = new PotRouteRecovery();
        Require(!guard.CanRestart(turn, true, false, ct));
        Require(!guard.CanRestart(turn, false, false, ct, soloTeleport: true));
        Require(guard.CanRestart(NavigationFailure.AfterRevival(), false, false, ct, soloTeleport: true));
        guard.Checkpoint = 1;
        Require(!guard.CanRestart(stuck, false, false, ct) && !guard.CanRestart(stuck, true, true, ct));
        Require(!guard.CanRestart(new TimeoutException(), true, false, ct));
        Require(!guard.CanRestart(new OperationCanceledException("取消", NavigationFailure.AfterRevival()), true, false, ct));
        var mismatch = new NavigationFailure("当前原神 UID 与本轮派单账号不符");
        Require(!guard.CanRestart(mismatch, true, false, ct));
        try { await guard.RestartAsync(_ => throw mismatch, ct, 1, 2); Require(false); }
        catch (NavigationFailure ex) when (ex == mismatch) { }
        using var cancel = new CancellationTokenSource();
        try
        {
            await guard.RestartAsync(_ => { cancel.Cancel(); return Task.CompletedTask; }, cancel.Token, 1, 2);
            Require(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Require(!guard.CanRestart(turn, true, false, cancel.Token) && guard.Attempts == 0);
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            Require(guard.CanRestart(turn, true, false, ct));
            await guard.RestartAsync(_ => Task.CompletedTask, ct, guard.Checkpoint, attempt * 2);
            guard.Checkpoint = attempt * 2 + 1;
            Require(guard.Attempts == attempt);
        }
        Require(!guard.CanRestart(turn, true, false, ct));
        Require(!guard.CanRestart(NavigationFailure.AfterRevival(), false, false, ct, soloTeleport: true));
    }
}
