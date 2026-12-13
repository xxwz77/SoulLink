using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly JsonSerializerOptions WorkbenchJson = new(JsonSerializerDefaults.Web);
    private static readonly object WorkbenchRunGate = new();
    private static readonly ConcurrentDictionary<string, WorkbenchJob> WorkbenchJobs = new(StringComparer.Ordinal);

    // Access under WorkbenchRunGate. Keep aliases for taps coalesced into a running job.
    private static readonly Dictionary<Guid, (WorkbenchJob Job, string Fingerprint)> WorkbenchReceipts = new();
    private sealed record WorkbenchRequest(string? Kind, string? Id, string? AccountId, string? Revision, JsonElement Item,
        bool ConfirmMultiple = false, string[]? PlanAccounts = null, string? OperationId = null);
    private sealed record ActionDefinition(string Name, string ExePath, string Arguments, ActionKind Kind,
        int DelaySeconds, bool StopBgiFirst, bool CloseGenshin, int StopWaitSeconds, BgiQueueMode BgiQueueMode,
        bool ResumeAfterPreempt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActionStepDefinition[]? Steps = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ActionStepDefinition(string AccountId, string Name, string ExePath, string Arguments,
        ActionKind Kind, int DelaySeconds, bool StopBgiFirst, bool CloseGenshin, int StopWaitSeconds,
        BgiQueueMode BgiQueueMode, bool ResumeAfterPreempt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null);
    private sealed record WorkbenchActionTarget(string Id, string Name, string User, bool CanControl, bool PrimarySession);
    private sealed record FlowDefinition(string Name, bool Enabled, bool Paused, List<FlowNode> Nodes, List<FlowEdge> Edges);
    private sealed record WorkbenchResult(bool Ok, string Message, string[] Steps);
    private sealed class WorkbenchJob(string id, string kind, string itemId, string accountId, string[]? actionTargetIds)
    {
        internal readonly string Id = id;
        internal readonly string Kind = kind;
        internal readonly string ItemId = itemId;
        internal readonly string AccountId = accountId;
        internal readonly string[]? ActionTargetIds = actionTargetIds;
        internal volatile WorkbenchResult? Result;
        internal long FinishedAt;
        internal bool HasReceipt;
        internal string Fingerprint = "";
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

        object response = await DispatchWorkbenchAsync(method, path, ctx.Request.QueryString["kind"] ?? "",
            ctx.Request.QueryString["id"] ?? "", request, () => true).ConfigureAwait(false);
        await WriteJson(ctx, response);
    }

    internal static Task<object> RemoteWorkbenchAsync(string method, string path, IReadOnlyDictionary<string, string> query,
        JsonElement body, Func<bool> canWrite, CancellationToken requestAborted = default)
    {
        WorkbenchRequest? request = null;
        try { if (method == "POST") request = body.Deserialize<WorkbenchRequest>(WorkbenchJson); }
        catch (JsonException) { return Task.FromResult(WorkbenchError("请求格式无效")); }
        return DispatchWorkbenchAsync(method, path, query.GetValueOrDefault("kind", ""),
            query.GetValueOrDefault("id", ""), request, canWrite, requestAborted);
    }

    private static async Task<object> DispatchWorkbenchAsync(string method, string path, string kind, string id,
        WorkbenchRequest? request, Func<bool> canWrite, CancellationToken requestAborted = default)
    {
        object response = await Application.Current.Dispatcher.InvokeAsync<object>(() => (method, path) switch
        {
            ("GET", "/api/workbench") => WorkbenchList(App.Config, canWrite()),
            ("GET", "/api/workbench/item") => WorkbenchItem(App.Config, kind, id, canWrite()),
            ("GET", "/api/workbench/copy") => WorkbenchPreviewCopy(App.Config, kind, id, canWrite()),
            ("GET", "/api/workbench/run") => WorkbenchJobStatus(App.Config, id, canWrite()),
            ("POST", "/api/workbench/save") when request != null && canWrite() => WorkbenchSave(App.Config, request),
            ("POST", "/api/workbench/run") when request != null && canWrite() => WorkbenchStart(App.Config, request, canWrite),
            ("POST", "/api/workbench/delete") when request != null && canWrite() => WorkbenchDeleteAction(App.Config, request),
            ("POST", "/api/workbench/copy") when request != null && canWrite() => WorkbenchCopy(App.Config, request),
            ("POST", _) when request != null => WorkbenchError("当前账号没有此设备功能的权限"),
            _ => WorkbenchError("请求方式不匹配")
        }, DispatcherPriority.Normal, requestAborted).Task.ConfigureAwait(false);
        if (response is WorkbenchCopyPreview or WorkbenchCopyResult)
            response = JsonSerializer.SerializeToElement(response, WorkbenchJson);
        return response;
    }

    private static object WorkbenchError(string message) => new { ok = false, error = message, message };

    private static Account? WorkbenchAccount(AppConfig config, string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id == QuickActionPlan.PrimaryId) return null;
        var matches = config.Accounts.Where(account => string.Equals(account?.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && matches[0].Id == id && !string.IsNullOrWhiteSpace(matches[0].UserName) &&
            AccountScope.IsAllowed(matches[0], config) ? matches[0] : null;
    }

    private static bool WorkbenchCanControl(AppConfig config, string? id)
        => WorkbenchAccount(config, id) is { } account && config.Settings.IsRemoteControlEnabledFor(id)
            && (!AccountScope.IsPrimaryUser(account, config) ||
                (WorkbenchPrimary(config, true) is { } primary &&
                 string.Equals(SessionService.BareName(account.UserName), SessionService.BareName(primary.UserName),
                     StringComparison.OrdinalIgnoreCase)));

    private static Account? WorkbenchPrimary(AppConfig config, bool canWrite)
        => canWrite && !AccountScope.OnlyAutomationAccounts(config) && PrimarySessionRemote.GetTarget() is { } primary
            ? new Account { Id = primary.AccountId, UserName = primary.UserName, DisplayName = "主会话" } : null;

    private static bool WorkbenchCanControlActionTarget(AppConfig config, string? id, bool canWrite)
        => canWrite && (id == QuickActionPlan.PrimaryId ? WorkbenchPrimary(config, canWrite) != null
            : WorkbenchCanControl(config, id));

    private static string WorkbenchActionOwner(ActionItem action) => !string.IsNullOrWhiteSpace(action.AccountId)
        ? action.AccountId : QuickActionPlan.Targets(action).FirstOrDefault() ?? "";

    private static IEnumerable<string> WorkbenchActionTargetIds(ActionItem action)
        => QuickActionPlan.Targets(action).Prepend(WorkbenchActionOwner(action)).Distinct(StringComparer.Ordinal);

    private static bool WorkbenchCanAccessAction(AppConfig config, ActionItem action, bool canWrite, bool write = false)
    {
        if (write && !canWrite) return false;
        if (!QuickActionPlan.IsBatch(action) && action.AccountId != QuickActionPlan.PrimaryId)
            return write ? WorkbenchCanControlActionTarget(config, action.AccountId, canWrite)
                : WorkbenchAccount(config, action.AccountId) != null;
        if (QuickActionPlan.IsBatch(action) && action.Steps.Any(step =>
            step == null || QuickActionPlan.IsBatch(step) || string.IsNullOrWhiteSpace(step.AccountId))) return false;
        return WorkbenchActionTargetIds(action).All(id => id == QuickActionPlan.PrimaryId
            ? WorkbenchPrimary(config, canWrite) != null : WorkbenchCanControl(config, id));
    }

    private static ActionItem? FindWorkbenchAction(AppConfig config, string? id)
        => string.IsNullOrWhiteSpace(id) ? null : config.Actions.Where(action => action?.Id == id)
            .Take(2).ToArray() is [var unique] ? unique : null;

    private static WorkbenchCopyPreview WorkbenchPreviewCopy(AppConfig config, string kind, string id, bool canWrite)
    {
        var primary = kind == "action" ? WorkbenchPrimary(config, canWrite) : null;
        return WorkbenchCopyService.Preview(config, kind, id, account => canWrite &&
            (account.Id == primary?.Id || WorkbenchCanControl(config, account.Id)), primary);
    }

    private static WorkbenchCopyResult WorkbenchCopy(AppConfig config, WorkbenchRequest request)
    {
        var primary = request.Kind == "action" ? WorkbenchPrimary(config, true) : null;
        var result = WorkbenchCopyService.Copy(config, request.Kind ?? "", request.Id ?? "", request.AccountId ?? "",
            request.Revision ?? "", request.ConfirmMultiple,
            account => account.Id == primary?.Id || WorkbenchCanControl(config, account.Id), primary);
        if (result.Ok) RefreshWorkbenchActions();
        return result;
    }

    private static void RefreshWorkbenchActions()
    {
        if (Application.Current?.MainWindow is MainWindow window && window.LaunchView.IsVisible)
            window.LaunchView.ReloadActions();
    }

    private static object WorkbenchList(AppConfig config, bool canWrite)
    {
        var accounts = AccountScope.Accounts(config).Where(account => WorkbenchAccount(config, account.Id) != null).ToArray();
        var actionTargets = accounts.Select(account => new WorkbenchActionTarget(account.Id, account.Caption, account.UserName,
            canWrite && WorkbenchCanControl(config, account.Id), false)).ToList();
        if (WorkbenchPrimary(config, canWrite) is { } primary)
            actionTargets.Add(new(primary.Id, primary.Caption, primary.UserName, true, true));
        var ids = accounts.Select(account => account.Id).ToHashSet();
        var now = DateTime.Now;
        var channelOptions = FlowNotificationDispatcher.Channels().Select(channel =>
            channel.Name.Replace('|', '｜') + (channel.SupportsScreenshot ? "" : "（仅支持日志）") + "|" + channel.Id).ToArray();
        var nodeTypes = Enum.GetValues<FlowNodeType>().Select(FlowNodeCatalog.Get).OfType<FlowNodeDef>()
            .Where(definition => definition.Type != FlowNodeType.ActModuleAction && !FlowNodeCatalog.PlanOnly(definition.Type))
            .DistinctBy(definition => definition.Type).Select(definition => new
            {
                id = (int)definition.Type,
                name = definition.Title,
                kind = (int)definition.Kind,
                @params = definition.Params.Where(param => param.Key is not (FlowNodeCatalog.LaunchModeKey or FlowNodeCatalog.WorkingDirectoryKey)).Select(param => new
                {
                    key = param.Key, label = param.Label, @default = param.Default, kind = (int)param.Kind,
                    hint = param.Hint, required = param.Required,
                    options = param.Kind == FlowParamKind.NotificationChannels ? channelOptions : param.Options.ToArray()
                }).ToArray()
            }).ToArray();
        return new
        {
            ok = true,
            accounts = accounts.Select(account => new { id = account.Id, name = account.Caption, user = account.UserName,
                canControl = canWrite && WorkbenchCanControl(config, account.Id) }).ToArray(),
            actionTargets = JsonSerializer.SerializeToElement(actionTargets, WorkbenchJson),
            actions = config.Actions.Where(action => action != null && !string.IsNullOrWhiteSpace(action.Id))
                .GroupBy(action => action.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .Select(group => group.First()).Where(action => WorkbenchCanAccessAction(config, action, canWrite)).Select(action => new
            {
                id = action.Id, accountId = WorkbenchActionOwner(action), name = action.Name,
                targetIds = QuickActionPlan.Targets(action).ToArray(),
                isBatch = QuickActionPlan.IsBatch(action), stepCount = QuickActionPlan.IsBatch(action) ? action.Steps.Count : 1,
                canControl = WorkbenchCanAccessAction(config, action, canWrite, write: true),
                summary = QuickActionPlan.IsBatch(action) ? $"{action.Steps.Count} 项任务" :
                    action.Kind switch { ActionKind.Close => "关闭", ActionKind.Restart => "重启", _ => "启动" }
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
        action.StopWaitSeconds, action.BgiQueueMode == BgiQueueMode.Off ? BgiQueueMode.Off : BgiQueueMode.Preempt, false,
        QuickActionPlan.IsBatch(action) ? action.Steps.Select(step => new ActionStepDefinition(step.AccountId, step.Name,
            step.ExePath, step.Arguments, step.Kind, step.DelaySeconds, step.StopBgiFirst, step.CloseGenshin,
            step.StopWaitSeconds, step.BgiQueueMode, step.ResumeAfterPreempt, step.Id)).ToArray() : null);

    private static string WorkbenchActionRevision(ActionItem action, ActionDefinition definition)
        => QuickActionPlan.IsBatch(action)
            ? WorkbenchRevision(new { action.AccountId, definition, launchSettings = action.Steps.Select(step => new { step.LaunchMode, step.WorkingDirectory }).ToArray() })
            : WorkbenchRevision(new { action.AccountId, definition, action.LaunchMode, action.WorkingDirectory });

    private static FlowDefinition EditableFlow(AutomationFlow flow)
    {
        var draft = FlowEdits.DraftOf(flow);
        return new(draft.DisplayName, draft.Enabled, flow.Paused, draft.Nodes, draft.Edges);
    }

    private static string WorkbenchRevision<T>(T definition)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(definition, WorkbenchJson)));

    private static object WorkbenchItem(AppConfig config, string kind, string id, bool canWrite)
    {
        if (kind == "mojan") return WorkbenchMojanItem(config, id, canWrite);
        if (kind == "action" && FindWorkbenchAction(config, id) is { } action &&
            WorkbenchCanAccessAction(config, action, canWrite))
        {
            var definition = EditableAction(action);
            return WorkbenchDetail(definition, WorkbenchActionRevision(action, definition));
        }
        if (kind == "automation" && config.Automations.FirstOrDefault(flow => flow.Id == id) is { } flow &&
            WorkbenchAccount(config, flow.AccountId) != null)
        {
            var definition = EditableFlow(flow);
            return WorkbenchDetail(definition, WorkbenchRevision(new { flow.AccountId, definition }));
        }
        return WorkbenchError("项目不存在或账号不可用");
    }

    private static object WorkbenchDetail<T>(T definition, string? revision = null)
        => new { ok = true, item = JsonSerializer.SerializeToElement(definition, WorkbenchJson),
            revision = revision ?? WorkbenchRevision(definition) };

    private static object WorkbenchSave(AppConfig config, WorkbenchRequest request)
    {
        if (!(request.Kind == "action" ? WorkbenchCanControlActionTarget(config, request.AccountId, true)
            : WorkbenchCanControl(config, request.AccountId)))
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
        var old = FindWorkbenchAction(config, request.Id);
        if (!string.IsNullOrEmpty(request.Id) && (old == null || !WorkbenchCanAccessAction(config, old, true, write: true)))
            return WorkbenchError("动作不存在或账号未开启远控权限");
        if (old != null && request.Revision != WorkbenchActionRevision(old, EditableAction(old)))
            return WorkbenchError("动作已在电脑端更新，请重新打开");
        if (input.Steps == null && old != null && QuickActionPlan.IsBatch(old))
            return WorkbenchError("请使用支持批量快捷动作的客户端编辑此动作");

        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return WorkbenchError("请输入 1–128 个字符的动作名称");
        var action = new ActionItem
        {
            Id = old?.Id ?? Guid.NewGuid().ToString("N"), AccountId = request.AccountId!, Name = name,
            ExePath = input.ExePath?.Trim() ?? "", Arguments = input.Arguments ?? "", Kind = input.Kind,
            DelaySeconds = input.DelaySeconds, StopBgiFirst = input.StopBgiFirst, CloseGenshin = input.CloseGenshin,
            StopWaitSeconds = input.StopWaitSeconds, BgiQueueMode = input.BgiQueueMode, LegacySchedule = old?.LegacySchedule,
            LaunchMode = old?.LaunchMode ?? ProgramLaunchMode.Explorer,
            LaunchModeExplicit = old?.LaunchModeExplicit == true,
            UseDesktopBgiHelper = old?.UseDesktopBgiHelper == true
        };
        if (old != null && SameWorkbenchProgram(action, old)) action.WorkingDirectory = old.WorkingDirectory;
        if (input.Steps is { } steps)
        {
            if (steps.Length == 0) return WorkbenchError("请至少添加一项任务");
            List<ActionItem> remaining = old == null ? [] : QuickActionPlan.IsBatch(old) ? [.. old.Steps] : [old];
            var suppliedIds = steps.Where(step => !string.IsNullOrWhiteSpace(step?.Id)).Select(step => step.Id!)
                .ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                if (step == null || !WorkbenchCanControlActionTarget(config, step.AccountId, true))
                    return WorkbenchError($"第 {i + 1} 项任务的目标未开启远控权限");
                var task = new ActionItem
                {
                    AccountId = step.AccountId, Name = step.Name?.Trim() ?? "", ExePath = step.ExePath?.Trim() ?? "",
                    Arguments = step.Arguments ?? "", Kind = step.Kind, DelaySeconds = step.DelaySeconds,
                    StopBgiFirst = step.StopBgiFirst, CloseGenshin = step.CloseGenshin, StopWaitSeconds = step.StopWaitSeconds,
                    BgiQueueMode = step.BgiQueueMode, ResumeAfterPreempt = step.ResumeAfterPreempt
                };
                if (!MatchPreviousWorkbenchStep(task, step.Id, remaining, suppliedIds, out var previous))
                    return WorkbenchError($"第 {i + 1} 项任务无法对应原有启动方式，请在电脑端编辑此任务。");
                if (!CanKeepWorkbenchScript(task, previous))
                    return WorkbenchError($"第 {i + 1} 项任务：请在电脑端配置本机批处理。");
                if (previous != null)
                {
                    task.Id = previous.Id;
                    task.LaunchMode = previous.LaunchMode;
                    task.LaunchModeExplicit = previous.LaunchModeExplicit;
                    task.UseDesktopBgiHelper = previous.UseDesktopBgiHelper;
                    if (SameWorkbenchProgram(task, previous)) task.WorkingDirectory = previous.WorkingDirectory;
                    remaining.Remove(previous);
                }
                if (task.Name.Length == 0) task.Name = task.Kind switch { ActionKind.Close => "关闭", ActionKind.Restart => "重启", _ => "启动" };
                if (task.Name.Length > 128) return WorkbenchError($"第 {i + 1} 项任务的名称超过 128 个字符");
                if (ValidateWorkbenchActionTask(task, requirePath: true) is { } error)
                    return WorkbenchError($"第 {i + 1} 项任务：{error}");
                action.Steps.Add(task);
            }
        }
        else
        {
            if (!CanKeepWorkbenchScript(action, old)) return WorkbenchError("请在电脑端配置本机批处理。");
            if (ValidateWorkbenchActionTask(action, requirePath: action.AccountId == QuickActionPlan.PrimaryId) is { } error)
                return WorkbenchError(error);
            if (action.BgiQueueMode != BgiQueueMode.Off) action.BgiQueueMode = BgiQueueMode.Preempt;
        }
        if (old == null) config.Actions.Add(action); else config.Actions[config.Actions.IndexOf(old)] = action;
        ConfigStore.Save(config);
        RefreshWorkbenchActions();
        return new { ok = true, id = action.Id, message = "快捷动作已保存" };
    }

    private static bool SameWorkbenchProgram(ActionItem first, ActionItem second)
        => first.AccountId == second.AccountId && first.Kind == second.Kind && string.Equals(
            first.ExePath?.Trim().Trim('"'), second.ExePath?.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);

    private static bool CanKeepWorkbenchScript(ActionItem task, ActionItem? previous)
        => !SystemLauncher.IsBatchFile(task.ExePath) || previous != null && SameWorkbenchProgram(task, previous) &&
            string.Equals(task.Arguments ?? "", previous.Arguments ?? "", StringComparison.Ordinal);

    private static bool MatchPreviousWorkbenchStep(ActionItem task, string? id, List<ActionItem> remaining,
        HashSet<string> suppliedIds, out ActionItem? previous)
    {
        previous = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var matchingIds = remaining.Where(step => step.Id == id).Take(2).ToArray();
            if (matchingIds.Length != 1) return false;
            previous = matchingIds[0];
            return true;
        }

        // Older clients omit step IDs. Match only within the same target and program.
        var candidates = remaining.Where(step => !suppliedIds.Contains(step.Id) && SameWorkbenchProgram(step, task)).ToArray();
        var named = candidates.Where(step => step.Name == task.Name && step.Arguments == task.Arguments).ToArray();
        if (named.Length != 0) candidates = named;
        else
        {
            var withArguments = candidates.Where(step => step.Arguments == task.Arguments).ToArray();
            if (withArguments.Length != 0) candidates = withArguments;
        }
        if (candidates.Select(step => step.LaunchMode).Distinct().Skip(1).Any()) return false;
        previous = candidates.FirstOrDefault();
        return true;
    }

    private static string? ValidateWorkbenchActionTask(ActionItem task, bool requirePath)
    {
        if (!Enum.IsDefined(task.Kind) || !Enum.IsDefined(task.BgiQueueMode) ||
            task.DelaySeconds is < 0 or > 86400 || task.StopWaitSeconds is < 0 or > 86400)
            return "动作类型或等待时间无效";
        if ((requirePath || task.Kind != ActionKind.Close) && task.ExePath.Length == 0)
            return "请输入电脑上的程序路径";
        if (task.BgiQueueMode == BgiQueueMode.Off) return null;
        if (!ActionService.TryGetBgiQueueTask(task, out _, out var groups))
            return "茶包助手接口需要选择 BetterGI，并指定具体的一条龙或配置组。";
        return groups.Length > 1 ? "茶包助手接口只支持一个配置组。" : null;
    }

    private static object WorkbenchDeleteAction(AppConfig config, WorkbenchRequest request)
    {
        if (request.Kind != "action") return WorkbenchError("此入口仅支持删除快捷动作");
        var action = FindWorkbenchAction(config, request.Id);
        if (action == null || WorkbenchActionOwner(action) != request.AccountId ||
            !WorkbenchCanAccessAction(config, action, true, write: true))
            return WorkbenchError("快捷动作不存在或目标账号未开启远控权限");
        if (request.Revision != WorkbenchActionRevision(action, EditableAction(action)))
            return WorkbenchError("快捷动作已在电脑端更新，请重新确认");

        config.Actions.Remove(action);
        ConfigStore.Save(config);
        RefreshWorkbenchActions();
        return new { ok = true, message = "快捷动作已删除" };
    }

    private static object WorkbenchSaveFlow(AppConfig config, WorkbenchRequest request, FlowDefinition input)
    {
        int index = string.IsNullOrEmpty(request.Id) ? -1 : config.Automations.FindIndex(flow => flow.Id == request.Id);
        var old = index < 0 ? null : config.Automations[index];
        if (!string.IsNullOrEmpty(request.Id) && (old == null || !WorkbenchCanControl(config, old.AccountId)))
            return WorkbenchError("流程不存在或账号未开启远控权限");
        if (old != null && request.Revision != WorkbenchRevision(new { old.AccountId, definition = EditableFlow(old) }))
            return WorkbenchError("流程已在电脑端更新，请重新打开");
        if (old != null && FlowNodeCatalog.BoundPlan(old) && old.AccountId != request.AccountId)
            return WorkbenchError("联机排程不能更换所属账号，请在目标角色重新生成。");
        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return WorkbenchError("请输入 1–128 个字符的流程名称");
        if (input.Nodes == null || input.Edges == null || input.Nodes.Count > 500 || input.Edges.Count > 1000 ||
            input.Nodes.Any(node => node == null || string.IsNullOrWhiteSpace(node.Id) ||
                !Enum.IsDefined(node.Kind) || !Enum.IsDefined(node.Logic) || !Enum.IsDefined(node.BranchMode) ||
                FlowNodeCatalog.Get(node.Type) == null) ||
            input.Edges.Any(edge => edge == null || edge.From == null || edge.To == null || edge.Branch == null))
            return WorkbenchError("节点或连线格式无效");
        if (input.Nodes.Any(node => node.Type == FlowNodeType.ActModuleAction) ||
            old?.Nodes.Any(node => node.Type == FlowNodeType.ActModuleAction) == true)
            return WorkbenchError("含桌面模块动作的流程请在电脑端编辑。");
        if (!PreserveWorkbenchLaunchSettings(input.Nodes, old, request.AccountId!))
            return WorkbenchError("请在电脑端配置流程中的本机批处理。");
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
        bool conflict = false;
        bool writeFailed = false;
        if (!FlowRunner.TryEditIdleFlow(draft.Id, () =>
        {
            if (old != null && (config.Automations.ElementAtOrDefault(index) != old ||
                request.Revision != WorkbenchRevision(new { old.AccountId, definition = EditableFlow(old) })))
            {
                conflict = true;
                return;
            }
            var saved = FlowEdits.Commit(draft, old, DateTime.Now, null);
            if (saved.Paused != input.Paused) saved.ResetScheduleScan();
            saved.Paused = input.Paused;
            if (!saved.Paused) saved.PauseReason = "";
            if (index < 0) config.Automations.Add(saved); else config.Automations[index] = saved;
            try { ConfigStore.SaveConfirmed(config); }
            catch (Exception ex)
            {
                if (index < 0) config.Automations.Remove(saved); else config.Automations[index] = old!;
                App.AppendErrorLog("Workbench.SaveFlow", ex);
                writeFailed = true;
            }
        })) return WorkbenchError("流程正在扫描，请稍后保存");
        if (conflict) return WorkbenchError("流程已在电脑端更新，请重新打开");
        if (writeFailed) return WorkbenchError("电脑端写入失败，未保存自动化。");
        return new { ok = true, id = draft.Id, message = "自动化已保存" };
    }

    private static bool PreserveWorkbenchLaunchSettings(List<FlowNode> nodes, AutomationFlow? old, string accountId)
    {
        foreach (var node in nodes)
        {
            var previous = old?.Nodes.FirstOrDefault(item => item.Id == node.Id && item.Type == node.Type);
            bool sameProgram = node.Type == FlowNodeType.ActLaunchProcess && previous != null &&
                old!.AccountId == accountId && previous.Get("user") == node.Get("user") &&
                string.Equals(previous.Get("path").Trim().Trim('"'), node.Get("path").Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);
            if (node.Type == FlowNodeType.ActLaunchProcess && SystemLauncher.IsBatchFile(node.Get("path")) &&
                (!sameProgram || previous!.Get("args") != node.Get("args"))) return false;

            string mode = previous?.Get(FlowNodeCatalog.LaunchModeKey) ?? "";
            if (mode.Length == 0) node.Params?.Remove(FlowNodeCatalog.LaunchModeKey);
            else node.Set(FlowNodeCatalog.LaunchModeKey, mode);

            string directory = sameProgram ? previous!.Get(FlowNodeCatalog.WorkingDirectoryKey) : "";
            if (directory.Length == 0) node.Params?.Remove(FlowNodeCatalog.WorkingDirectoryKey);
            else node.Set(FlowNodeCatalog.WorkingDirectoryKey, directory);
        }
        return true;
    }

    private static bool WorkbenchCanControlFlow(AppConfig config, AutomationFlow flow)
    {
        if (!WorkbenchCanControl(config, flow.AccountId)) return false;
        foreach (var node in flow.Nodes)
        {
            if (node.Type == FlowNodeType.ActRunAction &&
                FlowActionBinding.Resolve(node, flow.AccountId, config, out _, out _) is { } action &&
                !WorkbenchCanAccessAction(config, action, true, write: true)) return false;
            var username = node.Get("user");
            if (string.IsNullOrWhiteSpace(username)) continue;
            var targets = AccountScope.Accounts(config).Where(account =>
                string.Equals(SessionService.BareName(account.UserName), SessionService.BareName(username),
                    StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (targets.Length != 1 || !WorkbenchCanControl(config, targets[0].Id)) return false;
        }
        return true;
    }

    private static object WorkbenchStart(AppConfig config, WorkbenchRequest request, Func<bool> canWrite)
    {
        if (request.Kind == "action")
        {
            var action = FindWorkbenchAction(config, request.Id);
            if (action == null || WorkbenchActionOwner(action) != request.AccountId ||
                !WorkbenchCanAccessAction(config, action, true, write: true))
                return WorkbenchError("快捷动作不存在或目标账号未开启远控权限");
            var definition = JsonSerializer.SerializeToUtf8Bytes(action, WorkbenchJson);
            var snapshot = JsonSerializer.Deserialize<ActionItem>(definition, WorkbenchJson)!;
            return QueueWorkbenchJob(request, next => RunWorkbenchJobAsync(config, next, snapshot, null, canWrite, definition),
                WorkbenchActionTargetIds(snapshot).ToArray());
        }
        if (!WorkbenchCanControl(config, request.AccountId)) return WorkbenchError("该账号未开启远控权限");
        if (request.Kind == "mojan") return WorkbenchStartMojan(config, request, canWrite);
        var flow = request.Kind == "automation" ? config.Automations.FirstOrDefault(item => item.Id == request.Id &&
            item.AccountId == request.AccountId) : null;
        if (flow == null) return WorkbenchError("要运行的项目已删除或账号已变更");
        if (!WorkbenchCanControlFlow(config, flow)) return WorkbenchError("流程包含未开启远控权限的目标账号");
        if (flow.Nodes.Any(node => node.Type == FlowNodeType.ActModuleAction))
            return WorkbenchError("含桌面模块动作的流程请在电脑端执行。");
        return QueueWorkbenchJob(request, next => RunWorkbenchJobAsync(config, next, null, flow, canWrite));
    }

    private static readonly Dictionary<(string Kind, string Item, string Account), WorkbenchJob> PendingWorkbenchJobs = new();
    private static long NextWorkbenchCleanup;

    private static object QueueWorkbenchJob(WorkbenchRequest request, Func<WorkbenchJob, Task> run, string[]? actionTargetIds = null)
    {
        lock (WorkbenchRunGate)
        {
            long now = Environment.TickCount64;
            if (now >= NextWorkbenchCleanup || WorkbenchReceipts.Count >= 4096)
            {
                NextWorkbenchCleanup = now + 60_000;
                foreach (var (id, job) in WorkbenchJobs)
                    if (job.Result != null && now - job.FinishedAt > (job.HasReceipt ? 86_400_000 : 600_000))
                        WorkbenchJobs.TryRemove(id, out _);
                foreach (var (id, receipt) in WorkbenchReceipts)
                    if (!WorkbenchJobs.ContainsKey(receipt.Job.Id)) WorkbenchReceipts.Remove(id);
            }

            Guid operation = default;
            string fingerprint = WorkbenchRevision(new { request.Kind, request.Id, request.AccountId, request.Revision,
                request.ConfirmMultiple, request.PlanAccounts,
                payload = request.Item.ValueKind == JsonValueKind.Undefined ? null : request.Item.GetRawText() });
            if (request.OperationId != null)
            {
                if (!Guid.TryParseExact(request.OperationId, "N", out operation) || operation == Guid.Empty)
                    return WorkbenchError("操作编号无效，请重新确认。");
                if (WorkbenchReceipts.TryGetValue(operation, out var prior))
                {
                    if (prior.Fingerprint != fingerprint) return WorkbenchError("操作编号已用于不同的任务。");
                    ApplicationLog.Write("app", "远程运行收到重复请求，已返回原执行记录，未再次启动。");
                    return new { ok = true, runId = prior.Job.Id, message = "已找到本次执行记录" };
                }
                if (WorkbenchReceipts.Count >= 4096) return WorkbenchError("当日操作记录已满，未启动任务。");
            }
            var key = (request.Kind!, request.Id!, request.AccountId!);
            PendingWorkbenchJobs.TryGetValue(key, out var pending);
            if (pending != null && pending.Fingerprint != fingerprint)
                return WorkbenchError("同一目标正在执行其他操作，请等它完成后再试。");
            var next = pending ?? new WorkbenchJob(Guid.NewGuid().ToString("N"), request.Kind!, request.Id!, request.AccountId!, actionTargetIds);
            if (operation != Guid.Empty)
            {
                next.HasReceipt = true;
                WorkbenchReceipts.Add(operation, (next, fingerprint));
            }
            if (pending != null) return new { ok = true, runId = pending.Id, message = "正在运行" };
            next.Fingerprint = fingerprint;
            PendingWorkbenchJobs.Add(key, next);
            WorkbenchJobs[next.Id] = next;
            _ = Task.Run(() => run(next));
            return new { ok = true, runId = next.Id, message = "已开始执行" };
        }
    }

    private static async Task RunWorkbenchJobAsync(AppConfig config, WorkbenchJob job, ActionItem? action, AutomationFlow? flow,
        Func<bool> canWrite, byte[]? actionDefinition = null)
    {
        WorkbenchResult result;
        try
        {
            if (action != null)
            {
                bool Authorized() => Application.Current.Dispatcher.Invoke(() => canWrite() &&
                    ReferenceEquals(config, App.Config) && FindWorkbenchAction(config, job.ItemId) is { } current &&
                    WorkbenchCanAccessAction(config, current, true, write: true) &&
                    JsonSerializer.SerializeToUtf8Bytes(current, WorkbenchJson).AsSpan().SequenceEqual(actionDefinition));
                var execution = await ActionService.ExecuteQuickActionAsync(action, config, authorize: Authorized).ConfigureAwait(false);
                var lines = QuickActionPlan.IsBatch(action)
                    ? execution.Message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
                result = lines.Length > 1 ? new(execution.Ok,lines[0],lines[1..]) : new(execution.Ok,execution.Message,[]);
            }
            else
            {
                var sessions = SessionService.FilterUsers(await SessionService.QueryAsync().ConfigureAwait(false));
                var account = await Application.Current.Dispatcher.InvokeAsync(() => canWrite() &&
                    ReferenceEquals(config, App.Config) && WorkbenchCanControl(config, job.AccountId) &&
                    config.Automations.Contains(flow!) && WorkbenchCanControlFlow(config, flow!)
                    ? WorkbenchAccount(config, job.AccountId) : null).Task.ConfigureAwait(false);
                string reason = "目标账号或远控权限已变更";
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
        lock (WorkbenchRunGate)
        {
            job.FinishedAt = Environment.TickCount64;
            job.Result = result;
            PendingWorkbenchJobs.Remove((job.Kind, job.ItemId, job.AccountId));
        }
    }

    private static object WorkbenchJobStatus(AppConfig config, string id, bool canWrite)
    {
        if (!WorkbenchJobs.TryGetValue(id, out var job) || (job.ActionTargetIds is { } targets
            ? !targets.All(target => WorkbenchCanControlActionTarget(config, target, canWrite))
            : !WorkbenchCanControl(config, job.AccountId)))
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

    private static object WorkbenchMojanItem(AppConfig config, string id, bool canWrite)
    {
        if (DesktopPlugins.Mojan is not SoulLink.Plugins.IMojanWorkbenchPlugin plugin) return MojanPluginUnavailable();
        var username = WorkbenchMojanUser(config, id);
        if (username == null) return WorkbenchError("莫酱账号不可用");
        var detail = plugin.ReadWorkbench(username);
        if (WorkbenchPlanBatch(plugin) == null || detail is not JsonElement value ||
            !value.TryGetProperty("item", out var item) || !value.TryGetProperty("revision", out var revision))
            return detail;
        if (!canWrite) return new { ok = true, item, revision };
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

    private static object WorkbenchStartMojan(AppConfig config, WorkbenchRequest request, Func<bool> canWrite)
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
        return QueueWorkbenchJob(request, job => RunWorkbenchMojanJobAsync(job, username, operation, plugin, activation, canWrite));
    }

    private static async Task RunWorkbenchMojanJobAsync(WorkbenchJob job, string username, string operation,
        SoulLink.Plugins.IMojanWorkbenchPlugin plugin, object activation, Func<bool> canWrite)
    {
        var result = new WorkbenchResult(false, "账号、插件或远控权限已变更", []);
        bool CanRun() => Application.Current.Dispatcher.Invoke(() => canWrite() &&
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
