using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Session = SoulLink.Services.RdpSessionOperation.Session;

namespace SoulLink.Services;

internal static class RdpReconnectSession
{
    // A configured group policy overrides the local Terminal Server value.
    // An unknown policy must never authorize an unattended second login.
    internal static bool SingleSessionPerUser()
    {
        const string name = "fSingleSessionPerUser";
        using var policy = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services");
        if (policy?.GetValue(name) is { } configured) return configured is 1;
        using var local = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Terminal Server");
        return local?.GetValue(name) is 1;
    }

    internal enum Stage { Capture, Disconnected, Active, Automatic }
    internal readonly record struct Review(Session? Session, string? Refusal = null, bool NoLogin = false)
    {
        // The identity is known but Windows is still changing its station / transport.
        // Pin it during the wait, never treat this as permission to connect.
        internal Session? PendingLogin { get; init; }
        internal bool UnverifiedCandidate { get; init; }
    }

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(125);
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);
    internal const string Cancelled = "画面重连已取消或账号配置已变更。";
    internal const string ExistingLoginRequiresRecovery = "该账号已有 Windows 登录。SoulLink 无法指定原桌面，已保留会话。若原 RDP 客户端仍有恢复提示，请从原客户端恢复。";
    internal const string UnverifiedLoginRequiresRecovery = "Windows 登录可能仍在运行。无法确认重连会返回原桌面，已停止自动尝试。请点「重连画面」检查原会话。";
    internal const string NoExistingLogin = "未找到可恢复的 Windows 登录。若要开始新会话，请点账号的「打开画面」。";

    internal static Review Inspect(string user, string login, int pinnedId, Stage stage, Session? expected = null)
    {
        string? owner = RdpSessionOperation.ResolveOwner(user);
        if (owner == null || !string.Equals(user.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase) &&
            RdpSessionOperation.ResolveOwner(login) != owner)
            return new(null, "无法核实 RDP 登录名和配置账号属于同一 Windows 用户。");

        return FindByUserName(user, owner, WtsSessionQuery.Enumerate(), pinnedId,
            WtsSessionQuery.WTSGetActiveConsoleSessionId(), stage, expected,
            static id => RdpSessionOperation.Inspect(id, requireActualDisconnectedState: true));
    }

    // WTS supplies the current ID for the configured Windows user. An old
    // number is a consistency check, never a way to select another account.
    internal static Review FindByUserName(string user, string owner, IEnumerable<WtsSessionQuery.RawSession>? roster,
        int pinnedId, uint console, Stage stage, Session? expected, Func<int, Session?> inspect)
    {
        string bare = user.Trim().Split('\\')[^1].Split('@')[0];
        if (bare.Length == 0 || string.IsNullOrEmpty(owner)) return new(null, UnverifiedLoginRequiresRecovery);
        if (roster == null) return default;
        var matches = new List<Session?>();
        foreach (var row in roster)
        {
            if (!string.Equals(row.UserName, bare, StringComparison.OrdinalIgnoreCase))
            {
                if (pinnedId > 0 && row.Id == pinnedId)
                    return new(null, "原 Windows 会话号已由其他账号占用，已停止重连。");
                continue;
            }
            matches.Add(inspect(row.Id));
        }
        return Evaluate(matches, owner, pinnedId, console, stage, expected);
    }

    internal static Review Evaluate(IEnumerable<Session?>? candidates, string ownerSid, int pinnedId, uint console,
        Stage stage, Session? expected = null)
    {
        if (console == uint.MaxValue || (pinnedId > 0 && (uint)pinnedId == console))
            return new(null, "无法确认非控制台 RDP 会话，已停止重连。");
        if (candidates == null)
            return default;

        var inspected = candidates.ToArray();
        if (pinnedId > 0 && inspected.Any(session => session?.Id == pinnedId && session.OwnerSid != ownerSid))
            return new(null, "原 Windows 会话号已由其他账号占用，已停止重连。");

        var matching = inspected.OfType<Session>().Where(session => session.OwnerSid == ownerSid).ToArray();
        if (matching.Length > 1)
            return new(null, "同一 Windows 用户存在多个登录，无法唯一确认重连目标。");
        if (matching.FirstOrDefault() is { } login)
        {
            if ((pinnedId > 0 && login.Id != pinnedId) || (expected != null && !SameLogin(login, expected)))
                return new(null, "原 Windows 登录身份已变化，已停止重连。");
            if ((uint)login.Id == console || login.Station.StartsWith("console", StringComparison.OrdinalIgnoreCase))
                return new(null, "目标是物理控制台会话，已停止重连。");
            var pending = stage == Stage.Automatic ? new Review { PendingLogin = login } : default;
            if (inspected.Any(session => session == null))
                return pending;

            bool valid = RdpSessionOperation.IsSafeRdp(login, console);
            bool disconnected = (valid && login.State == "Disc") ||
                RdpSessionOperation.CanReuseDisconnectedLogin(login, console);
            return stage switch
            {
                Stage.Capture or Stage.Automatic when valid || disconnected => new(login),
                Stage.Disconnected when disconnected => new(login),
                Stage.Active when valid && login.State == "Active" => new(login),
                _ => pending
            };
        }

        if (inspected.Any(session => session == null))
            return stage == Stage.Automatic ? new Review { UnverifiedCandidate = true } : default;
        // Enumerate skips a row if WTSUserName is temporarily unavailable during a
        // transport change. Only wait for an already pinned login, never a new one.
        if (stage is Stage.Capture or Stage.Disconnected or Stage.Active &&
            expected is { Id: > 0, LogonTime: > 0 } && expected.Id == pinnedId &&
            !string.IsNullOrEmpty(ownerSid) && expected.OwnerSid == ownerSid)
            return default;
        if (stage == Stage.Automatic && expected == null && pinnedId <= 0) return new(null, NoLogin: true);
        return new(null, "原 Windows 登录已不存在，已停止重连。");
    }

    internal static async Task<Review> WaitAsync(Func<Review> inspect, Func<bool> stillAllowed,
        string timeoutMessage, CancellationToken cancellationToken, TimeSpan? limit = null,
        Func<Func<bool>, CancellationToken, Task<bool>>? checkCurrentAsync = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Time spent queued on the UI is not time spent waiting for Windows.
        // The outer attempt/cancellation still bounds the entire operation.
        Task<bool> AllowedAsync() => checkCurrentAsync == null ? Task.FromResult(stillAllowed()) :
            checkCurrentAsync(stillAllowed, cancellationToken);
        var remaining = limit ?? CheckTimeout;
        try
        {
            while (await AllowedAsync())
            {
                if (remaining <= TimeSpan.Zero) return new(null, timeoutMessage);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                deadline.CancelAfter(remaining);
                var result = await Task.Run(inspect, deadline.Token).WaitAsync(deadline.Token);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Token.ThrowIfCancellationRequested();
                remaining -= System.Diagnostics.Stopwatch.GetElapsedTime(started);
                if (!await AllowedAsync() || cancellationToken.IsCancellationRequested) break;
                if (result.Session != null || result.Refusal != null || result.NoLogin) return result;
                if (remaining <= TimeSpan.Zero) return new(null, timeoutMessage);
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                await Task.Delay(remaining < CheckInterval ? remaining : CheckInterval, deadline.Token);
                remaining -= System.Diagnostics.Stopwatch.GetElapsedTime(started);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested && await AllowedAsync())
                return new(null, timeoutMessage);
        }
        return new(null, Cancelled);
    }

    internal static bool SameLogin(Session actual, Session expected)
        => actual.Id == expected.Id && actual.OwnerSid == expected.OwnerSid && actual.LogonTime == expected.LogonTime;
}
