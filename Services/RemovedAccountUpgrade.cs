using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

// One foreground review for installations that predate account cleanup.
// An absent username alone cannot distinguish a removal from a rename.
internal static class RemovedAccountUpgrade
{
    private static bool _reviewing;

    internal static Dictionary<string, string> MissingIds(AppConfig config)
    {
        var missing = new Dictionary<string, string>(StringComparer.Ordinal);
        var current = config.Accounts.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        current.Add(QuickActionPlan.PrimaryId);
        void Add(string id, string example)
        {
            if (!string.IsNullOrWhiteSpace(id) && !current.Contains(id))
                missing.TryAdd(id, example);
        }
        foreach (var action in config.Actions)
            if (action != null)
                foreach (var id in QuickActionPlan.Targets(action)) Add(id, action.Name);
        foreach (var flow in config.Automations)
            if (flow != null) Add(flow.AccountId, flow.Name);
        foreach (var profile in config.AutomationProfiles)
            foreach (var id in profile?.AccountIds ?? []) Add(id, "自动化配置");
        var s = config.Settings;
        foreach (var id in (s.AutoConnectAccountIds ?? []).Concat(s.RecordAccountIds ?? [])
            .Concat(s.RemoteControlAccountIds ?? []).Concat(s.RdpViewOrder ?? [])
            .Concat((s.SessionSlimEdgeAccounts ?? []).Keys)) Add(id, "连接设置");
        return missing;
    }

    internal static string[] MissingNames(AppConfig config, HashSet<string> names)
    {
        var s = config.Settings;
        names.UnionWith((s.BgiPaths ?? []).Keys);
        names.UnionWith((s.BgiKnownPaths ?? []).Keys);
        names.UnionWith(s.BgiPinnedUsers ?? []);
        names.UnionWith((s.BgiUpdateActions ?? []).Keys);
        names.UnionWith((s.BgiUpdateUserVisibility ?? []).Keys);
        names.UnionWith(s.BgiUpdateDeselectedUsers ?? []);
        names.UnionWith((s.DepartCloseGenshin ?? []).Keys);
        names.UnionWith((s.DepartBgiQueueModes ?? []).Keys);
        names.UnionWith((s.DepartBgiResumeAfterPreempt ?? []).Keys);
        names.UnionWith((s.MiyousheSignAccounts ?? []).Keys);
        names.UnionWith((s.MiyousheSignProjects ?? []).Keys);
        names.UnionWith((s.MiyousheAccountRegions ?? []).Keys);
        names.UnionWith((s.MiyousheAccountForums ?? []).Keys);
        names.UnionWith((s.MiyousheDefaultRole ?? []).Keys);
        foreach (var key in (s.MiyousheRegionalSignAccounts ?? []).Keys
            .Concat((s.MiyousheRegionalSignProjects ?? []).Keys).Concat((s.MiyousheRegionalDefaultRoles ?? []).Keys))
            if (key.StartsWith("cn:", StringComparison.OrdinalIgnoreCase) || key.StartsWith("os:", StringComparison.OrdinalIgnoreCase))
                names.Add(key[3..]);
        foreach (var task in s.MiyousheExcludedTasks ?? [])
            if (task?.IndexOf('|') is > 0) names.Add(task[..task.IndexOf('|')]);
        names.ExceptWith(config.PendingAccountHistoryDeletes ?? []);
        return names.Where(n => AccountConfigurationRemoval.UnusedName(config, n)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task ReviewAsync(Window owner, AppConfig config)
    {
        if (_reviewing || config.RemovedAccountCleanupReviewed) return;
        _reviewing = true;
        try
        {
            // The scan may finish after a fresh removal. Never offer those accounts a second time.
            var prior = AccountConfigurationRemoval.ActiveHistoryKeys(config)
                .Select(SessionService.BareName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ids = MissingIds(config);
            var history = await Task.Run(() => AccountHistoryDeletion.FindAccountNames(AppIdentity.DataDir));
            if (!owner.IsVisible || !owner.IsEnabled || Application.Current?.Dispatcher.HasShutdownStarted != false) return;
            var names = MissingNames(config, history).Where(n => !prior.Contains(SessionService.BareName(n))).ToArray();
            if (ids.Count > 0 || names.Length > 0)
            {
                var dialog = new AppDialog("清理旧版遗留的账号数据",
                    "未找到对应连接的快捷动作、一条龙和自动化已按账号 ID 列出。请核对后清理。\n\n" +
                    "用户名可能来自改名或曾经保留的历史，默认不选。勾选后会删除该用户名的本机设置、运行记录、背包、米游社历史和登录凭据。原始日志和备份保留。此操作无法撤销。",
                    confirmation: true, danger: true) { Owner = owner };
                dialog.OfferCleanup("删除勾选的数据");
                var byId = ids.Select(pair => (pair.Key, Box: dialog.AddCleanupChoice($"配置 · {pair.Value}（{pair.Key}）", true))).ToArray();
                var byName = names.Select(name => (name, Box: dialog.AddCleanupChoice($"数据 · {name}", false))).ToArray();
                if (dialog.ShowDialog() == true)
                {
                    var selected = byName.Where(x => x.Box.IsChecked == true && AccountConfigurationRemoval.UnusedName(config, x.name))
                        .Select(x => x.name).ToArray();
                    AccountConfigurationRemoval.Purge(config, byId.Where(x => x.Box.IsChecked == true).Select(x => x.Key), selected);
                    config.RemovedAccountCleanupReviewed = true;
                    ConfigStore.Save(config);
                    if (selected.Length == 0) return;
                    var active = AccountConfigurationRemoval.ActiveHistoryKeys(config).ToArray();
                    var failed = await Task.Run(() => AccountHistoryDeletion.Apply(AppIdentity.DataDir, selected, active, selected));
                    foreach (var name in selected.Except(failed, StringComparer.OrdinalIgnoreCase))
                        AccountConfigurationRemoval.CancelPending(config, name);
                }
            }
            config.RemovedAccountCleanupReviewed = true;
            ConfigStore.Save(config);
        }
        catch (Exception error)
        {
            App.AppendErrorLog("RemovedAccountUpgrade", error);
            LogBus.Warn("旧版账号数据检查未完成", "已保留未处理的项目，下次启动时重试");
        }
        finally { _reviewing = false; }
    }
}
