using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopAlternateIdleClose(CoopLaunchSettings settings)
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(12);
    private sealed record Observation(BgiRuntimeStatus.Target Target, int Minutes, long? Revision, long IdleSince, long LastSample)
    {
        internal static Observation Record(Observation? previous, BgiRuntimeStatus.Target target, int minutes,
            long? revision, long now, TimeProvider clock)
        {
            long since = previous != null && previous.Target == target && previous.Minutes == minutes &&
                previous.Revision == revision && clock.GetElapsedTime(previous.LastSample, now) <= MaxSampleGap
                ? previous.IdleSince : now;
            return new(target, minutes, revision, since, now);
        }
    }
    private readonly Dictionary<CoopSelection, Observation> _idle = new();

    internal bool Needed => settings.HasIdleCloseSettings || _idle.Count != 0;

    internal async Task CheckAsync(CoopPresenceAccess access, CancellationToken ct)
    {
        var config = App.Config;
        var visited = new HashSet<CoopSelection>();
        foreach (var seat in access.ConfiguredSeats())
        {
            ct.ThrowIfCancellationRequested();
            var selection = seat.Selection;
            if (selection.Role != LocalRole.Alternate || access.ReadRoleSettings(selection) is not { Main: false } role) continue;
            int minutes = settings.IdleCloseMinutes(role.LocalAccountId);
            if (minutes == 0) continue;
            visited.Add(selection);
            string accountId = role.LocalAccountId;
            bool Eligible() => !ct.IsCancellationRequested && ReferenceEquals(App.Config, config) &&
                (!App.IsCoopClient || App.CoopClientAuthorized) && settings.IdleCloseMinutes(accountId) == minutes &&
                access.HasUniqueSessionBinding(selection) && access.ReadRoleStatus(selection) is
                { Settings.Main: false, Settings.LocalAccountId: var bound, RideIsCurrent: false, Release: not { Closed: false } } &&
                bound == accountId;
            try
            {
                if (!Eligible() || ReadTarget(accountId) is not { } target)
                {
                    _idle.Remove(selection);
                    continue;
                }
                var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == accountId);
                if (account == null || !BgiSessionLaunch.TryExecutable(BgiPathResolver.GetPath(account.UserName), out var fullExe) ||
                    !string.Equals(fullExe, target.ExePath, StringComparison.OrdinalIgnoreCase) ||
                    FlowRunner.BindLocalSession(accountId, target.SessionId, config, Eligible, out var ownerSid) is not { } owns)
                {
                    _idle.Remove(selection);
                    continue;
                }
                await ObserveAsync(selection, accountId, minutes, target, fullExe, ownerSid, owns, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) || ex is UnauthorizedAccessException or IOException)
            {
                _idle.Remove(selection);
                ApplicationLog.Write("app", $"feature=coop_alternate_idle_close account={accountId} error={ex.GetType().Name}");
            }
        }
        foreach (var selection in _idle.Keys.Where(selection => !visited.Contains(selection)).ToArray())
            _idle.Remove(selection);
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

    private async Task ObserveAsync(CoopSelection selection, string accountId, int minutes, BgiRuntimeStatus.Target target,
        string fullExe, string ownerSid, Func<bool> owns, CancellationToken ct)
    {
        using var process = BgiProcessProbe.TryOpenLive(target.ProcessId);
        bool ExactProcess() => process != null && BgiProcessProbe.MatchesLiveSession(process, target.ProcessId,
            target.SessionId, target.ProcessStartTicksUtc);
        bool Current() => owns() && ReadTarget(accountId) == target && ExactProcess();
        async Task<BgiRuntimeStatus.Snapshot?> ReadIdleAsync()
        {
            if (!Current()) return null;
            var evidence = await BgiRuntimeStatus.ReadAsync(target.ProcessId, target.SessionId, target.ProcessStartTicksUtc, ct)
                .ConfigureAwait(false);
            return Current() && evidence is { Running: false, TaskPaused: false, ExecutionStopRequested: not true } ? evidence : null;
        }

        if (!Current() || BrokerSecurity.InspectProcess(target.ProcessId) is not { Sid: var sid, SessionId: var session } ||
            sid != ownerSid || session != target.SessionId || await ReadIdleAsync().ConfigureAwait(false) is not { } sample)
        {
            _idle.Remove(selection);
            return;
        }
        var clock = TimeProvider.System;
        var now = clock.GetTimestamp();
        var previous = _idle.GetValueOrDefault(selection);
        var observation = Observation.Record(previous, target, minutes, sample.ExecutionStateRevision, now, clock);
        _idle[selection] = observation;
        if (clock.GetElapsedTime(observation.IdleSince, now) < TimeSpan.FromMinutes(minutes)) return;

        var gate = CoopRideLaunch.InstallationGate(fullExe);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            _idle.Remove(selection);
            if (await ReadIdleAsync().ConfigureAwait(false) is not { } verified ||
                verified.ExecutionStateRevision != sample.ExecutionStateRevision) return;
            bool bgiClosed = await BgiTaskPreparer.CloseProcessesAsync(target.SessionId, fullExe, ct,
                new DateTime(target.ProcessStartTicksUtc, DateTimeKind.Utc), Current, target.ProcessId).ConfigureAwait(false);
            bool NoReplacement() => owns() && !BgiTaskPreparer.HasRunningProcess(target.SessionId, fullExe);
            bool gameClosed = bgiClosed && NoReplacement() &&
                await BgiTaskPreparer.CloseSessionGameAsync(target.SessionId, NoReplacement, ct).ConfigureAwait(false);
            CoopModuleActivity.Write(accountId, selection.Seat, "小号空闲关闭",
                bgiClosed && gameClosed ? "已关闭 BetterGI 与原神" : "未确认全部关闭",
                $"BetterGI 已空闲 {minutes} 分钟", target.SessionId);
        }
        finally { gate.Release(); }
    }
}
