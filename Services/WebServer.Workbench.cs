using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly JsonSerializerOptions WorkbenchJson = new(JsonSerializerDefaults.Web);
    private static readonly object WorkbenchRunGate = new();
    private static readonly ConcurrentDictionary<string, WorkbenchJob> WorkbenchJobs = new(StringComparer.Ordinal);

    private sealed record WorkbenchRequest(string? Kind, string? Id, string? AccountId, string? Revision, JsonElement Item,
        bool ConfirmMultiple = false, string[]? PlanAccounts = null);
    private sealed record ActionDefinition(string Name, string ExePath, string Arguments, ActionKind Kind,
        int DelaySeconds, bool StopBgiFirst, bool CloseGenshin, int StopWaitSeconds, BgiQueueMode BgiQueueMode,
        bool ResumeAfterPreempt);
    private sealed record FlowDefinition(string Name, bool Enabled, bool Paused, List<FlowNode> Nodes, List<FlowEdge> Edges);
    private sealed record WorkbenchResult(bool Ok, string Message, string[] Steps);
    private sealed class WorkbenchJob(string id, string kind, string itemId, string accountId)
    {
        internal readonly string Id = id;
        internal readonly string Kind = kind;
        internal readonly string ItemId = itemId;
        internal readonly string AccountId = accountId;
        internal volatile WorkbenchResult? Result;
        internal long FinishedAt;
    }

    private static async Task HandleWorkbenchAsync(HttpListenerContext ctx, string path, string method)
    {
        if (!IsAuthorized(ctx))
        {
            await WriteJson(ctx, WorkbenchError("未登录"), 401);
            return;
        }

        WorkbenchRequest? request = null;
        if (method == "POST" && path is "/api/workbench/save" or "/api/workbench/run" or "/api/workbench/delete" or "/api/workbench/copy")
        {
            if (ctx.Request.ContentLength64 is <= 0 or > 524288 ||
                ctx.Request.ContentType?.Split(';', 2)[0].Trim() != "application/json")
            {
                await WriteJson(ctx, WorkbenchError("需要有效的 JSON 请求，最大 512 KB"));
                return;
            }
            try { request = await JsonSerializer.DeserializeAsync<WorkbenchRequest>(ctx.Request.InputStream, WorkbenchJson); }
            catch (JsonException)
            {
                await WriteJson(ctx, WorkbenchError("请求格式无效"));
                return;
            }
        }

        var kind = ctx.Request.QueryString["kind"] ?? "";
        var id = ctx.Request.QueryString["id"] ?? "";
        object response = await Application.Current.Dispatcher.InvokeAsync<object>(() => (method, path) switch
        {
            ("GET", "/api/workbench") => WorkbenchList(App.Config),
            ("GET", "/api/workbench/item") => WorkbenchItem(App.Config, kind, id),
            ("GET", "/api/workbench/copy") => WorkbenchCopyService.Preview(App.Config, kind, id,
                account => WorkbenchCanControl(App.Config, account.Id)),
            ("GET", "/api/workbench/run") => WorkbenchJobStatus(App.Config, id),
            ("POST", "/api/workbench/save") when request != null => WorkbenchSave(App.Config, request),
            ("POST", "/api/workbench/run") when request != null => WorkbenchStart(App.Config, request),
            ("POST", "/api/workbench/delete") when request != null => WorkbenchDeleteAction(App.Config, request),
            ("POST", "/api/workbench/copy") when request != null => WorkbenchCopy(App.Config, request),
            _ => WorkbenchError("请求方式不匹配")
        }).Task.ConfigureAwait(false);
        if (response is WorkbenchCopyPreview or WorkbenchCopyResult)
            response = JsonSerializer.SerializeToElement(response, WorkbenchJson);
        await WriteJson(ctx, response);
    }

    private static object WorkbenchError(string message) => new { ok = false, error = message, message };

    private static Account? WorkbenchAccount(AppConfig config, string? id)
        => AccountScope.Accounts(config).FirstOrDefault(account => account.Id == id);

    private static bool WorkbenchCanControl(AppConfig config, string? id)
        => WorkbenchAccount(config, id) != null && config.Settings.IsRemoteControlEnabledFor(id);

    private static WorkbenchCopyResult WorkbenchCopy(AppConfig config, WorkbenchRequest request)
    {
        var result = WorkbenchCopyService.Copy(config, request.Kind ?? "", request.Id ?? "", request.AccountId ?? "",
            request.Revision ?? "", request.ConfirmMultiple, account => WorkbenchCanControl(config, account.Id));
        if (result.Ok && Application.Current.MainWindow is MainWindow window && window.LaunchView.IsVisible)
            window.LaunchView.ReloadActions();
        return result;
    }

    private static object WorkbenchList(AppConfig config)
    {
        var accounts = AccountScope.Accounts(config).Where(account => !string.IsNullOrWhiteSpace(account.UserName)).ToArray();
        var ids = accounts.Select(account => account.Id).ToHashSet();
        var now = DateTime.Now;
        var nodeTypes = Enum.GetValues<FlowNodeType>().Select(FlowNodeCatalog.Get).OfType<FlowNodeDef>()
            .DistinctBy(definition => definition.Type).Select(definition => new
            {
                id = (int)definition.Type,
                name = definition.Title,
                kind = (int)definition.Kind,
                @params = definition.Params.Select(param => new
                {
                    key = param.Key, label = param.Label, @default = param.Default, kind = (int)param.Kind,
                    hint = param.Hint, required = param.Required, options = param.Options
                }).ToArray()
            }).ToArray();
        return new
        {
            ok = true,
            accounts = accounts.Select(account => new { id = account.Id, name = account.Caption, user = account.UserName,
                canControl = config.Settings.IsRemoteControlEnabledFor(account.Id) }).ToArray(),
            actions = config.Actions.Where(action => ids.Contains(action.AccountId)).Select(action => new
            {
                id = action.Id, accountId = action.AccountId, name = action.Name,
                summary = action.Kind switch { ActionKind.Close => "关闭", ActionKind.Restart => "重启", _ => "启动" }
            }).ToArray(),
            automations = config.Automations.Where(flow => ids.Contains(flow.AccountId)).Select(flow =>
            {
                var (succeeded, failed) = flow.TodayCounts(now);
                return new { id = flow.Id, accountId = flow.AccountId, name = flow.DisplayName,
                    summary = AutomationStatusPresentation.ForFlow(flow, now).Text + $" · 今日成功 {succeeded}／失败 {failed}" };
            }).ToArray(),
            nodeTypes,
            nodeKinds = new[] { new { id = 0, name = "触发" }, new { id = 1, name = "判断" },
                new { id = 2, name = "动作" }, new { id = 3, name = "当天完成" } }
        };
    }

    private static ActionDefinition EditableAction(ActionItem action) => new(action.Name, action.ExePath,
        action.Arguments, action.Kind, action.DelaySeconds, action.StopBgiFirst, action.CloseGenshin,
        action.StopWaitSeconds, action.BgiQueueMode == BgiQueueMode.Off ? BgiQueueMode.Off : BgiQueueMode.Preempt, false);

    private static FlowDefinition EditableFlow(AutomationFlow flow)
    {
        var draft = FlowEdits.DraftOf(flow);
        return new(draft.DisplayName, draft.Enabled, flow.Paused, draft.Nodes, draft.Edges);
    }

    private static string WorkbenchRevision<T>(T definition)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(definition, WorkbenchJson)));

    private static object WorkbenchItem(AppConfig config, string kind, string id)
    {
        if (kind == "mojan") return WorkbenchMojanItem(config, id);
        if (kind == "action" && config.Actions.FirstOrDefault(action => action.Id == id) is { } action &&
            WorkbenchAccount(config, action.AccountId) != null)
            return WorkbenchDetail(EditableAction(action));
        if (kind == "automation" && config.Automations.FirstOrDefault(flow => flow.Id == id) is { } flow &&
            WorkbenchAccount(config, flow.AccountId) != null)
            return WorkbenchDetail(EditableFlow(flow));
        return WorkbenchError("项目不存在或账号不可用");
    }

    private static object WorkbenchDetail<T>(T definition)
        => new { ok = true, item = JsonSerializer.SerializeToElement(definition, WorkbenchJson),
            revision = WorkbenchRevision(definition) };

    private static object WorkbenchSave(AppConfig config, WorkbenchRequest request)
    {
        if (!WorkbenchCanControl(config, request.AccountId))
            return WorkbenchError("该账号未开启远控权限");
        if (request.Item.ValueKind != JsonValueKind.Object) return WorkbenchError("缺少编辑内容");
        try
        {
            return request.Kind switch
            {
                "action" => WorkbenchSaveAction(config, request, request.Item.Deserialize<ActionDefinition>(WorkbenchJson)!),
                "automation" => WorkbenchSaveFlow(config, request, request.Item.Deserialize<FlowDefinition>(WorkbenchJson)!),
                "mojan" => WorkbenchSaveMojan(config, request),
                _ => WorkbenchError("项目类型无效")
            };
        }
        catch (JsonException) { return WorkbenchError("编辑内容格式无效"); }
    }

    private static object WorkbenchSaveAction(AppConfig config, WorkbenchRequest request, ActionDefinition input)
    {
        int index = string.IsNullOrEmpty(request.Id) ? -1 : config.Actions.FindIndex(action => action.Id == request.Id);
        var old = index < 0 ? null : config.Actions[index];
        if (!string.IsNullOrEmpty(request.Id) && (old == null || !WorkbenchCanControl(config, old.AccountId)))
            return WorkbenchError("动作不存在或账号未开启远控权限");
        if (old != null && request.Revision != WorkbenchRevision(EditableAction(old)))
            return WorkbenchError("动作已在电脑端更新，请重新打开");

        var name = input.Name?.Trim();
        var path = input.ExePath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return WorkbenchError("请输入 1–128 个字符的动作名称");
        if (!Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.BgiQueueMode) ||
            input.DelaySeconds is < 0 or > 86400 || input.StopWaitSeconds is < 0 or > 86400)
            return WorkbenchError("动作类型或等待时间无效");
        if (input.Kind != ActionKind.Close && string.IsNullOrWhiteSpace(path))
            return WorkbenchError("请输入电脑上的程序路径");

        var action = new ActionItem
        {
            Id = old?.Id ?? Guid.NewGuid().ToString("N"), AccountId = request.AccountId!, Name = name,
            ExePath = path, Arguments = input.Arguments ?? "", Kind = input.Kind,
            DelaySeconds = input.DelaySeconds, StopBgiFirst = input.StopBgiFirst, CloseGenshin = input.CloseGenshin,
            StopWaitSeconds = input.StopWaitSeconds,
            BgiQueueMode = input.BgiQueueMode == BgiQueueMode.Off ? BgiQueueMode.Off : BgiQueueMode.Preempt,
            LegacySchedule = old?.LegacySchedule
        };
        if (action.BgiQueueMode != BgiQueueMode.Off)
        {
            if (!ActionService.TryGetBgiQueueTask(action, out _, out var groups))
                return WorkbenchError("茶包助手接口需要选择 BetterGI，并指定具体的一条龙或配置组。");
            if (groups.Length > 1)
                return WorkbenchError("茶包助手接口只支持一个配置组。");
        }
        if (index < 0) config.Actions.Add(action); else config.Actions[index] = action;
        ConfigStore.Save(config);
        return new { ok = true, id = action.Id, message = "快捷动作已保存" };
    }

    private static object WorkbenchDeleteAction(AppConfig config, WorkbenchRequest request)
    {
        if (request.Kind != "action") return WorkbenchError("此入口仅支持删除快捷动作");
        if (!WorkbenchCanControl(config, request.AccountId))
            return WorkbenchError("该账号未开启远控权限");

        var action = config.Actions.FirstOrDefault(action => action.Id == request.Id && action.AccountId == request.AccountId);
        if (action == null) return WorkbenchError("快捷动作不存在或所属账号已变更");
        if (request.Revision != WorkbenchRevision(EditableAction(action)))
            return WorkbenchError("快捷动作已在电脑端更新，请重新确认");

        config.Actions.Remove(action);
        ConfigStore.Save(config);
        if (Application.Current.MainWindow is MainWindow window && window.LaunchView.IsVisible)
            window.LaunchView.ReloadActions();
        return new { ok = true, message = "快捷动作已删除" };
    }

    private static object WorkbenchSaveFlow(AppConfig config, WorkbenchRequest request, FlowDefinition input)
    {
        int index = string.IsNullOrEmpty(request.Id) ? -1 : config.Automations.FindIndex(flow => flow.Id == request.Id);
        var old = index < 0 ? null : config.Automations[index];
        if (!string.IsNullOrEmpty(request.Id) && (old == null || !WorkbenchCanControl(config, old.AccountId)))
            return WorkbenchError("流程不存在或账号未开启远控权限");
        if (old != null && request.Revision != WorkbenchRevision(EditableFlow(old)))
            return WorkbenchError("流程已在电脑端更新，请重新打开");
        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return WorkbenchError("请输入 1–128 个字符的流程名称");
        if (input.Nodes == null || input.Edges == null || input.Nodes.Count > 500 || input.Edges.Count > 1000 ||
            input.Nodes.Any(node => node == null || string.IsNullOrWhiteSpace(node.Id) ||
                !Enum.IsDefined(node.Kind) || !Enum.IsDefined(node.Logic) || !Enum.IsDefined(node.BranchMode) ||
                FlowNodeCatalog.Get(node.Type) == null) ||
            input.Edges.Any(edge => edge == null || edge.From == null || edge.To == null || edge.Branch == null))
            return WorkbenchError("节点或连线格式无效");
        var draft = old == null ? new AutomationFlow { CreatedAt = DateTime.Now } : FlowEdits.DraftOf(old);
        if (name != draft.DisplayName) draft.AutoName = false;
        draft.Name = name;
        draft.AccountId = request.AccountId!;
        draft.Enabled = input.Enabled;
        draft.Nodes = input.Nodes;
        draft.Edges = input.Edges;
        if (!WorkbenchCanControlFlow(config, draft)) return WorkbenchError("流程包含未开启远控权限的目标账号");
        var report = FlowValidator.Validate(draft, config);
        if (report.HasError) return WorkbenchError(report.ToText());
        if (!FlowRunner.TryEditIdleFlow(draft.Id, () =>
        {
            var saved = FlowEdits.Commit(draft, old, DateTime.Now, null);
            if (saved.Paused != input.Paused) saved.ResetScheduleScan();
            saved.Paused = input.Paused;
            if (!saved.Paused) saved.PauseReason = "";
            if (index < 0) config.Automations.Add(saved); else config.Automations[index] = saved;
        })) return WorkbenchError("流程正在扫描，请稍后保存");
        ConfigStore.Save(config);
        return new { ok = true, id = draft.Id, message = "自动化已保存" };
    }

    private static bool WorkbenchCanControlFlow(AppConfig config, AutomationFlow flow)
    {
        foreach (var node in flow.Nodes)
        {
            if (node.Type == FlowNodeType.ActRunAction &&
                FlowActionBinding.Resolve(node, flow.AccountId, config, out _, out _) is { } action &&
                !WorkbenchCanControl(config, action.AccountId)) return false;
            var username = node.Get("user");
            if (!string.IsNullOrWhiteSpace(username) && !AccountScope.Accounts(config).Any(account =>
                string.Equals(SessionService.BareName(account.UserName), SessionService.BareName(username),
                    StringComparison.OrdinalIgnoreCase) && config.Settings.IsRemoteControlEnabledFor(account.Id))) return false;
        }
        return true;
    }

    private static object WorkbenchStart(AppConfig config, WorkbenchRequest request)
    {
        if (!WorkbenchCanControl(config, request.AccountId)) return WorkbenchError("该账号未开启远控权限");
        if (request.Kind == "mojan") return WorkbenchStartMojan(config, request);
        var action = request.Kind == "action" ? config.Actions.FirstOrDefault(item => item.Id == request.Id &&
            item.AccountId == request.AccountId) : null;
        var flow = request.Kind == "automation" ? config.Automations.FirstOrDefault(item => item.Id == request.Id &&
            item.AccountId == request.AccountId) : null;
        if (action == null && flow == null) return WorkbenchError("要运行的项目已删除或账号已变更");
        if (flow != null && !WorkbenchCanControlFlow(config, flow))
            return WorkbenchError("流程包含未开启远控权限的目标账号");

        return QueueWorkbenchJob(request, next => RunWorkbenchJobAsync(config, next, action, flow));
    }

    private static object QueueWorkbenchJob(WorkbenchRequest request, Func<WorkbenchJob, Task> run)
    {
        lock (WorkbenchRunGate)
        {
            foreach (var (id, job) in WorkbenchJobs)
            {
                if (job.Result != null && Environment.TickCount64 - job.FinishedAt > 600_000)
                    WorkbenchJobs.TryRemove(id, out _);
            }
            var pending = WorkbenchJobs.Values.FirstOrDefault(job =>
                job.Result == null && job.Kind == request.Kind && job.ItemId == request.Id && job.AccountId == request.AccountId);
            if (pending != null) return new { ok = true, runId = pending.Id, message = "正在运行" };

            var next = new WorkbenchJob(Guid.NewGuid().ToString("N"), request.Kind!, request.Id!, request.AccountId!);
            WorkbenchJobs[next.Id] = next;
            _ = Task.Run(() => run(next));
            return new { ok = true, runId = next.Id, message = "已开始执行" };
        }
    }

    private static async Task RunWorkbenchJobAsync(AppConfig config, WorkbenchJob job, ActionItem? action, AutomationFlow? flow)
    {
        WorkbenchResult result;
        try
        {
            if (action != null)
            {
                var execution = await ActionService.ExecuteAsync(action, config).ConfigureAwait(false);
                result = new(execution.Ok, execution.Message, []);
            }
            else
            {
                var sessions = SessionService.FilterUsers(await SessionService.QueryAsync().ConfigureAwait(false));
                var account = WorkbenchAccount(config, job.AccountId);
                string reason = "目标账号已移除";
                var target = account == null ? null : ActionService.Resolve(account, sessions, config, out reason);
                if (target == null) result = new(false, reason, []);
                else
                {
                    var execution = await FlowRunner.RunAsync(flow!, target.Session.Id, config,
                        manual: true, allowDisabledManual: true).ConfigureAwait(false);
                    result = new(execution.Passed, execution.Message, execution.Steps.ToArray());
                }
            }
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("WorkbenchRun", ex);
            result = new(false, "执行失败，请查看电脑端日志", []);
        }
        FinishWorkbenchJob(job, result);
    }

    private static void FinishWorkbenchJob(WorkbenchJob job, WorkbenchResult result)
    {
        job.FinishedAt = Environment.TickCount64;
        job.Result = result;
    }

    private static object WorkbenchJobStatus(AppConfig config, string id)
    {
        if (!WorkbenchJobs.TryGetValue(id, out var job) || !WorkbenchCanControl(config, job.AccountId))
            return new { ok = false, finished = true, message = "执行记录已失效或账号未开启远控权限" };
        var result = job.Result;
        if (result == null) return new { ok = true, finished = false, message = "正在运行" };
        return new { ok = result.Ok, finished = true, message = result.Message, steps = result.Steps };
    }

    private static string? WorkbenchMojanUser(AppConfig config, string? accountId)
    {
        var account = WorkbenchAccount(config, accountId);
        if (account == null || string.IsNullOrWhiteSpace(account.UserName)) return null;
        var username = account.UserName;
        return AccountScope.Accounts(config).Count(item =>
            string.Equals(item.UserName, username, StringComparison.OrdinalIgnoreCase)) == 1 ? username : null;
    }

    private static object MojanPluginUnavailable() => WorkbenchError("请在电脑端登录 SoulLink 并启用莫酱插件。");

    private static Func<string, JsonElement, string?, string[], object>? WorkbenchPlanBatch(SoulLink.Plugins.IMojanWorkbenchPlugin plugin)
        => plugin.GetType().GetMethod("SaveWorkbenchPlans", [typeof(string), typeof(JsonElement), typeof(string), typeof(string[])])
            ?.CreateDelegate<Func<string, JsonElement, string?, string[], object>>(plugin);

    private static Account[] WorkbenchPlanTargets(AppConfig config)
    {
        var targets = AccountScope.Accounts(config).Where(account => !string.IsNullOrWhiteSpace(account.UserName)).ToArray();
        return targets.All(account => !string.IsNullOrEmpty(account.Id) && WorkbenchCanControl(config, account.Id))
            && targets.DistinctBy(account => account.UserName, StringComparer.OrdinalIgnoreCase).Count() == targets.Length
            && targets.DistinctBy(account => account.Id).Count() == targets.Length ? targets : [];
    }

    private static object WorkbenchMojanItem(AppConfig config, string id)
    {
        if (DesktopPlugins.Mojan is not SoulLink.Plugins.IMojanWorkbenchPlugin plugin) return MojanPluginUnavailable();
        var username = WorkbenchMojanUser(config, id);
        if (username == null) return WorkbenchError("莫酱账号不可用");
        var detail = plugin.ReadWorkbench(username);
        if (WorkbenchPlanBatch(plugin) == null || detail is not JsonElement value ||
            !value.TryGetProperty("item", out var item) || !value.TryGetProperty("revision", out var revision))
            return detail;
        var targets = WorkbenchCanControl(config, id) ? WorkbenchPlanTargets(config) : [];
        return new { ok = true, item, revision, planAccounts = targets.Select(account => new { account.Id, label = account.Caption }) };
    }

    private static object WorkbenchSaveMojan(AppConfig config, WorkbenchRequest request)
    {
        if (DesktopPlugins.Mojan is not SoulLink.Plugins.IMojanWorkbenchPlugin plugin) return MojanPluginUnavailable();
        if (request.Id != request.AccountId || WorkbenchMojanUser(config, request.AccountId) is not { } username)
            return WorkbenchError("莫酱账号已变更");
        if (request.PlanAccounts is { } confirmed)
        {
            var targets = WorkbenchPlanTargets(config);
            if (targets.Length == 0 || targets.Length != confirmed.Length ||
                !targets.Select(account => account.Id).ToHashSet(StringComparer.Ordinal).SetEquals(confirmed))
                return WorkbenchError("会话列表或远控权限已变更，请重新确认。");
            if (WorkbenchPlanBatch(plugin) is not { } apply)
                return WorkbenchError("请更新电脑端的莫酱插件后再批量应用。");
            return apply(username, request.Item, request.Revision, targets.Select(account => account.UserName).ToArray());
        }
        return plugin.SaveWorkbench(username, request.Item, request.Revision);
    }

    private static object WorkbenchStartMojan(AppConfig config, WorkbenchRequest request)
    {
        var activation = DesktopPlugins.Activation;
        if (DesktopPlugins.Mojan is not SoulLink.Plugins.IMojanWorkbenchPlugin plugin || activation == null ||
            !ReferenceEquals(activation, DesktopPlugins.Activation)) return MojanPluginUnavailable();
        if (request.Id != request.AccountId || WorkbenchMojanUser(config, request.AccountId) is not { } username)
            return WorkbenchError("莫酱账号不可用");
        if (request.Item.ValueKind != JsonValueKind.Object || request.Item.EnumerateObject().Count() != 1 ||
            !request.Item.TryGetProperty("operation", out var value) || value.ValueKind != JsonValueKind.String)
            return WorkbenchError("未知的莫酱操作");
        var operation = value.GetString();
        if (operation is not ("login" or "disconnect" or "logout" or "online" or "offline" or "update-js")) return WorkbenchError("未知的莫酱操作");
        return QueueWorkbenchJob(request, job => RunWorkbenchMojanJobAsync(job, username, operation, plugin, activation));
    }

    private static async Task RunWorkbenchMojanJobAsync(WorkbenchJob job, string username, string operation,
        SoulLink.Plugins.IMojanWorkbenchPlugin plugin, object activation)
    {
        var result = new WorkbenchResult(false, "账号、插件或远控权限已变更", []);
        bool CanRun() => Application.Current.Dispatcher.Invoke(() =>
            ReferenceEquals(activation, DesktopPlugins.Activation) &&
            WorkbenchCanControl(App.Config, job.AccountId) &&
            string.Equals(WorkbenchMojanUser(App.Config, job.AccountId), username, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (CanRun())
            {
                var execution = await plugin.RunWorkbenchAsync(username, operation, CanRun).ConfigureAwait(false);
                result = new(execution.Ok, execution.Message, []);
            }
        }
        catch (Exception)
        {
            result = new(false, "莫酱操作失败，请查看电脑端详情", []);
        }
        FinishWorkbenchJob(job, result);
    }
}
