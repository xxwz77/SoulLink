using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class WebServer
{
    private const string TrustedWorkbenchPath = "/api/session-trust/workbench";
    private sealed record TrustedActionEdit(string Name, int DelaySeconds);
    private sealed record TrustedFlowEdit(string Name, bool Paused);

    internal static Task<object> TrustedWorkbenchAsync(string path, IReadOnlyDictionary<string, string> query,
        JsonElement body, SessionTrustHost.Scope scope, SessionTrustHost.Target target, CancellationToken ct)
    {
        if (scope.Access != "full" || target.SessionId <= 0 || target.Id != scope.Target ||
            target.SessionId != scope.SessionId || target.Binding != scope.Binding ||
            Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher)
            return Task.FromResult(WorkbenchError("此授信未授予此会话的工作台访问权限。"));

        return dispatcher.InvokeAsync(() =>
        {
            var config = App.Config;
            bool Authorized() => !ct.IsCancellationRequested && ReferenceEquals(config, App.Config) &&
                SessionTrustHost.Resolve(scope) == target;
            return DispatchTrustedWorkbench(config, target, path, query, body, Authorized);
        }, DispatcherPriority.Normal, ct).Task;
    }

    private static object DispatchTrustedWorkbench(AppConfig config, SessionTrustHost.Target target, string path,
        IReadOnlyDictionary<string, string> query, JsonElement body, Func<bool> authorized)
    {
        if (!authorized() || WorkbenchAccount(config, target.Id) is not { } account ||
            !string.Equals(account.UserName, target.User, StringComparison.OrdinalIgnoreCase) ||
            !config.Settings.IsRemoteControlEnabledFor(account.Id))
            return WorkbenchError("授信会话已变更或未启用远控权限。");

        return path switch
        {
            TrustedWorkbenchPath when query.Count == 0 && body.ValueKind == JsonValueKind.Undefined =>
                TrustedWorkbenchList(config, account, target.Label),
            TrustedWorkbenchPath + "/item" when query.Count == 2 && body.ValueKind == JsonValueKind.Undefined &&
                query.TryGetValue("kind", out var kind) && query.TryGetValue("id", out var id) =>
                TrustedWorkbenchItem(config, account, target, kind, id),
            TrustedWorkbenchPath + "/save" when query.Count == 0 =>
                TrustedWorkbenchSave(config, account, target, body, authorized),
            _ => WorkbenchError("此授信工作台入口不支持该操作或请求参数。")
        };
    }

    private static object TrustedWorkbenchList(AppConfig config, Account account, string label)
    {
        var actions = config.Actions.Where(action => action != null && IsTrustedWorkbenchId(action.Id))
            .GroupBy(action => action.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.First()).Where(action => IsTrustedWorkbenchAction(action, account)).Select(action => new
            {
                id = action.Id, accountId = account.Id, name = action.Name, canRun = false, canEdit = true,
                summary = action.Kind switch { ActionKind.Close => "关闭", ActionKind.Restart => "重启", _ => "启动" }
            }).ToArray();
        var flows = config.Automations.Where(flow => flow != null && IsTrustedWorkbenchId(flow.Id))
            .GroupBy(flow => flow.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.First()).Where(flow => IsTrustedWorkbenchFlow(config, account, flow)).Select(flow => new
            {
                id = flow.Id, accountId = account.Id, name = flow.DisplayName, canRun = false, canEdit = true,
                summary = flow.Paused ? "已暂停" : flow.Enabled ? "已启用" : "未启用"
            }).ToArray();
        return new { ok = true, accounts = new[] { new { id = account.Id, name = label } }, actions, automations = flows };
    }

    private static object TrustedWorkbenchItem(AppConfig config, Account account, SessionTrustHost.Target target, string kind, string id)
    {
        if (!IsTrustedWorkbenchId(id)) return WorkbenchError("工作台项目标识无效。");
        if (kind == "action" && FindWorkbenchAction(config, id) is { } action && IsTrustedWorkbenchAction(action, account))
            return TrustedWorkbenchDetail(target, kind, id, new TrustedActionEdit(action.Name, action.DelaySeconds));
        if (kind == "automation" && FindTrustedWorkbenchFlow(config, account, id) is { } flow)
            return TrustedWorkbenchDetail(target, kind, id, new TrustedFlowEdit(flow.DisplayName, flow.Paused));
        return WorkbenchError("项目不属于此授信会话或包含会话外的操作。");
    }

    private static object TrustedWorkbenchDetail<T>(SessionTrustHost.Target target, string kind, string id, T item) =>
        new { ok = true, item, revision = TrustedWorkbenchRevision(target, kind, id, item), canRun = false };

    private static string TrustedWorkbenchRevision<T>(SessionTrustHost.Target target, string kind, string id, T item)
        => WorkbenchRevision(new { target.Id, target.Binding, target.SessionId, Kind = kind, ItemId = id, Item = item });

    private static object TrustedWorkbenchSave(AppConfig config, Account account, SessionTrustHost.Target target,
        JsonElement body, Func<bool> authorized)
    {
        if (!HasTrustedWorkbenchFields(body, 4, "kind", "id", "revision", "item") ||
            ReadTrustedWorkbenchString(body, "kind") is not { } kind ||
            ReadTrustedWorkbenchString(body, "id") is not { } id || !IsTrustedWorkbenchId(id) ||
            ReadTrustedWorkbenchString(body, "revision") is not { Length: 64 } revision ||
            !body.TryGetProperty("item", out var item))
            return WorkbenchError("授信编辑只接受项目标识、版本和允许的字段。");

        if (kind == "action" && FindWorkbenchAction(config, id) is { } action && IsTrustedWorkbenchAction(action, account))
            return SaveTrustedWorkbenchAction(config, action, target, revision, item, authorized);
        if (kind == "automation" && FindTrustedWorkbenchFlow(config, account, id) is { } flow)
            return SaveTrustedWorkbenchFlow(config, account, flow, target, revision, item, authorized);
        return WorkbenchError("项目不属于此授信会话或包含会话外的操作。");
    }

    private static object SaveTrustedWorkbenchAction(AppConfig config, ActionItem action, SessionTrustHost.Target target,
        string revision, JsonElement item, Func<bool> authorized)
    {
        var old = new TrustedActionEdit(action.Name, action.DelaySeconds);
        if (!HasTrustedWorkbenchFields(item, 1, "name", "delaySeconds") || !ReadTrustedWorkbenchName(item, old.Name, out string name))
            return WorkbenchError("只能编辑快捷动作名称和执行前延时。");
        int delay = old.DelaySeconds;
        if (item.TryGetProperty("delaySeconds", out var delayValue) &&
            (delayValue.ValueKind != JsonValueKind.Number || !delayValue.TryGetInt32(out delay) || delay is < 0 or > 86400))
            return WorkbenchError("执行前延时须在 0–86400 秒之间。");
        if (revision != TrustedWorkbenchRevision(target, "action", action.Id, old))
            return WorkbenchError("快捷动作已更新，请重新打开。");
        if (!authorized()) return WorkbenchError("授信会话已变更。");
        action.Name = name;
        action.DelaySeconds = delay;
        ConfigStore.Save(config);
        RefreshWorkbenchActions();
        return new { ok = true, id = action.Id, message = "已保存此会话的快捷动作。" };
    }

    private static object SaveTrustedWorkbenchFlow(AppConfig config, Account account, AutomationFlow flow,
        SessionTrustHost.Target target, string revision, JsonElement item, Func<bool> authorized)
    {
        var old = new TrustedFlowEdit(flow.DisplayName, flow.Paused);
        if (!HasTrustedWorkbenchFields(item, 1, "name", "paused") || !ReadTrustedWorkbenchName(item, old.Name, out string name) ||
            (item.TryGetProperty("paused", out var pause) && pause.ValueKind != JsonValueKind.True))
            return WorkbenchError("只能修改流程名称或暂停该流程。恢复执行请在电脑端操作。");
        bool shouldPause = item.TryGetProperty("paused", out _);
        bool saved = false;
        bool stale = false;
        if (!FlowRunner.TryEditIdleFlow(flow.Id, () =>
        {
            stale = revision != TrustedWorkbenchRevision(target, "automation", flow.Id,
                new TrustedFlowEdit(flow.DisplayName, flow.Paused));
            if (stale || !IsTrustedWorkbenchFlow(config, account, flow) || !authorized()) return;
            if (name != flow.DisplayName)
            {
                flow.Name = name;
                flow.AutoName = false;
            }
            if (shouldPause && !flow.Paused)
            {
                flow.Paused = true;
                flow.ResetScheduleScan();
            }
            saved = true;
        })) return WorkbenchError("流程正在运行，请稍后保存。");
        if (!saved) return WorkbenchError(stale ? "自动化已更新，请重新打开。" : "授信会话已变更。");
        ConfigStore.Save(config);
        RefreshWorkbenchActions();
        return new { ok = true, id = flow.Id, message = "已保存此会话的自动化设置。" };
    }

    private static bool IsTrustedWorkbenchAction(ActionItem action, Account account) =>
        action.AccountId == account.Id && !QuickActionPlan.IsBatch(action) && Enum.IsDefined(action.Kind);

    private static AutomationFlow? FindTrustedWorkbenchFlow(AppConfig config, Account account, string id)
        => config.Automations.Where(flow => flow?.Id == id).Take(2).ToArray() is [var flow] &&
            IsTrustedWorkbenchFlow(config, account, flow) ? flow : null;

    private static bool IsTrustedWorkbenchFlow(AppConfig config, Account account, AutomationFlow flow)
    {
        if (flow.AccountId != account.Id || flow.Nodes == null || flow.Edges == null ||
            flow.Nodes.Count > 500 || flow.Edges.Count > 1000) return false;
        foreach (var node in flow.Nodes)
        {
            if (node == null || FlowNodeCatalog.Get(node.Type) == null ||
                node.Type is FlowNodeType.ActJoinRoom or FlowNodeType.ActSendQqScreenshot or FlowNodeType.ActSendThirdPartyNotification
                    or FlowNodeType.ActModuleAction ||
                node.Params?.Keys.Any(key => key.Equals("accountId", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("account", StringComparison.OrdinalIgnoreCase) || key.Equals("sessionId", StringComparison.OrdinalIgnoreCase)) == true)
                return false;
            if (!string.IsNullOrWhiteSpace(node.Get("user")) &&
                FlowActionBinding.ResolveTarget(node, flow.AccountId, config, out _)?.Id != account.Id) return false;
            if (node.Type == FlowNodeType.ActRunAction &&
                (FlowActionBinding.Resolve(node, flow.AccountId, config, out _, out _) is not { } action ||
                    !IsTrustedWorkbenchAction(action, account))) return false;
        }
        return true;
    }

    private static bool IsTrustedWorkbenchId(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool HasTrustedWorkbenchFields(JsonElement element, int minimum, params string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(property => fields.Contains(property.Name, StringComparer.Ordinal) && seen.Add(property.Name)) &&
            seen.Count >= minimum;
    }

    private static string? ReadTrustedWorkbenchString(JsonElement element, string name) => element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadTrustedWorkbenchName(JsonElement item, string current, out string name)
    {
        name = current;
        if (!item.TryGetProperty("name", out _)) return true;
        name = ReadTrustedWorkbenchString(item, "name")?.Trim() ?? "";
        return name.Length is > 0 and <= 128 && !name.Any(char.IsControl);
    }
}
