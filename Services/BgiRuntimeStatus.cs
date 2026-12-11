using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class BgiRuntimeStatus
{
    internal enum Activity { Unknown, Idle, Active, Starting }

    private const int RefreshIntervalMs = 3000;
    private const int SnapshotLifetimeMs = 10000;
    private const int MaxResponseBytes = 16 * 1024;

    internal sealed record Target(int ProcessId, int SessionId, long ProcessStartTicksUtc, string ExePath);

    internal sealed record Snapshot
    {
        public int ProcessId { get; init; }
        [JsonPropertyName("windowsSessionId")]
        public int SessionId { get; init; }
        [JsonPropertyName("processStartTicks")]
        public long ProcessStartTicksUtc { get; init; }
        public required bool Running { get; init; }
        public bool TaskPaused { get; init; }
        public string? GroupName { get; init; }
        public string? TaskName { get; init; }
        public bool ExecutionIdentityAvailable { get; init; }
        public string? ExecutionInstanceId { get; init; }
        public long? ExecutionStateRevision { get; init; }
        public string? ExecutionRunId { get; init; }
        public string? ExecutionJobId { get; init; }
        public string? ExecutionKind { get; init; }
        public string? ExecutionSource { get; init; }
        public string? ExecutionName { get; init; }
        public bool? ExecutionStopRequested { get; init; }
        public bool WasCancelled { get; init; }
        public string? CurrentRouteDisplay { get; init; }
        public string? CurrentScriptRouteName { get; init; }
        public string? ScriptTaskProgress { get; init; }
        public string? AutoHoeingProgress { get; init; }
        public string? FriendshipProgress { get; init; }

        internal bool IsOneDragon => Running && ExecutionIdentityAvailable
            && string.Equals(ExecutionKind, "OneDragon", StringComparison.OrdinalIgnoreCase);

        internal string? CurrentGroup => !Running ? null
            : ExecutionIdentityAvailable && string.Equals(ExecutionKind, "Group", StringComparison.OrdinalIgnoreCase)
                ? FirstText(ExecutionName, GroupName) : FirstText(GroupName);

        internal string DisplayText()
        {
            if (!Running) return "空闲";
            string state = ExecutionStopRequested == true ? "正在停止" : TaskPaused ? "已暂停" : "执行中";
            string? main = IsOneDragon && !string.IsNullOrWhiteSpace(ExecutionName)
                ? "一条龙 " + ExecutionName : FirstText(CurrentGroup, ExecutionName);
            string? route = FirstText(CurrentRouteDisplay, CurrentScriptRouteName);
            string? progress = FirstText(ScriptTaskProgress, FriendshipProgress, route == null ? AutoHoeingProgress : null);
            return string.Join(" · ", new[]
            {
                state, main, IsOneDragon ? CurrentGroup : null, TaskName, route, progress,
            }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }

    private sealed class Entry(Target target)
    {
        internal Target Target { get; } = target;
        internal Snapshot? Value;
        internal long UpdatedAt;
        internal long NextReadAt;
        internal long LastRequestedAt;
        internal int Failures;
        internal bool Reading;
    }

    private static readonly Lock Sync = new();
    private static readonly Dictionary<int, Entry> Entries = new();
    private static readonly Dictionary<string, (int SessionId, long Until)> PendingLaunches = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> ProcessProbeAfter = new(StringComparer.OrdinalIgnoreCase);
    private const int LaunchStatusWindowMs = 30000;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static long _lastPruneAt = Environment.TickCount64;

    private static string? FirstText(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static Target? FromState(AccountState? state)
    {
        if (state is not { BgiRunning: true, Bound: true }) return null;
        var target = state.RuntimeTarget;
        return target is not null && target.ProcessId == state.BgiPid && target.SessionId == state.SessionId
            && string.Equals(target.ExePath, state.BgiPath, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    // The visible pages share one on-demand snapshot per verified BetterGI instance.
    internal static void RefreshVisible(AccountState? state)
    {
        var target = FromState(state);
        if (target == null) return;

        Entry entry;
        lock (Sync)
        {
            long now = Environment.TickCount64;
            if (now - _lastPruneAt >= 60000)
            {
                foreach (int sessionId in Entries.Where(pair => now - pair.Value.LastRequestedAt > 120000)
                             .Select(pair => pair.Key).ToArray())
                    Entries.Remove(sessionId);
                _lastPruneAt = now;
            }

            if (!Entries.TryGetValue(target.SessionId, out var existing) || existing.Target != target)
                Entries[target.SessionId] = entry = new Entry(target);
            else entry = existing;

            entry.LastRequestedAt = now;
            if (entry.Reading || now < entry.NextReadAt) return;
            entry.Reading = true;
        }

        // ConnectAsync may open the pipe synchronously when it is already listening.
        _ = Task.Run(() => RefreshAsync(entry));
    }

    internal static Snapshot? ForDisplay(AccountState? state)
    {
        var target = FromState(state);
        if (target == null) return null;
        lock (Sync)
            return Entries.TryGetValue(target.SessionId, out var entry) && entry.Target == target
                && Environment.TickCount64 - entry.UpdatedAt <= SnapshotLifetimeMs ? entry.Value : null;
    }

    internal static Activity ExecutionActivity(AccountState? state)
    {
        if (state is not { HasSession: true, Bound: true }
            || !string.Equals(state.SessionState, "Active", StringComparison.OrdinalIgnoreCase))
            return Activity.Unknown;

        var runtime = ForDisplay(state);
        lock (Sync)
        {
            if (PendingLaunches.TryGetValue(state.AccountId, out var request))
            {
                if (Environment.TickCount64 >= request.Until)
                    PendingLaunches.Remove(state.AccountId);
                else if (request.SessionId == state.SessionId)
                {
                    if (runtime?.Running != true) return Activity.Starting;
                    PendingLaunches.Remove(state.AccountId);
                }
            }
        }
        if (runtime != null) return runtime.Running ? Activity.Active : Activity.Idle;
        if (!AccountStateCenter.IsSnapshotCurrent) return Activity.Unknown;
        if (!state.BgiRunning) return Activity.Idle;
        return BgiLogCenter.CurrentGroupForDisplay(state) != null ? Activity.Active : Activity.Unknown;
    }

    // The RDP transport already owns this Windows login. Only the matching local
    // data-center observation participates in the ordinary view's Auto decision.
    internal static Activity LocalRdpExecutionActivity(string accountId, string login, int sessionId, long logonFileTime)
    {
        var state = AccountStateCenter.Get(accountId);
        if (!AccountStateCenter.IsSnapshotCurrent || !MatchesLocalRdpState(state, accountId, login, sessionId, logonFileTime))
            return Activity.Unknown;
        RefreshVisible(state);
        var activity = ExecutionActivity(state);
        if (activity == Activity.Idle) ObserveExternalStartup(state);
        return activity;
    }

    internal static bool MatchesLocalRdpState(AccountState? state, string accountId, string login, int sessionId, long logonFileTime) =>
        sessionId > 0 && logonFileTime > 0 && state is { Bound: true, LocalRuntimeSource: true, LanLogSource: false } &&
        state.SessionId == sessionId && string.Equals(state.SessionState, "Active", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(state.AccountId, accountId, StringComparison.Ordinal) &&
        string.Equals(state.UserName, login, StringComparison.OrdinalIgnoreCase) && state.UpdatedAt >= DateTime.UnixEpoch &&
        state.UpdatedAt.ToFileTimeUtc() >= logonFileTime;

    // A recent display snapshot, process absence, and a quiet log cannot
    // grant remote output suppression. Only this direct, exact reply can.
    internal static Target? RemotePauseTarget(string accountId, string login, int sessionId)
    {
        var state = AccountStateCenter.Get(accountId);
        if (state is not { HasSession: true, Bound: true, SessionState: "Active" }
            || state.SessionId != sessionId || !string.Equals(state.UserName, login, StringComparison.OrdinalIgnoreCase))
            return null;
        lock (Sync)
        {
            if (PendingLaunches.TryGetValue(accountId, out var pending) && pending.SessionId == sessionId
                && Environment.TickCount64 < pending.Until) return null;
            return FromState(state);
        }
    }

    internal static async Task<long?> ReadRemotePauseIdleAsync(string accountId, string login,
        RdpSessionOperation.Session session, Target exact, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested ||
                RemotePauseTarget(accountId, login, session.Id) != exact || !WindowsStillMatches()) return null;
            using var process = BgiProcessProbe.TryOpenLive(exact.ProcessId);
            if (process == null || !ProcessStillMatches(process)) return null;
            var owner = BrokerSecurity.InspectProcess(exact.ProcessId);
            if (owner.SessionId != session.Id || owner.Sid != session.OwnerSid) return null;
            // Use the request timestamp as the conservative age of this response.
            long observed = TimeProvider.System.GetTimestamp();
            var snapshot = await ReadAsync(exact.ProcessId, exact.SessionId, exact.ProcessStartTicksUtc, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { Running: false, TaskPaused: false } || snapshot.ExecutionStopRequested == true
                || !ProcessStillMatches(process) || RemotePauseTarget(accountId, login, session.Id) != exact
                || !WindowsStillMatches() || cancellationToken.IsCancellationRequested) return null;
            return observed;

            bool ProcessStillMatches(SafeProcessHandle handle) => BgiProcessProbe.MatchesLiveSession(handle, exact.ProcessId,
                session.Id, exact.ProcessStartTicksUtc);

            bool WindowsStillMatches() => WtsSessionQuery.ReadIdentity(session.Id, requireActualDisconnectedState: true)
                is { State: "Active", Protocol: 2 } current && current.LogonTime == session.LogonTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return null;
        }
    }

    internal static void ReportLaunchAccepted(string accountId, int sessionId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || sessionId <= 0) return;
        lock (Sync)
        {
            long now = Environment.TickCount64;
            foreach (string expired in PendingLaunches.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray())
                PendingLaunches.Remove(expired);
            PendingLaunches[accountId] = (sessionId, now + LaunchStatusWindowMs);
        }
        AccountStateCenter.Kick(null, "BetterGI 启动请求已接受");
    }

    internal static void ObserveExternalStartup(AccountState? state)
    {
        if (state is not { Bound: true, HasSession: true, BgiRunning: false, SessionState: "Active" }
            || string.IsNullOrWhiteSpace(state.BgiPath) || string.IsNullOrWhiteSpace(state.AccountId)) return;
        string accountId = state.AccountId;
        string path = state.BgiPath;
        int sessionId = state.SessionId;
        lock (Sync)
        {
            long now = Environment.TickCount64;
            if (ProcessProbeAfter.TryGetValue(accountId, out long next) && now < next) return;
            foreach (string expired in ProcessProbeAfter.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                ProcessProbeAfter.Remove(expired);
            ProcessProbeAfter[accountId] = now + 3000;
        }
        _ = Task.Run(() =>
        {
            if (BgiTaskPreparer.HasRunningProcess(sessionId, path)
                && AccountStateCenter.Get(accountId) is { BgiRunning: false, SessionState: "Active" } current
                && current.SessionId == sessionId && string.Equals(current.BgiPath, path, StringComparison.OrdinalIgnoreCase))
                ReportLaunchAccepted(accountId, sessionId);
        });
    }

    private static async Task RefreshAsync(Entry entry)
    {
        var target = entry.Target;
        var snapshot = await ReadAsync(target.ProcessId, target.SessionId, target.ProcessStartTicksUtc)
            .ConfigureAwait(false);

        lock (Sync)
        {
            if (!Entries.TryGetValue(target.SessionId, out var current) || !ReferenceEquals(current, entry)) return;
            long now = Environment.TickCount64;
            entry.Reading = false;
            if (snapshot != null)
            {
                entry.Value = snapshot;
                entry.UpdatedAt = now;
                entry.Failures = 0;
                entry.NextReadAt = now + RefreshIntervalMs;
            }
            else
            {
                entry.Failures = Math.Min(entry.Failures + 1, 3);
                entry.NextReadAt = now + (entry.Failures switch
                {
                    1 => 6000,
                    2 => 20000,
                    _ => 60000,
                });
            }
        }
    }

    internal static async Task<Snapshot?> ReadAsync(int processId, int sessionId, long processStartTicksUtc,
        CancellationToken cancellationToken = default)
    {
        if (processId <= 0 || sessionId <= 0 || processStartTicksUtc <= 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        var token = deadline.Token;

        try
        {
            using var pipe = new NamedPipeClientStream(".", $"BetterGI.v2.status-p{processId}",
                PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(350, token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverPid) || serverPid != (uint)processId)
                return null;

            await pipe.WriteAsync("GET_STATUS\n"u8.ToArray(), token).ConfigureAwait(false);
            var data = ArrayPool<byte>.Shared.Rent(MaxResponseBytes);
            try
            {
                int length = 0;
                while (length < MaxResponseBytes)
                {
                    int count = await pipe.ReadAsync(data.AsMemory(length, MaxResponseBytes - length), token)
                        .ConfigureAwait(false);
                    if (count == 0) break;
                    int end = Array.IndexOf(data, (byte)'\n', length, count);
                    if (end >= 0)
                    {
                        var snapshot = JsonSerializer.Deserialize<Snapshot>(data.AsSpan(0, end), JsonOptions);
                        return snapshot is not null && snapshot.ProcessId == processId && snapshot.SessionId == sessionId
                            && snapshot.ProcessStartTicksUtc == processStartTicksUtc ? snapshot : null;
                    }
                    length += count;
                }

                return null;
            }
            finally { ArrayPool<byte>.Shared.Return(data); }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
            or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
