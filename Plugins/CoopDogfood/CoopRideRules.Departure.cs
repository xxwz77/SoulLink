using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopSeat;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Services.CoopDispatch;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRideRules
{
    // The existing per-seat observation loop drives this. Never hold the launch queue
    // or delay lease renewal while waiting for a cold BetterGI startup.
    private readonly ConcurrentDictionary<Guid, Departure> departures = new();

    private sealed class Departure(CoopRideRequest ride, Func<bool> current, CoopLaunchSettings settings, CoopLaunchSettings.Recovery? policy, bool retry)
    {
        internal CoopRideRequest Ride => ride;
        internal CoopLaunchSettings.Recovery? Policy => policy;
        internal bool Current() => current();
        internal FlowBgiRunReceipt? Receipt { get; private set; }
        internal bool Failed;
        internal string? PreflightFailure { get; private set; }

        private InvalidOperationException StopPreflight(string detail, Exception? error = null)
        {
            PreflightFailure = $"主界面预检失败 · {detail}";
            Log(PreflightFailure);
            return new InvalidOperationException(PreflightFailure, error);
        }
        private int session;
        private string owner = "";
        private DateTimeOffset requested;
        private bool retryUsed;

        internal void Bind(int id, string sid, DateTimeOffset at, FlowBgiRunReceipt receipt)
        {
            session = id;
            owner = sid;
            requested = at;
            Receipt = receipt;
        }

        internal void Log(string message)
        {
            settings.Report(ride.AccountId, ride.Ride, message);
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行", message,
                $"车次标识 {ride.Ride:N}", session > 0 ? session : null);
        }

        internal async Task PrepareAsync(int id, string sid, Func<bool> exclusive, CancellationToken ct)
        {
            session = id;
            if (Engine is not { } engine || !SupportsCapability(engine, Job.EnsureWorld))
            {
                if (retry) throw new InvalidOperationException("执行器不可用，取消重试。");
                retryUsed = true;
                Log("轻量执行器不支持主界面预检，沿用原流程，不自动重试");
                return;
            }
            using var game = CoopAlternateIdleClose.OpenSessionGame(id, sid);
            Log("正在检查游戏主界面");
            string? outcome = null;
            void Report(string value)
            {
                if (value is "ready" or "absent" or "manual" or "updating" or "menu-timeout" or "unconfirmed")
                    outcome = value;
                else if (value.Length <= 40 && !value.Any(char.IsControl)) Log(value);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(80));
            bool Allowed() => !deadline.IsCancellationRequested && ReferenceEquals(Engine, engine) && exclusive();
            try
            {
                await engine.ExecuteAsync(ride.AccountId, Job.EnsureWorld, "", Report, Allowed, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                throw StopPreflight(ExecutionDiagnostics.ProbeFailure(error, deadline.IsCancellationRequested), error);
            }
            if (!Allowed()) throw new OperationCanceledException();
            switch (outcome)
            {
                case "absent": Log("原神未运行，交给 BetterGI 启动"); return;
                case "ready":
                    Log("已确认游戏主界面");
                    if (!retry) return;
                    break;
                case "updating":
                    retryUsed = true;
                    Log("资源更新交由 BetterGI 等待，不关闭游戏");
                    return;
                case "menu-timeout" when retry || policy?.RestartOnMenuTimeout == true:
                    retryUsed = true;
                    Log("菜单未能关闭，将按设置重启原神");
                    break;
                default:
                    throw StopPreflight(outcome switch
                    {
                        "manual" => "需要手动处理当前游戏界面",
                        "menu-timeout" => "菜单未能关闭，未启用超时重启",
                        "unconfirmed" => "等待游戏主界面超时",
                        _ => "未收到执行器的主界面检查结果"
                    });
            }
            // Pin the exact game observed before the probe. A newly opened process is never a restart target.
            if (game == null || game.HasExited || !Allowed()) throw new InvalidOperationException("原神实例已变化。");
            Log("正在关闭本会话原神，交给 BetterGI 重新启动");
            await BgiTaskPreparer.CloseSessionGameAsync(id, () => Allowed() && !game.HasExited, ct).ConfigureAwait(false);
            if (!game.HasExited || !Allowed()) throw new InvalidOperationException("未确认原神退出。");
        }

        internal BgiDispatchedGroupStatus Read() =>
            BgiDispatchedGroupEvidence.ReadHostedGroup(Receipt!, requested, ride.Members.Single(m => m.Position == 1).Uid);

        internal bool ClaimRetry()
        {
            if (retry || retryUsed || policy?.RetryStartup != true || DateTimeOffset.UtcNow - requested > TimeSpan.FromMinutes(7))
                return false;
            retryUsed = true;
            return true;
        }

        // Never interrupt a replacement process or an already running task.
        internal async Task<bool> StopFailedAsync(int id, string sid, string exe, Func<bool> owns, CancellationToken ct)
        {
            if (Receipt is not { } prior || session != id || owner != sid || prior.Exe != exe) return false;
            using var process = BgiProcessProbe.TryOpenLive(prior.Pid);
            if (process == null) return false;
            bool Exact() => owns() && BgiProcessProbe.MatchesLiveSession(process, prior.Pid, id, prior.ProcessStartUtc.Ticks) &&
                BrokerSecurity.InspectProcess(prior.Pid) is { SessionId: var actual, Sid: var user } && actual == id && user == sid &&
                string.Equals(BgiProcessProbe.ReadImage(process), exe, StringComparison.OrdinalIgnoreCase) &&
                CoopGuestBgiPreparation.IsOnlyInstance(id, prior.Pid) && Read().State == BgiDispatchedGroupState.StartupFailed;
            if (!Exact()) return false;
            // The error can be flushed just before the runtime changes from starting to idle.
            for (int sample = 0; ; sample++)
            {
                var runtime = await BgiRuntimeStatus.ReadAsync(prior.Pid, id, prior.ProcessStartUtc.Ticks, ct).ConfigureAwait(false);
                if (runtime is { Running: false, TaskPaused: false, WasCancelled: false, ExecutionStopRequested: not true }) break;
                if (sample >= 2 || runtime is { TaskPaused: true } or { WasCancelled: true } or { ExecutionStopRequested: true } ||
                    runtime?.CurrentGroup is { } other && other != prior.TaskName || !Exact()) return false;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            return await BgiTaskPreparer.CloseProcessesAsync(id, exe, ct, prior.ProcessStartUtc, Exact, prior.Pid)
                .ConfigureAwait(false) && BgiProcessProbe.Exited(process) && owns();
        }
    }

    private async Task<bool> ObserveDepartureAsync(ICoopSeatObservation seat, CancellationToken ct)
    {
        if (!departures.TryGetValue(seat.SeatId, out var attempt) || attempt.Ride.Ride != seat.RideId) return false;
        void Forget() => departures.TryRemove(new(seat.SeatId, attempt));
        if (seat.HostInterrupted || stopping) { Forget(); return false; }
        if (!attempt.Failed)
        {
            var group = attempt.Read();
            if (group.TaskStarted || group.State == BgiDispatchedGroupState.Completed)
            {
                attempt.Log("已确认本车配置组任务启动");
                Forget();
                return false;
            }
            if (group.State != BgiDispatchedGroupState.StartupFailed)
            {
                if (group.State is BgiDispatchedGroupState.Failed or BgiDispatchedGroupState.Stopped or
                    BgiDispatchedGroupState.Superseded || seat.HostRuntimeEnded) Forget();
                return false;
            }
            attempt.Failed = true;
            attempt.Log("BetterGI 启动准备失败，联机任务未开始");
            var ride = attempt.Ride;
            bool Allowed() => !stopping && !seat.HostInterrupted && attempt.Current() &&
                launchSettings.RecoveryFor(ride.AccountId) == attempt.Policy &&
                SelectRideExecutor(ride.Group, launchSettings.IndependentGuest(ride.AccountId), ride.Seat, ride.Members)
                    == RideExecutor.BetterGi;
            if (attempt.ClaimRetry() && Allowed() && Engine is { } engine && SupportsCapability(engine, Job.EnsureWorld))
            {
                using var dispatch = await launchSettings.Standby.For(ride.AccountId).DispatchAsync(ct).ConfigureAwait(false);
                attempt.Log("准备重试本车配置组，仅重试一次");
                if (await LaunchGroupAsync(ride, Allowed, ct, attempt).ConfigureAwait(false)) return true;
            }
        }
        if (!seat.IsHost)
        {
            if (!stopping && !ct.IsCancellationRequested && attempt.Current())
                GuestFailure(attempt.Ride, "guest-start-failed");
            Forget();
            return false;
        }
        if (await seat.ReportAsync("host-stopped", null, ct).ConfigureAwait(false)) Forget();
        return true;
    }
}
