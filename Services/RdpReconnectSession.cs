using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Session = SoulLink.Services.RdpSessionOperation.Session;

namespace SoulLink.Services;

internal static class RdpReconnectSession
{
    internal enum Stage { Capture, Disconnected, Active }
    internal readonly record struct Review(Session? Session, string? Refusal = null);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(125);
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);
    internal const string Cancelled = "画面重连已取消或账号配置已变更。";

    internal static Review Inspect(string user, string login, int pinnedId, Stage stage, Session? expected = null)
    {
        string? owner = RdpSessionOperation.ResolveOwner(user);
        if (owner == null || RdpSessionOperation.ResolveOwner(login) != owner)
            return new(null, "无法核实 RDP 登录名和配置账号属于同一 Windows 用户。");

        string bare = user.Split('\\')[^1].Split('@')[0];
        var roster = WtsSessionQuery.Enumerate();
        return Evaluate(roster?.Where(session => session.Id == pinnedId ||
                string.Equals(session.UserName, bare, StringComparison.OrdinalIgnoreCase))
            .Select(session => RdpSessionOperation.Inspect(session.Id, requireActualDisconnectedState: true)),
            owner, pinnedId, WtsSessionQuery.WTSGetActiveConsoleSessionId(), stage, expected);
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
            if (inspected.Any(session => session == null))
                return default;

            bool valid = RdpSessionOperation.IsSafeRdp(login, console);
            bool disconnected = (valid && login.State == "Disc") ||
                RdpSessionOperation.CanReuseDisconnectedLogin(login, console);
            return stage switch
            {
                Stage.Capture when valid || disconnected => new(login),
                Stage.Disconnected when disconnected => new(login),
                Stage.Active when valid && login.State == "Active" => new(login),
                _ => default
            };
        }

        return inspected.Any(session => session == null)
            ? default
            : new(null, "原 Windows 登录已不存在，已停止重连。");
    }

    internal static async Task<Review> WaitAsync(Func<Review> inspect, Func<bool> stillAllowed,
        string timeoutMessage, CancellationToken cancellationToken, TimeSpan? limit = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit ?? CheckTimeout);
        try
        {
            while (stillAllowed())
            {
                var result = await Task.Run(inspect, deadline.Token).WaitAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (!stillAllowed() || cancellationToken.IsCancellationRequested) break;
                if (result.Session != null || result.Refusal != null) return result;
                await Task.Delay(CheckInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested && stillAllowed())
                return new(null, timeoutMessage);
        }
        return new(null, Cancelled);
    }

    private static bool SameLogin(Session actual, Session expected)
        => actual.Id == expected.Id && actual.OwnerSid == expected.OwnerSid && actual.LogonTime == expected.LogonTime;
}
