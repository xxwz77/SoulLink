using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;
using SoulLink.CoopSeat;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRideRules
{
    private sealed class Guest
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Dispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile string State = "";
        internal bool Watch;
        internal int Sample;
        internal int LastReported = -1;
        internal readonly ConcurrentQueue<string> Pending = new();
        internal readonly System.Collections.Generic.HashSet<string> Observed = new();
    }

    private readonly ConcurrentDictionary<(Guid Ride, Guid Seat), Guest> guests = new();
    private volatile bool stopping;
    private bool GuestsBusy => guests.Values.Any(g => !g.End.Task.IsCompleted);
    private static IDesktopTaskModule? Engine => DesktopPlugins.GetActive("game-automation") as IDesktopTaskModule;
    internal static bool EngineAvailable => Engine != null;
    internal static bool IndependentGuestEngineAvailable =>
        Engine is { } engine && SupportsCapability(engine, GuestDispatch.V2);
    internal static string EnsureIndependentGuestConfig(string accountId) =>
        CoopGuestLaunchConfiguration.ReadOrCreate(AppIdentity.DataDir, accountId).FilePath;

    // Older hosts only expose observations after dispatch. Never mark a launch
    // as dispatched just to report an error to one of those hosts.
    private static void GuestFailure(CoopRideRequest ride, string reason)
    {
        if (ride.GetType().GetProperty("ReportGuestFailure")?.GetValue(ride) is Action<string> report)
            report(reason);
        else
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "小号执行失败", "当前主程序不支持提前通知房主", $"车次 {ride.Ride:N}");
    }

    private async Task<bool> LaunchGuestAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct)
    {
        void Log(string result, string? reason = null) =>
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, CoopExecutorActivity.GuestAction, result, reason);
        var key = (ride.Ride, ride.Seat);
        bool Failed(string reason = "guest-start-failed")
        {
            if (!stopping && !ct.IsCancellationRequested && current())
                GuestFailure(ride, reason);
            return false;
        }
        try
        {
            if (stopping || Engine is not { } engine || !current())
            {
                Log("未启用轻量化BGI执行器或本车授权已失效，取消发车");
                return Failed();
            }
            if (!SupportsCapability(engine, GuestDispatch.V2))
            {
                Log("当前轻量化BGI执行器版本不支持独立发车，请更新后重试");
                return Failed();
            }

            foreach (var old in guests.Where(x => x.Key.Seat == ride.Seat && x.Key.Ride != ride.Ride))
                await ReleaseGuestAsync(old.Key.Ride, old.Key.Seat).ConfigureAwait(false);
            using var turn = await _launchQueue.WaitForGameAsync(ct).ConfigureAwait(false);
            if (stopping || !current() || !ReferenceEquals(Engine, engine) || !launchSettings.IndependentGuest(ride.AccountId))
                return false;
            if (CoopRideLaunch.LocalAccounts().Count(account => account.Id == ride.AccountId) != 1)
            {
                Log("未能核验目标本地会话，取消发车");
                return Failed();
            }
            var configuration = CoopGuestLaunchConfiguration.ReadOrCreate(AppIdentity.DataDir, ride.AccountId);
            bool watch = SupportsLeave(engine);
            bool script = SupportsCapability(engine, GuestDispatch.Script);
            if (FindOwnMember(ride.Seat, ride.Members) is not { Position: >= 2 }) return false;
            bool RestartRequested()
            {
                if (Presence is not { } access || !launchSettings.IndependentGuest(ride.AccountId)) return false;
                var local = access.AuthorizedSeats().SingleOrDefault(s => s.Selection.Seat == ride.Seat);
                return local != null && access.HasUniqueSessionBinding(local.Selection) &&
                    access.ReadRoleSettings(local.Selection) is { } role && role.LocalAccountId == ride.AccountId &&
                    launchSettings.RestartGuest(ride.AccountId, role.Main);
            }
            byte[]? template = null;
            if (script)
            {
                try { template = await ReadHostImageAsync(ride, current, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log("未取得本车房主昵称截图，未申请加入", ex.GetType().Name);
                    return Failed("guest-template-unavailable");
                }
            }
            if (BuildIndependentGuestRequest(configuration, ride.Seat, ride.Members, watch, template) is not { } request)
            {
                Log("发车名单或小号席位无效，取消发车");
                return false;
            }
            bool restart = RestartRequested();
            var operation = GuestDispatch.SelectOperation(script, SupportsCapability(engine, GuestDispatch.RestartScript), restart);
            if (restart && operation != GuestDispatch.RestartScript)
                Log("执行器暂不支持发车前重启原神，沿用原有接管方式", "请更新执行器至 1.0.301 或更高版本");
            var run = new Guest { Watch = watch };
            if (!guests.TryAdd(key, run)) { run.Stop.Dispose(); return false; }
            bool Authorized() => !stopping && !run.Stop.IsCancellationRequested && ReferenceEquals(Engine, engine) && current();
            bool observing = false;
            void Signal(string signal)
            {
                if (!Authorized()) throw new OperationCanceledException();
                if (signal == GuestDispatch.RestartScript && run.State == "" && operation == GuestDispatch.RestartScript)
                {
                    if (!RestartRequested() || !Authorized()) throw new OperationCanceledException();
                    return;
                }
                if (signal == "dispatched" && run.State == "")
                {
                    run.Dispatched.TrySetResult();
                    return;
                }
                if (signal == "ready" && run.State == "")
                {
                    ride.MarkDispatched();
                    run.State = signal;
                    run.Ready.TrySetResult(true);
                    run.Dispatched.TrySetResult();
                    if (!observing) Log("已启动团购小号脚本");
                    return;
                }
                if (script && run.State == "ready" && GuestDispatch.IsJoinObservation(signal))
                {
                    // Each observation is idempotent per ride and seat. Preserve short-lived
                    // search failures even when the game advances before the next heartbeat.
                    if (run.Observed.Add(signal)) run.Pending.Enqueue(signal);
                    return;
                }
                if (signal is "positioned:2" or "positioned:3" or "positioned:4" && run.State == "ready")
                {
                    run.State = signal;
                    if (!observing) Log($"已核实 {signal[^1]}P 占位");
                    return;
                }
                if (watch && signal.Split(':') is ["watch", var actual, var sample] &&
                    run.State == "positioned:" + actual && int.TryParse(sample, out int number) &&
                    number == run.Sample + 1 && number <= 90)
                {
                    Volatile.Write(ref run.Sample, number);
                    return;
                }
                if (signal is "left:2" or "left:3" or "left:4" && run.State == "positioned:" + signal[^1])
                {
                    run.State = signal;
                    if (!observing) Log("已确认回到单人世界");
                    return;
                }
                throw new InvalidDataException();
            }

            async Task Execute()
            {
                try
                {
                    bool Preparing() => !ct.IsCancellationRequested && Authorized() && launchSettings.IndependentGuest(ride.AccountId);
                    if (!await CoopGuestBgiPreparation.PrepareAsync(ride.AccountId, ride.Seat, Preparing, run.Stop.Token)
                        .ConfigureAwait(false) || !Preparing())
                    {
                        run.State = "failed";
                        if (Preparing()) Failed();
                        return;
                    }
                    using var activity = CoopExecutorActivity.Observe(engine, ride.AccountId, ride.Seat, CoopExecutorActivity.Guest);
                    observing = activity.Active;
                    await engine.ExecuteAsync(ride.AccountId, operation, request, Signal, Authorized, run.Stop.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (!run.Stop.IsCancellationRequested)
                    {
                        if (Authorized() && GuestExecutionFailure(run.State, run.Observed, error) is { } failure)
                            Failed(failure);
                        // Returning to the statue is best effort. A confirmed return to solo
                        // must still reach the release ledger even if that teleport fails.
                        if (run.State is not ("left:2" or "left:3" or "left:4")) run.State = "failed";
                        if (!observing)
                            Log("占位中断", ExecutionDiagnostics.Reason(ExecutionDiagnostics.ErrorCode(error)));
                    }
                }
                finally
                {
                    run.Ready.TrySetResult(false);
                    run.Dispatched.TrySetResult();
                    run.End.TrySetResult();
                }
            }
            _ = Execute();
            try
            {
                await run.Dispatched.Task.WaitAsync(ct).ConfigureAwait(false);
                turn.Dispose(); // Do not block the next session through login and world selection.
                return await run.Ready.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { await ReleaseGuestAsync(key.Ride, key.Seat).ConfigureAwait(false); throw; }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log("准备失败，请检查本会话的轻量发车配置",
                ExecutionDiagnostics.Reason(ExecutionDiagnostics.ErrorCode(error)));
            return Failed();
        }
    }

    private async Task<bool> ObserveGuestAsync(ICoopSeatObservation seat, CancellationToken ct)
    {
        if (!guests.TryGetValue((seat.RideId, seat.SeatId), out var guest)) return false;
        if (seat.HostInterrupted)
        {
            await ReleaseGuestAsync(seat.RideId, seat.SeatId).ConfigureAwait(false);
            return true;
        }
        while (guest.Pending.TryPeek(out var observation))
        {
            await seat.ReportAsync(observation, null, ct).ConfigureAwait(false);
            // ReportAsync returns permission to close, not a delivery acknowledgement.
            // A timeout stays pending until the signed release arrives.
            if (observation == "guest-join-timeout") return true;
            guest.Pending.TryDequeue(out _);
        }
        string state = guest.State;
        if (state is "positioned:2" or "positioned:3" or "positioned:4")
        {
            int position = state[^1] - '0';
            // Keep the original in-game position even after another player leaves.
            int sample = Volatile.Read(ref guest.Sample);
            if (guest.Watch && Volatile.Read(ref guest.LastReported) != sample)
            {
                await seat.ReportAsync("guest-watch-" + sample, position, ct).ConfigureAwait(false);
                Volatile.Write(ref guest.LastReported, sample);
            }
            if (guest.State == state)
                await seat.ReportAsync("guest-holding", position, ct).ConfigureAwait(false);
        }
        else if (state is "left:2" or "left:3" or "left:4")
            await seat.ReportAsync("guest-returned", state[^1] - '0', ct).ConfigureAwait(false);
        return true;
    }

    private static bool SupportsLeave(IDesktopTaskModule engine) => SupportsCapability(engine, PotRoutes.LeaveHost);

    private static bool SupportsCapability(IDesktopTaskModule engine, string operation) =>
        engine is IServiceProvider services && services.GetService(typeof(Func<string, bool>)) is Func<string, bool> supports &&
        supports(operation);

    private async Task<bool> LeaveForcedGuestAsync(ICoopReleasedSeat seat, CancellationToken ct)
    {
        if (Presence is not { } access || !seat.IsCurrent || seat.IsMain) return true;
        var local = access.AuthorizedSeats().FirstOrDefault(s => s.Selection.Seat == seat.SeatId);
        if (local == null) return false;
        var selection = local.Selection;
        var ledger = access.Host.GameSeats;
        var receipt = ledger.ReadDueGuestRelease(selection, seat.RideId);
        // A single seat can time out while its host and the other guests continue.
        // LeaveHost checks the original host UID before it interacts with the game.
        if (receipt is not { Forced: true }) return true;
        var ride = ledger.ReadPresenceRide(selection);
        if (ride?.Ride != seat.RideId || ride.DispatchedAt == null || ride.HostUid == null ||
            !launchSettings.IndependentGuest(ride.LocalAccountId)) return true;
        if (Engine is not { } engine || !SupportsLeave(engine)) return false;
        bool Current() => !stopping && !ct.IsCancellationRequested && seat.IsCurrent &&
            ReferenceEquals(Engine, engine) && ledger.ReadPresenceRide(selection)?.Execution == ride.Execution &&
            ledger.ReadDueGuestRelease(selection, seat.RideId)?.EventId == receipt.EventId;
        // Pin the original game before awaiting LeaveHost. A replacement started during exit is never a target.
        using var close = CoopPausedGuestClose.Capture(access, selection, ride, launchSettings, Current);
        try
        {
            using var activity = CoopExecutorActivity.Observe(engine, ride.LocalAccountId, seat.SeatId, CoopExecutorActivity.Guest, releasing: true);
            await engine.ExecuteAsync(ride.LocalAccountId, PotRoutes.LeaveHost, ride.HostUid,
                _ => { }, Current, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            LogRelease(seat, "未能确认退出原车，暂缓复排");
            return false;
        }
        if (!Current()) return false;
        LogRelease(seat, "已确认离开原车");
        if (close != null) await close.AfterLeaveAsync(ct).ConfigureAwait(false);
        return Current();
    }

    private async Task ReleaseGuestAsync(Guid ride, Guid seat)
    {
        if (!guests.TryGetValue((ride, seat), out var guest)) return;
        try { await guest.Stop.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        await guest.End.Task.ConfigureAwait(false);
        if (guests.TryRemove(new((ride, seat), guest))) guest.Stop.Dispose();
    }

    internal async Task StopGuestsAsync()
    {
        stopping = true;
        await Task.WhenAll(guests.Keys.Select(k => ReleaseGuestAsync(k.Ride, k.Seat))).ConfigureAwait(false);
    }
}
