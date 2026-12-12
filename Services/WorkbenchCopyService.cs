using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.Models;

namespace SoulLink.Services;

internal sealed record WorkbenchCopySession(string Id, string Name, string User);
internal sealed record WorkbenchCopyPreview(bool Ok, string Message, string Revision,
    WorkbenchCopySession[] Sessions, WorkbenchCopySession[] Targets)
{
    public bool MultipleSessions => Sessions.Length > 1;
}

internal sealed record WorkbenchCopyResult(bool Ok, string Id, string Message);

internal static class WorkbenchCopyService
{
    private sealed record Source(ActionItem? Action, AutomationFlow? Flow,
        WorkbenchCopySession[] Sessions, Dictionary<string, ActionItem> LinkedActions, string Revision);

    private sealed record ActionSettings(string ExePath, string Arguments, string? WorkingDirectory, ActionKind Kind, int DelaySeconds,
        bool StopBgiFirst, bool CloseGenshin, int StopWaitSeconds, BgiQueueMode QueueMode, bool Resume,
        ProgramLaunchMode LaunchMode, bool LaunchModeExplicit, bool UseDesktopBgiHelper)
    {
        internal static ActionSettings Of(ActionItem action) => new(action.ExePath, action.Arguments, action.WorkingDirectory, action.Kind,
            action.DelaySeconds, action.StopBgiFirst, action.CloseGenshin, action.StopWaitSeconds,
            action.BgiQueueMode, action.ResumeAfterPreempt, action.LaunchMode, action.LaunchModeExplicit, action.UseDesktopBgiHelper);
    }

    internal static WorkbenchCopyPreview Preview(AppConfig config, string kind, string id, Func<Account, bool> canManage,
        Account? primary = null)
    {
        var accounts = Targets(config, canManage, primary).ToArray();
        var source = Resolve(config, kind, id, accounts, out var error);
        return source == null
            ? new(false, error, "", [], [])
            : new(true, "", source.Revision, source.Sessions, accounts.Select(Session).ToArray());
    }

    internal static WorkbenchCopyResult Copy(AppConfig config, string kind, string id, string targetAccountId,
        string revision, bool confirmMultiple, Func<Account, bool> canManage, Account? primary = null)
    {
        var accounts = Targets(config, canManage, primary).ToArray();
        var source = Resolve(config, kind, id, accounts, out var error);
        if (source == null) return Failed(error);
        if (source.Revision != revision) return Failed("原项目已更新，请重新打开复制菜单。");
        if (source.Sessions.Length > 1 && !confirmMultiple) return Failed("原项目包含多个会话，请确认全部改为目标会话。");
        var target = accounts.FirstOrDefault(account => account.Id == targetAccountId);
        if (target == null) return Failed("目标会话不存在或没有操作权限。");

        var pending = new List<ActionItem>();
        if (source.Action is { } action)
        {
            var copy = CopyAction(config, action, target, pending, reuse: false);
            config.Actions.Add(copy);
            try { ConfigStore.SaveConfirmed(config); }
            catch (Exception ex)
            {
                config.Actions.Remove(copy);
                App.AppendErrorLog("Workbench.CopyAction", ex);
                return Failed("写入配置失败，已撤销本次复制。");
            }
            return new(true, copy.Id, "快捷动作已复制到「" + target.Caption + "」。");
        }

        var draft = source.Flow!;
        draft.Id = Guid.NewGuid().ToString("N");
        draft.Name = AvailableName(draft.DisplayName, config.Automations.Where(flow => flow.AccountId == target.Id)
            .Select(flow => flow.DisplayName));
        draft.AutoName = false;
        draft.AccountId = target.Id;
        draft.CreatedAt = DateTime.Now;
        draft.Paused = true;
        var rebound = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in draft.Nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.Get("user")) || node.Type == FlowNodeType.ActRunAction)
                node.Set("user", target.UserName);
            if (!source.LinkedActions.TryGetValue(node.Id, out var linked)) continue;
            if (!rebound.TryGetValue(linked.Id, out var newId))
            {
                newId = CopyAction(config, linked, target, pending, reuse: true).Id;
                rebound.Add(linked.Id, newId);
            }
            node.Set("actionId", newId);
        }

        var copyFlow = FlowEdits.Commit(draft, null, DateTime.Now, null);
        bool persisted = false;
        if (!FlowRunner.TryEditIdleFlow(copyFlow.Id, () =>
        {
            config.Actions.AddRange(pending);
            config.Automations.Add(copyFlow);
            try { ConfigStore.SaveConfirmed(config); persisted = true; }
            catch (Exception ex)
            {
                config.Automations.Remove(copyFlow);
                foreach (var item in pending) config.Actions.Remove(item);
                App.AppendErrorLog("Workbench.CopyFlow", ex);
            }
        })) return Failed("无法保存复制流程，请重试。");

        if (!persisted) return Failed("写入配置失败，已撤销本次复制。");
        return new(true, copyFlow.Id, "自动化已复制到「" + target.Caption + "」，请检查后启用。");
    }

    private static WorkbenchCopyResult Failed(string message) => new(false, "", message);

    private static IEnumerable<Account> Targets(AppConfig config, Func<Account, bool> canManage, Account? primary)
        => config.Accounts.Where(account => account != null && !string.IsNullOrWhiteSpace(account.Id) &&
                account.Id != QuickActionPlan.PrimaryId)
            .GroupBy(account => account.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.First())
            .Concat(primary == null ? [] : [primary])
            .Where(account => !string.IsNullOrWhiteSpace(account.UserName) && canManage(account));

    private static WorkbenchCopySession Session(Account account) => new(account.Id, account.Caption, account.UserName);

    private static Source? Resolve(AppConfig config, string kind, string id, Account[] accounts, out string error)
    {
        var action = kind == "action" && config.Actions.Where(item => item?.Id == id).Take(2).ToArray() is [var unique]
            ? unique : null;
        var flow = kind == "automation" ? config.Automations.FirstOrDefault(item => item.Id == id) : null;
        if (flow != null && FlowNodeCatalog.BoundPlan(flow))
        {
            error = "联机排程绑定当前角色，请在目标会话的联机狗粮设置中生成独立排程。";
            return null;
        }
        var ownerId = action?.AccountId ?? flow?.AccountId;
        if (action != null && string.IsNullOrWhiteSpace(ownerId)) ownerId = QuickActionPlan.Targets(action).FirstOrDefault();
        var owner = accounts.FirstOrDefault(account => account.Id == ownerId);
        if (owner == null)
        {
            error = "项目不存在或所属会话没有操作权限。";
            return null;
        }

        var sessions = new Dictionary<string, WorkbenchCopySession>(StringComparer.OrdinalIgnoreCase) { [owner.Id] = Session(owner) };
        if (action != null && QuickActionPlan.IsBatch(action))
        {
            foreach (var step in action.Steps)
            {
                var target = step == null || QuickActionPlan.IsBatch(step) ? null
                    : accounts.FirstOrDefault(account => account.Id == step.AccountId);
                if (target == null)
                {
                    error = "快捷动作包含不可用或未授权的目标会话。";
                    return null;
                }
                sessions[target.Id] = Session(target);
            }
        }
        var links = new Dictionary<string, ActionItem>(StringComparer.OrdinalIgnoreCase);
        var draft = flow == null ? null : FlowEdits.DraftOf(flow);
        if (draft != null)
        {
            foreach (var node in draft.Nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Get("user")) && node.Type != FlowNodeType.ActRunAction) continue;
                var account = FlowActionBinding.ResolveTarget(node, draft.AccountId, config, out var message);
                if (account == null || !accounts.Contains(account))
                {
                    error = "「" + node.Title + "」" + (account == null ? message : "引用的会话没有操作权限。");
                    return null;
                }
                sessions[account.Id] = Session(account);
                if (node.Type != FlowNodeType.ActRunAction) continue;
                var linked = FlowActionBinding.ResolveAction(node.Get("actionId"), account, config, out message);
                if (linked == null)
                {
                    error = "「" + node.Title + "」" + message;
                    return null;
                }
                links[node.Id] = linked;
            }
        }

        var fingerprint = JsonSerializer.Serialize(new
        {
            kind, id, Sessions = sessions.Values,
            Definition = flow == null ? "" : flow.EngineVersion >= 2 ? FlowEdits.DefinitionOf(draft!) :
                JsonSerializer.Serialize(new { flow.Name, flow.AutoName, flow.AccountId, flow.Enabled, flow.Nodes, flow.Edges }),
            Action = action == null ? null : new { action.AccountId, action.Name, Settings = ActionSettings.Of(action),
                Steps = QuickActionPlan.IsBatch(action) ? action.Steps.Select(step => new
                    { step.AccountId, step.Name, Settings = ActionSettings.Of(step) }).ToArray() : null },
            Links = links.Select(pair => new { Node = pair.Key, pair.Value.Id, pair.Value.Name, Settings = ActionSettings.Of(pair.Value) })
        });
        error = "";
        return new(action, draft, sessions.Values.ToArray(), links,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))));
    }

    private static ActionItem CopyAction(AppConfig config, ActionItem source, Account target,
        List<ActionItem> pending, bool reuse)
    {
        var settings = SettingsForTarget(config, source, target);
        var targetActions = config.Actions.Where(action => action?.AccountId == target.Id).Concat(pending).ToArray();
        bool batch = QuickActionPlan.IsBatch(source);
        if (reuse && !batch && targetActions.FirstOrDefault(action =>
            !QuickActionPlan.IsBatch(action) && action.Name == source.Name && ActionSettings.Of(action) == settings) is { } existing)
            return existing;

        var siblings = batch ? config.Actions.Concat(pending) : targetActions;
        var copy = NewAction(AvailableName(source.Name, siblings.Where(action => action != null).Select(action => action.Name)), target.Id, settings);
        if (batch)
            copy.Steps = source.Steps.Select(step => NewAction(step.Name, target.Id, SettingsForTarget(config, step, target))).ToList();
        pending.Add(copy);
        return copy;
    }

    private static ActionSettings SettingsForTarget(AppConfig config, ActionItem source, Account target)
    {
        var settings = ActionSettings.Of(source);
        var previousUser = source.AccountId == QuickActionPlan.PrimaryId ? SessionService.CurrentUser
            : config.Accounts.FirstOrDefault(account => account?.Id == source.AccountId)?.UserName;
        var bgiPaths = config.Settings.BgiPaths;
        if (previousUser != null && bgiPaths != null && bgiPaths.TryGetValue(previousUser, out var oldPath) &&
            string.Equals(settings.ExePath?.Trim().Trim('"'), oldPath, StringComparison.OrdinalIgnoreCase) &&
            bgiPaths.TryGetValue(target.UserName, out var newPath) && !string.IsNullOrWhiteSpace(newPath))
            return settings with { ExePath = newPath };
        return settings;
    }

    private static ActionItem NewAction(string name, string accountId, ActionSettings settings) => new()
        {
            Name = name, AccountId = accountId, ExePath = settings.ExePath, Arguments = settings.Arguments,
            WorkingDirectory = settings.WorkingDirectory,
            Kind = settings.Kind, DelaySeconds = settings.DelaySeconds, StopBgiFirst = settings.StopBgiFirst,
            CloseGenshin = settings.CloseGenshin, StopWaitSeconds = settings.StopWaitSeconds,
            BgiQueueMode = settings.QueueMode, ResumeAfterPreempt = settings.Resume, LaunchMode = settings.LaunchMode,
            LaunchModeExplicit = settings.LaunchModeExplicit, UseDesktopBgiHelper = settings.UseDesktopBgiHelper
        };

    private static string AvailableName(string original, IEnumerable<string> names)
    {
        var used = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(original)) return original;
        for (var count = 1; ; count++)
        {
            string suffix = count == 1 ? "（副本）" : $"（副本 {count}）";
            string name = original[..Math.Min(original.Length, 128 - suffix.Length)] + suffix;
            if (!used.Contains(name)) return name;
        }
    }
}
