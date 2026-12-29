using System;
using System.Collections.Generic;
using SoulLink.Models;

namespace SoulLink.Controls;

internal static class FlowCanvasNodePresentation
{
    internal enum GroupPhase { Running, Paused, Stopping }
    internal sealed record GroupEvidence(string AccountId, string User, string Group, GroupPhase Phase, long ReadAt);
    internal readonly record struct ContactScope(string AccountId, string User, string Group, string Expected, bool Negated);
    internal readonly record struct NodeText(string Title, string Summary, string Detail);

    internal static bool IsGroupCondition(FlowNode node) => node.IsGroupStatusContact;

    private static NodeText RecordingText(FlowNode node)
    {
        string user = node.Get("user").Trim();
        if (user.Length == 0) user = "所属会话";
        bool replay = node.Type == FlowNodeType.ActSaveRecording;
        string path = replay ? FlowNodeCatalog.RecordingPathTemplate : FlowNodeCatalog.ContinuousRecordingPathTemplate;
        string detail = $"{user}\n默认保存路径\n主程序目录\\{path}\n{FlowNodeCatalog.RecordingSetup}";
        if (replay)
        {
            var (before, after) = FlowNodeCatalog.ReplayWindow(node);
            string window = FlowNodeCatalog.LegacyReplay(node) ? $"前后各 {before} 秒（旧版）"
                : (before == 0 ? "全部缓存" : $"前 {before} 秒") + (after == 0 ? " · 立即保存" : $" + 后 {after} 秒");
            return new(node.Title, $"{window}\n{FlowNodeCatalog.RecordingFolder}", window + "\n" + detail);
        }
        if (node.Type == FlowNodeType.ActStopRecording)
        {
            int delay = node.GetInt("delaySeconds", 5);
            string stop = delay == 0 ? "立即停止" : $"{delay} 秒后停止";
            string wait = node.GetBool("waitForSave", true) ? "等待保存" : "不等待保存";
            return new(node.Title, $"{stop} · {wait}\n{user}", "只能停止本流程为同一用户启动的录制。\n" + detail);
        }
        string mode = node.Get("stopMode", "manual") switch
        {
            "manual" => "停止节点结束",
            "timed" => $"定时 {node.GetInt("durationSeconds", 600)} 秒",
            "flow" => "分支完成结束",
            _ => "停止方式无效"
        };
        string summary = $"预录 {node.GetInt("beforeSeconds", 5)} 秒 · {mode}\n{node.Get("name", "自动录制")}";
        return new(node.Title, summary, $"{summary}\n安全上限 {node.GetInt("maxMinutes", 120)} 分钟\n{detail}");
    }

    internal static ContactScope Scope(FlowNode node, string accountId) =>
        new(accountId, node.Get("user"), node.Get("group"), node.Get("expect", "finished"), node.Negated);

    internal static Dictionary<string, ContactScope> CaptureScopes(AutomationFlow flow)
    {
        var scopes = new Dictionary<string, ContactScope>(StringComparer.OrdinalIgnoreCase);
        foreach (FlowNode node in flow.Nodes)
            if (IsGroupCondition(node)) scopes[node.Id] = Scope(node, flow.AccountId);
        return scopes;
    }

    internal static NodeText? Describe(FlowNode node, string accountId, PlcNodeState? predicate, GroupEvidence? observed, long now)
    {
        if (FlowNodeCatalog.IsSystemCommand(node.Type))
        {
            string commandMode = node.Type == FlowNodeType.ActPowerOptions
                ? node.Get("power") switch { "shutdown" => "整机关机", "restart" => "整机重启", _ => "未选择操作" }
                : node.Get("shellMode", "powershell") switch
                {
                    "powershell" => "PowerShell", "cmd" => "CMD", "bat" => "BAT 脚本", "file" => "BAT 文件", _ => "未知类型"
                };
            string commandUser = node.Get("user").Trim();
            return new(node.Title, $"{commandMode}\n{(commandUser.Length == 0 ? "所属会话" : commandUser)}", FlowNodeCatalog.Get(node.Type)?.Desc ?? "当前构建不支持此动作。");
        }
        if (node.Type == FlowNodeType.ActCoopWaitRoomOffline)
        {
            string user = node.Get("user").Trim();
            string role = FlowNodeCatalog.ReadCoopRole(node) switch
            {
                "auto" => "自动匹配唯一角色", "main" => "大号", "alternate" => "小号", _ => "指定角色"
            };
            return new(node.Title, $"{(user.Length == 0 ? "所属会话" : user)} · {role}",
                "只退出联机狗粮候车，保留 Windows 会话和已发车的席位。");
        }
        if (FlowNodeCatalog.IsRecording(node.Type))
            return RecordingText(node);
        if (node.Type == FlowNodeType.TrigManual && !node.Negated && predicate?.Deferred != true)
            return predicate?.Output == true
                ? new(node.Title, "本轮已触发", "等待期间保留本轮触发，无需重复点击。")
                : new(node.Title, "等待手动触发", "点击「立即运行」开始本轮。");
        if (IsGroupCondition(node))
        {
            string group = GroupName(node.Get("group"));
            string title = group.Length == 0 ? node.Title : $"{group} · 配置组状态";
            string expect = node.Get("expect", "finished") switch
            {
                "never" => "从没跑过",
                "running" => "执行中",
                "finished" or "done" => "已完成",
                "failed" => "失败或被取消",
                _ => "选择无效"
            };
            string condition = group.Length == 0 ? "未选择配置组"
                : !HasAccount(node, accountId) ? "未选择目标账号"
                : predicate?.Deferred == true ? "待判定"
                : predicate is not { Available: true } ? "判定数据不可用"
                : predicate.Value ? "触点满足" : "触点不满足";
            string actual = predicate?.ObservedGroupState switch
            {
                "Finished" => "最近一次已完成",
                "Failed" => "最近一次失败",
                "Cancelled" => "最近一次已取消",
                "Interrupted" => "最近一次已中断",
                "Running" => "该组当前运行",
                "Never" => "今日无运行记录",
                _ => ActualGroup(group, node, accountId, observed, now),
            };
            return new(title, $"期望：{expect}\n{condition} · {actual}",
                $"配置组：{OrNotSelected(group)}\n期望状态：{expect}\n条件判定：{condition}{(node.Negated ? "（触点已取反）" : "")}\n账号实况：{actual}");
        }
        if (node.Type is not (FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon or FlowNodeType.ActStartBgi))
            return null;

        bool oneDragon = node.Type == FlowNodeType.ActStartOneDragon;
        bool groupAction = node.Type == FlowNodeType.ActStartGroups;
        string name = GroupName(node.Get(oneDragon ? "name" : "groups"));
        string mode = node.Get(FlowNodeCatalog.BgiQueueModeKey, FlowNodeCatalog.BgiQueueOff);
        bool queue = node.Type != FlowNodeType.ActStartBgi && FlowNodeCatalog.IsBgiAssistantEnabled(mode);
        string targetLabel = groupAction ? "配置组" : "一条龙";
        bool selectedByBgi = oneDragon && mode == FlowNodeCatalog.BgiQueueOff && name.Length == 0;
        string target = selectedByBgi ? "BetterGI 当前所选的一条龙" : OrNotSelected(name);
        string launch = FlowNodeCatalog.ReadLaunchMode(node) switch
        {
            FlowNodeCatalog.LaunchModeChildProcess => "子进程",
            FlowNodeCatalog.LaunchModeExplorer => "资源管理器",
            FlowNodeCatalog.LaunchModeHiddenBat => "隐藏 BAT",
            _ => "启动方式无效"
        };
        // FlowRunner sends every supported tea-assistant alias via SubmitQuickActionAsync (Preempt).
        string channel = queue ? "茶包助手 · 打断立即执行"
            : node.Type != FlowNodeType.ActStartBgi && mode != FlowNodeCatalog.BgiQueueOff
                ? "茶包助手设置无效" : $"直接启动 · {launch}";
        string actualGroup = groupAction ? ActualGroup(name, node, accountId, observed, now) : "实况未核实";
        string subtitle = node.Type != FlowNodeType.ActStartBgi && name.Length == 0 && !selectedByBgi
            ? $"未选择{targetLabel}" : channel;
        string status = !HasAccount(node, accountId) ? "未选择目标账号" : actualGroup;
        string titleText = name.Length > 0 && node.Type != FlowNodeType.ActStartBgi ? $"{name} · {node.Title}" : node.Title;
        string detail = node.Type == FlowNodeType.ActStartBgi
            ? $"启动参数：{(string.IsNullOrWhiteSpace(node.Get("args")) ? "未设置" : "已设置")}"
            : $"{targetLabel}：{target}";
        return new(titleText, $"{subtitle}\n{status}",
            $"{detail}\n配置通道：{channel}\n账号实况：{status}\n本节点动作回执、任务启动及完成：未核实");
    }

    private static bool HasAccount(FlowNode node, string accountId) =>
        !string.IsNullOrWhiteSpace(accountId) || !string.IsNullOrWhiteSpace(node.Get("user"));

    private static string OrNotSelected(string text) => text.Length == 0 ? "未选择" : text;
    private static string GroupName(string text) => text.Trim().Trim('"').Trim()
        .Replace('\r', ' ').Replace('\n', ' ');

    private static string ActualGroup(string selected, FlowNode node, string accountId, GroupEvidence? evidence, long now)
    {
        if (selected.Length == 0 || evidence == null || string.IsNullOrWhiteSpace(accountId)
            || now - evidence.ReadAt is < 0 or > 2000
            || !string.Equals(accountId, evidence.AccountId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(selected, evidence.Group, StringComparison.OrdinalIgnoreCase))
            return "实况未核实";
        string targetUser = node.Get("user").Trim();
        if (targetUser.Length > 0 && !string.Equals(targetUser, evidence.User, StringComparison.OrdinalIgnoreCase))
            return "实况未核实";
        return evidence.Phase switch
        {
            GroupPhase.Stopping => "该组正在停止",
            GroupPhase.Paused => "该组当前暂停",
            GroupPhase.Running => "该组当前运行",
            _ => "实况未核实"
        };
    }
}
