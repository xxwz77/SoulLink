using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

// A forced release normally goes back into the queue. Only the confirmed pause following
// repeated guest failures is a terminal exit. It never authorizes a Windows logoff.
internal sealed class CoopPausedGuestClose(CoopSelection selection, string accountId, int session,
    StandbyInterlock.Slot slot, long generation, Process game, Func<bool> owns) : IDisposable
{
    internal static CoopPausedGuestClose? Capture(CoopPresenceAccess access, CoopSelection selection,
        CoopPresenceRide ride, CoopLaunchSettings settings, Func<bool> current)
    {
        string id = ride.LocalAccountId;
        try
        {
            if (selection.Role != LocalRole.Alternate || !CoopRideRules.GuestPaused(access, selection) ||
                access.ReadAlternateSchedule(selection) is not { CloseGame: true } schedule ||
                access.ReadRoleSettings(selection) is not { Main: false } role || role.LocalAccountId != id ||
                ride.OnlineCommand == Guid.Empty) return null;
            var config = App.Config;
            var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(a => a.Id == id);
            if (account == null || AccountStateCenter.Get(id) is not { HasSession: true, SessionId: > 0 } state)
                return null;
            int session = state.SessionId;
            var slot = settings.Standby.For(id);
            long generation = slot.Generation;
            bool Current() => current() && slot.Idle(generation) && settings.IndependentGuest(id) &&
                access.IsAuthorized(selection) && access.HasUniqueSessionBinding(selection) &&
                access.ReadRoleSettings(selection) == role && access.ReadAlternateSchedule(selection) == schedule &&
                CoopRideRules.GuestPaused(access, selection) &&
                access.Host.ReadOnline(selection, ride.OnlineCommand) == CoopWriteOutcome.Rejected &&
                ReferenceEquals(config, App.Config) && AccountScope.UsesLocalDelivery(account) &&
                AccountScope.IsAllowed(account, config) && (account.SessionId <= 0 || account.SessionId == session) &&
                AccountStateCenter.IsSnapshotCurrent && AccountStateCenter.Get(id) is
                    { HasSession: true, LocalRuntimeSource: true, LanLogSource: false, SessionId: var latest } && latest == session;
            if (FlowRunner.BindLocalSession(id, session, config, Current, out var sid) is not { } owns || !owns() ||
                CoopAlternateIdleClose.OpenSessionGame(session, sid) is not { } game)
            {
                Log(id, selection, "未能核实下线请求、会话或原神实例，跳过关闭");
                return null;
            }
            return new(selection, id, session, slot, generation, game, owns);
        }
        catch (Exception error)
        {
            Log(id, selection, "未能核实原神归属，跳过关闭", error.GetType().Name);
            return null;
        }
    }

    internal async Task AfterLeaveAsync(CancellationToken ct)
    {
        try
        {
            using var closing = slot.TryClose(generation);
            bool Safe() => closing != null && !ct.IsCancellationRequested && !game.HasExited && owns() &&
                !BgiTaskPreparer.HasRunningProcess(session);
            if (!Safe())
            {
                Log(accountId, selection, "会话、游戏或任务状态变化，跳过关闭");
                return;
            }
            await BgiTaskPreparer.CloseSessionGameAsync(session, Safe, ct).ConfigureAwait(false);
            Log(accountId, selection, game.HasExited ? "已关闭" : "未确认关闭");
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            Log(accountId, selection, "未确认关闭", error.GetType().Name);
        }
    }

    private static void Log(string id, CoopSelection selection, string result, string? error = null) =>
        CoopModuleActivity.Write(id, selection.Seat, "关闭原神", result,
            error == null ? "连续两车执行失败，暂停复排" : $"连续两车执行失败，暂停复排 · {error}");

    public void Dispose() => game.Dispose();
}
