using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class AccountConfigurationRemoval
{
    internal static bool Detach(AppConfig config, Account account)
    {
        if (!config.Accounts.Remove(account)) return false;
        RemoveConnectionFlags(config, account.Id);
        PauseAmbiguousFlows(config, account.UserName);
        CancelPending(config, account.UserName);
        return true;
    }

    internal static void CancelPending(AppConfig config, string name)
    {
        config.PendingAccountHistoryDeletes?.RemoveAll(value => SameName(value, name));
        config.PendingAccountCredentialDeletes?.RemoveAll(value => SameName(value, name));
    }

    private static bool UnusedId(AppConfig config, string id) =>
        !string.IsNullOrWhiteSpace(id) && id != "primary-session" && !config.Accounts.Any(other =>
            string.Equals(other?.Id, id, StringComparison.OrdinalIgnoreCase));

    private static void RemoveConnectionFlags(AppConfig config, string id)
    {
        if (UnusedId(config, id))
        {
            var settings = config.Settings;
            settings.AutoConnectAccountIds?.RemoveAll(value => value == id);
            settings.RecordAccountIds?.RemoveAll(value => value == id);
            settings.RemoteControlAccountIds?.RemoveAll(value => value == id);
            settings.RdpViewOrder?.RemoveAll(value => value == id);
            settings.SessionSlimEdgeAccounts?.Remove(id);
        }
    }

    internal static void Purge(AppConfig config, IEnumerable<string> ids, IEnumerable<string> names)
    {
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!UnusedId(config, id)) continue;
            RemoveConnectionFlags(config, id);
            RemoveActionsAndAutomations(config, id);
        }
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            RemoveNameSettings(config, name);
    }

    internal static Account[] LocalWindowsAccounts(AppConfig config, string username)
        => config.Accounts.Where(account => account != null && AccountScope.UsesLocalDelivery(account)
            && MatchesLocalLogin(account.EffectiveRdpUserName, username)).ToArray();

    private static bool MatchesLocalLogin(string login, string username)
    {
        string[] parts = login.Trim().Split('\\');
        return parts.Length switch
        {
            1 => SameName(parts[0], username),
            2 => (parts[0] == "." || SameName(parts[0], Environment.MachineName)) && SameName(parts[1], username),
            _ => false
        };
    }

    private static void RemoveActionsAndAutomations(AppConfig config, string id)
    {
        var removedIds = new HashSet<string>(StringComparer.Ordinal);
        config.Actions.RemoveAll(action =>
        {
            if (action == null) return false;
            bool remove;
            if (action.Steps is { Count: > 0 } steps)
            {
                // A batch's execution targets come from its steps.
                int removed = steps.RemoveAll(step => step is not null && step.AccountId == id
                    && step.Steps is not { Count: > 0 });
                if (action.AccountId == id) action.AccountId = "";
                remove = removed > 0 && steps.Count == 0;
            }
            else
                remove = action.AccountId == id;
            if (remove && !string.IsNullOrWhiteSpace(action.Id)) removedIds.Add(action.Id);
            return remove;
        });
        removedIds.ExceptWith(config.Actions.Where(action => action != null).Select(action => action.Id));

        config.AutomationProfiles.RemoveAll(profile =>
        {
            if (profile == null) return false;
            int accountsRemoved = profile.AccountIds?.RemoveAll(value => value == id) ?? 0;
            if (accountsRemoved > 0 && profile.AccountIds!.Count == 0) return true;
            int actionsRemoved = profile.ActionIds?.RemoveAll(removedIds.Contains) ?? 0;
            if (actionsRemoved > 0 && profile.ActionIds!.Count == 0) profile.Enabled = false;
            return false;
        });
        config.Automations.RemoveAll(flow => flow?.AccountId == id);
        // Preserve other accounts' graphs and explicit targets. The validator
        // requires a new action selection for a removed shortcut reference.
        foreach (var flow in config.Automations)
        foreach (var node in flow?.Nodes ?? [])
            if (node?.Type == FlowNodeType.ActRunAction && removedIds.Contains(node.Get("actionId")))
                node.Set("actionId", "");
    }

    private static void PauseAmbiguousFlows(AppConfig config, string username)
    {
        if (string.IsNullOrWhiteSpace(username) || !config.Accounts.Any(account => SameName(account?.UserName, username)))
            return;

        foreach (var flow in config.Automations)
        {
            if (flow?.Nodes?.Any(node => SameName(BareName(node?.Get("user")), username)) != true) continue;
            flow.Enabled = false;
            flow.Paused = true;
            flow.PauseReason = "原目标账号已移除，仍有同名账号。请检查节点的目标账号后再运行。";
        }
    }

    // Some ingest tables store the connection ID in "account", while history uses login names.
    // Protect both representations, including aliases retained across a display-name change.
    internal static IEnumerable<string> ActiveHistoryKeys(AppConfig config) =>
        config.Accounts.Where(a => a != null).SelectMany(a => new[] { a.Id, a.UserName, a.EffectiveRdpUserName })
            .Append(QuickActionPlan.PrimaryId).Where(key => !string.IsNullOrWhiteSpace(key));

    internal static bool UnusedName(AppConfig config, string username)
    {
        return !string.IsNullOrWhiteSpace(username) && !AccountScope.IsPrimaryUser(username)
            && !ActiveHistoryKeys(config).Any(key => SameName(BareName(key), BareName(username)));
    }

    private static void RemoveNameSettings(AppConfig config, string username)
    {
        if (!UnusedName(config, username)) return;
        CancelPending(config, username);
        (config.PendingAccountHistoryDeletes ??= []).Add(username);
        (config.PendingAccountCredentialDeletes ??= []).Add(username);

        var settings = config.Settings;
        settings.BgiPinnedUsers?.RemoveAll(name => SameName(name, username));
        settings.BgiUpdateDeselectedUsers?.RemoveAll(name => SameName(name, username));
        RemoveKey(settings.BgiPaths, username);
        RemoveKey(settings.BgiKnownPaths, username);
        RemoveKey(settings.BgiUpdateUserVisibility, username);
        RemoveKey(settings.BgiUpdateActions, username);
        RemoveKey(settings.DepartCloseGenshin, username);
        RemoveKey(settings.DepartBgiQueueModes, username);
        RemoveKey(settings.DepartBgiResumeAfterPreempt, username);
        RemoveKey(settings.MiyousheSignAccounts, username);
        RemoveKey(settings.MiyousheSignProjects, username);
        RemoveKey(settings.MiyousheAccountRegions, username);
        RemoveKey(settings.MiyousheAccountForums, username);
        RemoveKey(settings.MiyousheDefaultRole, username);
        settings.MiyousheExcludedTasks?.RemoveWhere(task =>
            task?.StartsWith(username + "|", StringComparison.OrdinalIgnoreCase) == true);
        foreach (string region in new[] { "cn", "os" })
        {
            string key = region + ":" + username;
            RemoveKey(settings.MiyousheRegionalSignAccounts, key);
            RemoveKey(settings.MiyousheRegionalSignProjects, key);
            RemoveKey(settings.MiyousheRegionalDefaultRoles, key);
        }
    }

    private static string BareName(string? name)
        => string.IsNullOrWhiteSpace(name) ? "" : name[(name.LastIndexOf('\\') + 1)..].Trim();

    private static bool SameName(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void RemoveKey<T>(Dictionary<string, T>? map, string key)
    {
        if (map == null) return;
        foreach (string stored in map.Keys.Where(stored => SameName(stored, key)).ToArray())
            map.Remove(stored);
    }
}
