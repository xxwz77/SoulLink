using System.Collections.Concurrent;
using System.Security.Cryptography;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal readonly record struct QqCommandOwner(string? GroupId, string MemberId);

internal sealed class QqRdpCommands
{
    private sealed record Confirmation(string TargetId, string User, string RdpTargetStamp, string Code, long Expires);
    private readonly ConcurrentDictionary<QqCommandOwner, Confirmation> _confirmations = new();
    private readonly Func<long> _now;

    internal QqRdpCommands() : this(() => Environment.TickCount64) { }
    internal QqRdpCommands(Func<long> now) => _now = now;
    internal bool HasPending => _confirmations.Values.Any(entry => entry.Expires > _now());
    internal void Clear() => _confirmations.Clear();
    internal static bool Handles(string command) => command is "启动RDP" or "注销RDP" or "确认注销";

    internal async Task<string> ExecuteAsync(QqCommandOwner owner, string command, string arg,
        MessagingTarget[] authorizedTargets, Func<MessagingTarget, bool> isAllowed,
        Func<string, bool, Func<bool>, CancellationToken, Task<string>> setRdp, CancellationToken ct,
        bool useScopeTarget = false)
    {
        ct.ThrowIfCancellationRequested();
        var available = authorizedTargets.Where(t => t.Id != QuickActionPlan.PrimaryId).ToArray();
        if (command == "确认注销")
        {
            if (!_confirmations.TryGetValue(owner, out var pending) || pending.Expires <= _now() || pending.Code != arg ||
                !_confirmations.TryRemove(new KeyValuePair<QqCommandOwner, Confirmation>(owner, pending)))
                return "确认码无效或已过期，请重新选择要注销的会话。";
            var confirmed = available.FirstOrDefault(t => t.Id == pending.TargetId && t.RdpTargetStamp == pending.RdpTargetStamp &&
                string.Equals(t.User, pending.User, StringComparison.OrdinalIgnoreCase));
            if (confirmed == null || !isAllowed(confirmed)) return "该会话的授权已变更。";
            return await setRdp(confirmed.Id, false, () => isAllowed(confirmed), ct).ConfigureAwait(false);
        }
        if (command is not ("启动RDP" or "注销RDP")) throw new ArgumentException("无法识别 RDP 操作。", nameof(command));
        if (available.Length == 0) return "你在此对话中没有获准操作的 RDP 会话。";
        string send = owner.GroupId == null ? "发送" : "@机器人发送";
        if (arg.Length == 0 && useScopeTarget)
        {
            if (available.Length != 1) return "无法唯一确定已授权的会话。";
            arg = available[0].Id;
        }
        if (arg.Length == 0)
        {
            var list = string.Join("\n", available.Select(t => t.Name + " · " + t.Id));
            return $"请选择要{(command == "启动RDP" ? "启动" : "注销")}的会话，{send}「{command} 会话名或ID」。\n" +
                (list.Length > 1600 ? list[..1600] + "…" : list);
        }
        var targets = available.Where(t => t.Id == arg).ToArray();
        if (targets.Length == 0) targets = available.Where(t => t.Name == arg ||
            string.Equals(t.User, arg, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (targets.Length != 1 || !isAllowed(targets[0])) return "无法唯一确定已授权的会话，请使用列表中的会话 ID。";
        var target = targets[0];
        if (command == "启动RDP")
            return await setRdp(target.Id, true, () => isAllowed(target), ct).ConfigureAwait(false);
        string code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        _confirmations[owner] = new(target.Id, target.User, target.RdpTargetStamp, code, _now() + 60000);
        return $"注销「{target.Name}」（{target.Id}）将关闭该会话中的程序。请在 60 秒内在此对话{send}「确认注销 {code}」。";
    }
}
