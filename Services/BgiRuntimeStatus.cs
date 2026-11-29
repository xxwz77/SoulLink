using System;
using System.Buffers;
using System.Collections.Generic;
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
