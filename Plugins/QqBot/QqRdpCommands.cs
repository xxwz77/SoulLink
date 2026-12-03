using System.Collections.Concurrent;
using System.Security.Cryptography;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal readonly record struct QqCommandOwner(string? GroupId, string MemberId);

internal sealed class QqRdpCommands
{
    internal sealed record Reply(string Text, MessagingTarget? Target = null, bool StartupCompleted = false,
        Action? PromptDelivered = null, string? ConfirmButton = null, bool Restarted = false);
    private sealed record Confirmation(MessagingTarget Target, string LogoffStamp, long Expires, string ButtonCode, bool Restart);
    private readonly ConcurrentDictionary<QqCommandOwner, Confirmation> _confirmations = new();
    private readonly Func<long> _now;

    internal QqRdpCommands() : this(() => Environment.TickCount64) { }
    internal QqRdpCommands(Func<long> now) => _now = now;
    internal bool HasPending => _confirmations.Values.Any(entry => entry.Expires > _now());
    internal void Clear() => _confirmations.Clear();
    internal bool Cancel(QqCommandOwner owner) => _confirmations.TryRemove(owner, out _);
    internal static bool Handles(string command) => command is "启动RDP" or "注销RDP" or "重启RDP"
        or "确认注销" or "取消注销" or "确认重启" or "取消重启";

    internal async Task<Reply> ExecuteAsync(QqCommandOwner owner, string command, string arg,
        MessagingTarget[] authorizedTargets, Func<MessagingTarget, bool> isAllowed,
        Func<string, string?> getLogoffStamp,
        Func<string, bool, Func<bool>, CancellationToken, string?, Task<(bool Completed, string Message)>> setRdp, CancellationToken ct,
        bool useScopeTarget = false, Func<string, string?>? getRestartStamp = null,
        Func<string, Func<bool>, CancellationToken, string, Task<(bool Completed, string Message)>>? restartRdp = null)
    {
        ct.ThrowIfCancellationRequested();
        var available = authorizedTargets.Where(t => t.Id != QuickActionPlan.PrimaryId).ToArray();
        bool restart = command is "重启RDP" or "确认重启" or "取消重启";
        string action = restart ? "重启" : "注销";
        string commandName = action + "RDP";
        string confirm = "确认" + action;
        string noPending = $"当前没有等待确认的{action}请求";
        if (command is "取消注销" or "取消重启")
        {
            return new(arg.Length == 0 && _confirmations.TryGetValue(owner, out var pending) && pending.Restart == restart &&
                _confirmations.TryRemove(new KeyValuePair<QqCommandOwner, Confirmation>(owner, pending))
                ? $"已取消本次{action}。" : noPending + "。");
        }
        if (restart && (getRestartStamp == null || restartRdp == null))
            return new("请更新 SoulLink 主程序后使用 QQ 重启功能。");
        if (command is "确认注销" or "确认重启")
        {
            if (!_confirmations.TryGetValue(owner, out var pending) || pending.Restart != restart)
                return new($"{noPending}，请先发送「{commandName}」。");
            if (pending.Expires <= _now())
            {
                _confirmations.TryRemove(new KeyValuePair<QqCommandOwner, Confirmation>(owner, pending));
                return new($"{action}确认已超时，请重新发送「{commandName}」。");
            }
            if (arg.Length != 0 && owner.GroupId != null) return new($"请直接发送「{confirm}」。");
            if (arg.Length != 0 && arg != pending.ButtonCode)
                return new($"该{action}确认按钮已失效，请核对最新的{action}提示。");
            if (!_confirmations.TryRemove(new KeyValuePair<QqCommandOwner, Confirmation>(owner, pending)))
                return new($"{noPending}，请先发送「{commandName}」。");
            var expected = pending.Target;
            var confirmed = available.Where(t => t.Id == expected.Id && t.RdpTargetStamp == expected.RdpTargetStamp &&
                string.Equals(t.User, expected.User, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (confirmed is not [var target] || !isAllowed(target)) return new($"该会话或授权已变更，本次{action}已取消。");
            if (restart)
            {
                var restarted = await restartRdp!(target.Id, () => isAllowed(target), ct, pending.LogoffStamp).ConfigureAwait(false);
                return new(restarted.Message, isAllowed(target) ? target : null, restarted.Completed, Restarted: restarted.Completed);
            }
            var (_, message) = await setRdp(target.Id, false, () => isAllowed(target), ct, pending.LogoffStamp).ConfigureAwait(false);
            return new(message, target);
        }
        if (command is not ("启动RDP" or "注销RDP" or "重启RDP")) throw new ArgumentException("无法识别 RDP 操作。", nameof(command));
        Cancel(owner);
        if (available.Length == 0) return new("你在此对话中没有获准操作的 RDP 会话。");
        string send = owner.GroupId == null ? "发送" : "@机器人发送";
        if (arg.Length == 0 && useScopeTarget)
        {
            if (available.Length != 1) return new("无法唯一确定已授权的会话。");
            arg = available[0].Id;
        }
        if (arg.Length == 0)
        {
            var list = string.Join("\n", available.Select(t => t.Name + " · " + t.Id));
            return new($"请选择要{(command == "启动RDP" ? "启动" : action)}的会话，{send}「{command} 会话名或ID」。\n" +
                (list.Length > 1600 ? list[..1600] + "…" : list));
        }
        var targets = available.Where(t => t.Id == arg).ToArray();
        if (targets.Length == 0) targets = available.Where(t => t.Name == arg ||
            string.Equals(t.User, arg, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (targets is not [var selected] || !isAllowed(selected))
            return new("无法唯一确定已授权的会话，请使用列表中的会话 ID。");
        if (command == "启动RDP")
        {
            var (completed, message) = await setRdp(selected.Id, true, () => isAllowed(selected), ct, null).ConfigureAwait(false);
            return new(message, selected, completed);
        }
        var stamp = restart ? getRestartStamp!(selected.Id) : getLogoffStamp(selected.Id);
        if (stamp == null || !isAllowed(selected))
            return new(restart ? "未找到可核实的本机 RDP 登录，无法重启。请确认目标会话已登录且已授权。"
                : "无法核实当前可注销的 RDP 会话，请检查目标会话和授权。");
        string buttonCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        string confirmHint = owner.GroupId == null ? $"请在 60 秒内点「{confirm}」，也可在此私聊发送同名指令。"
            : $"请在 60 秒内在此对话{send}「{confirm}」。";
        string description = restart ? $"重启「{selected.Name}」会注销会话并关闭其中的程序。确认原会话退出后将重新登录。"
            : $"注销「{selected.Name}」将关闭该会话中的程序。";
        return new(description + confirmHint,
            selected, PromptDelivered: () =>
            {
                if (!ct.IsCancellationRequested && isAllowed(selected))
                    _confirmations[owner] = new(selected, stamp, _now() + 60_000, buttonCode, restart);
            }, ConfirmButton: owner.GroupId == null ? confirm + " " + buttonCode : null);
    }
}
