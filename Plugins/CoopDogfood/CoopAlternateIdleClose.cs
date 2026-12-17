using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopAlternateIdleClose(CoopLaunchSettings settings, CoopRoomSettingsApi api)
{
    // Only throttle requests here. The room owns elapsed time and grants one close per waiting lease.
    private readonly Dictionary<CoopSelection, (int Minutes, DateTimeOffset Next)> _checks = new();
    internal bool Needed => settings.HasIdleCloseSettings || _checks.Count != 0;

    internal async Task CheckAsync(CoopPresenceAccess access, CancellationToken ct)
    {
        if (RemoteLink.CoopOwnerSession is not { } owner) { _checks.Clear(); return; }
        var visited = new HashSet<CoopSelection>();
        foreach (var seat in access.AuthorizedSeats())
        {
            ct.ThrowIfCancellationRequested();
            var selection = seat.Selection;
            if (selection.Role != LocalRole.Alternate || access.ReadRoleSettings(selection) is not { Main: false } role) continue;
            string id = role.LocalAccountId;
            int minutes = settings.IdleCloseMinutes(id);
            if (minutes == 0 || AccountStateCenter.Get(id) is not { HasSession: true } state ||
                access.ReadRoleStatus(selection) is not
                { Online.Online: CoopWriteOutcome.Confirmed, RideIsCurrent: false, Release: not { Closed: false } }) continue;
            visited.Add(selection);
            var now = DateTimeOffset.UtcNow;
            if (_checks.TryGetValue(selection, out var previous) && previous.Minutes == minutes && previous.Next > now) continue;
            var slot = settings.Standby.For(id);
            long generation = slot.Generation;
            if (!slot.Idle(generation)) continue;
            try
            {
                var order = await api.StandbyAsync(owner, selection.Seat, minutes, null, ct).ConfigureAwait(false);
                _checks[selection] = (minutes, now.AddSeconds(order.State == "wait" ? Math.Clamp(order.Retry, 5, 60) : 30));
                if (order.State != "due") continue;
                await CloseAsync(access, selection, owner, id, state.SessionId, minutes, slot, generation, order, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (BgiProcessProbe.IsProcessReadError(ex) ||
                ex is UnauthorizedAccessException or IOException or HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException))
            {
                _checks[selection] = (minutes, now.AddMinutes(2));
                ApplicationLog.Write("app", $"feature=coop_alternate_idle_close account={id} phase=standby error={ex.GetType().Name}", $"session-{state.SessionId}");
            }
        }
        foreach (var key in _checks.Keys.Where(k => !visited.Contains(k)).ToArray()) _checks.Remove(key);
    }

    private async Task CloseAsync(CoopPresenceAccess access, CoopSelection selection, object owner, string id, int session,
        int minutes, StandbyInterlock.Slot slot, long generation, CoopRoomSettingsApi.StandbyOrder order, CancellationToken ct)
    {
        var config = App.Config;
        bool Eligible() => !ct.IsCancellationRequested && ReferenceEquals(config, App.Config) && slot.Idle(generation) &&
            ReferenceEquals(owner, RemoteLink.CoopOwnerSession) && (!App.IsCoopClient || App.CoopClientAuthorized) &&
            settings.IdleCloseMinutes(id) == minutes && access.HasUniqueSessionBinding(selection) &&
            access.Host.ReadVerifiedOnline(selection, order.Command)?.LeaseId == order.Lease &&
            access.ReadRoleStatus(selection) is { Settings.Main: false, Settings.LocalAccountId: var bound,
                RideIsCurrent: false, Release: not { Closed: false } } && bound == id &&
            AccountStateCenter.IsSnapshotCurrent && AccountStateCenter.Get(id) is
                { LocalRuntimeSource: true, LanLogSource: false, SessionId: var latest } && latest == session;

        if (!Eligible() || FlowRunner.BindLocalSession(id, session, config, Eligible, out var ownerSid) is not { } owns) return;
        using var game = OpenSessionGame(session, ownerSid);
        var target = ReadTarget(id);
        if (game == null && target == null) return;
        if (target == null && BgiTaskPreparer.HasRunningProcess(session)) return;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == id);
        if (account == null) return;
        if (target != null && (settings.IndependentGuest(id) || target.SessionId != session ||
            !BgiSessionLaunch.TryExecutable(BgiPathResolver.GetPath(account.UserName), out var exe) ||
            !string.Equals(target.ExePath, exe, StringComparison.OrdinalIgnoreCase))) return;
        using var process = target == null ? null : BgiProcessProbe.TryOpenLive(target.ProcessId);
        bool SameProcess() => target != null && process != null && owns() && ReadTarget(id) == target &&
            BgiProcessProbe.MatchesLiveSession(process, target.ProcessId, session, target.ProcessStartTicksUtc);
        async Task<BgiRuntimeStatus.Snapshot?> ReadIdleAsync()
        {
            if (target == null || !SameProcess()) return null;
            var evidence = await BgiRuntimeStatus.ReadAsync(target.ProcessId, session, target.ProcessStartTicksUtc, ct).ConfigureAwait(false);
            return SameProcess() && evidence is { Running: false, TaskPaused: false, ExecutionStopRequested: not true } ? evidence : null;
        }
        var sample = await ReadIdleAsync().ConfigureAwait(false);
        if (target != null && (sample == null || BrokerSecurity.InspectProcess(target.ProcessId) is not { Sid: var sid, SessionId: var sidSession } ||
            sid != ownerSid || sidSession != session)) return;
        if (!owns()) return;

        // The network call never holds the launch gate. An intervening dispatch invalidates this generation.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var claim = await api.StandbyAsync(owner, selection.Seat, minutes, order.Lease, deadline.Token).ConfigureAwait(false);
        if (claim.State != "close" || claim.Command != order.Command || deadline.IsCancellationRequested || !owns()) return;
        using var closing = slot.TryClose(generation);
        if (closing == null) return;
        var gate = target == null ? null : CoopRideLaunch.InstallationGate(target.ExePath);
        if (gate != null && !await gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (target != null)
            {
                if (await ReadIdleAsync().ConfigureAwait(false) is not { } verified ||
                    verified.ExecutionStateRevision != sample!.ExecutionStateRevision || deadline.IsCancellationRequested ||
                    !await BgiTaskPreparer.CloseProcessesAsync(session, target.ExePath, ct,
                        new DateTime(target.ProcessStartTicksUtc, DateTimeKind.Utc), SameProcess, target.ProcessId).ConfigureAwait(false)) return;
            }
            bool Safe() => !deadline.IsCancellationRequested && owns() && !BgiTaskPreparer.HasRunningProcess(session);
            if (!Safe()) return;
            // A pinned handle prevents PID reuse from turning a delayed close into a new-game close.
            if (game != null && !game.HasExited)
                await BgiTaskPreparer.CloseSessionGameAsync(session, () => Safe() && !game.HasExited, ct).ConfigureAwait(false);
            bool closed = game == null || game.HasExited;
            CoopModuleActivity.Write(id, selection.Seat, "小号待机空闲", closed ? "已关闭，继续候车" :
                slot.Idle(generation) ? "未确认关闭" : "发车优先，结束待机处理", $"已候车 {minutes} 分钟", session);
        }
        finally { gate?.Release(); }
    }

    internal static System.Diagnostics.Process? OpenSessionGame(int session, string ownerSid)
    {
        var games = System.Diagnostics.Process.GetProcessesByName("YuanShen");
        System.Diagnostics.Process? selected = null;
        try
        {
            var matches = games.Where(p => !p.HasExited && p.SessionId == session).Take(2).ToArray();
            if (matches.Length != 1) return null;
            var game = matches[0];
            _ = game.SafeHandle;
            if (game.HasExited || BrokerSecurity.InspectProcess(game.Id) is not { Sid: var sid, SessionId: var actual } ||
                actual != session || sid != ownerSid) return null;
            return selected = game;
        }
        finally { foreach (var game in games) if (!ReferenceEquals(game, selected)) game.Dispose(); }
    }

    private static BgiRuntimeStatus.Target? ReadTarget(string accountId)
    {
        if (!AccountStateCenter.IsSnapshotCurrent || AccountStateCenter.Get(accountId) is not
            { Bound: true, LocalRuntimeSource: true, LanLogSource: false, BgiRunning: true, RuntimeTarget: { } target } state ||
            target.ProcessId != state.BgiPid || target.SessionId != state.SessionId ||
            !string.Equals(target.ExePath, state.BgiPath, StringComparison.OrdinalIgnoreCase) ||
            BgiRuntimeStatus.ExecutionActivity(state) == BgiRuntimeStatus.Activity.Starting)
            return null;
        return target;
    }
}
