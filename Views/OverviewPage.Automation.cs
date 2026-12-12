using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private sealed record FlowRow(string Name, string Owner, AutomationStatusPresentation Status, string Executions,
        string ToggleText, bool CanEdit, AutomationFlow? Flow, AutomationProfile? Profile = null, string OwnerTag = "", string? OwnerId = null)
    {
        public string AccessibleName => $"{Name}，{Owner}，{Status.Text}，{Executions}";
        public string EditHint => !CanEdit ? "" : Profile == null ? "打开流程编辑器" : "编辑一条龙";
        public string EditTooltip => CanEdit ? $"编辑 {Name}" : AccessibleName;
        public string StatusDetails => Executions.Length == 0 ? Status.Text : $"{Status.Text} · {Executions}";
        public string ShortStatus => Flow switch
        {
            null => Status.Text,
            { Enabled: false } => "未启用",
            { Paused: true } => "已暂停",
            _ when Status.DoneToday => "今日已完成",
            _ when Status.BrushKey == "AmberBrush" => "等待确认",
            _ when Status.BrushKey == "RoseBrush" => "执行失败",
            _ when Status.BrushKey == "MintBrush" => "执行成功",
            { RunCount: > 0 } flow => $"已启用 · {flow.RunCount} 次",
            _ => "已启用"
        };
        public bool CanToggle => CanEdit && Flow != null;
        public bool CanClearToday => CanEdit && Status.CanClearToday;
        public string ToggleName => $"{ToggleText}自动运行：{Name}，{Owner}";
    }

    private static bool CanManageFlowOwner(Account account, AppConfig config)
        => AccountScope.IsAllowed(account, config) || AccountScope.IsPrimaryUser(account, config);

    private static Account[] GetFlowOwners(AppConfig config)
        => config.Accounts.Where(account => account != null)
            .Select((account, index) => (Account: account, Order: account.SortOrder > 0 ? account.SortOrder : index + 1))
            .OrderByDescending(entry => AccountScope.IsPrimaryUser(entry.Account, config))
            .ThenBy(entry => entry.Order)
            .Select(entry => entry.Account).ToArray();

    private static string FlowOwnerLabel(Account account, AppConfig config)
        => account.Id == QuickActionPlan.PrimaryId ? account.Caption : DescribeAccount(account);

    private void RefreshFlows(AppConfig config)
    {
        var now = DateTime.Now;
        var owners = GetFlowOwners(config);
        var flowsByOwner = config.Automations.ToLookup(flow => flow.AccountId);
        var ownerIds = owners.Select(owner => owner.Id).ToHashSet();
        var flows = owners.DistinctBy(owner => owner.Id)
            .SelectMany(owner => flowsByOwner.Contains(owner.Id) ? flowsByOwner[owner.Id].Select(flow => ToFlowRow(flow, owner))
                : AccountScope.IsAllowed(owner, config) ? new[] { ToEmptyFlowRow(owner) } : Array.Empty<FlowRow>())
            .Concat(config.Automations.Where(flow => !ownerIds.Contains(flow.AccountId)).Select(flow => ToFlowRow(flow, null)));
        var profiles = config.AutomationProfiles.Select(profile => new FlowRow(
            string.IsNullOrWhiteSpace(profile.Name) ? "未命名配置组" : profile.Name,
            "旧版一条龙", profile.Enabled ? new("已定时", "DesktopAccent") : new("手动", "TextMuted"),
            $"已记录 {profile.RecordedRunCount} 次", "", CanEdit: true, Flow: null, Profile: profile, OwnerTag: "旧版"));

        var rows = _selectedAccountId == null ? flows.Concat(profiles).ToArray()
            : flows.Where(row => row.OwnerId == _selectedAccountId).ToArray();
        ShowRows(FlowsList, rows);
        NoFlows.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewFlowButton.IsEnabled = owners.Any(owner => CanManageFlowOwner(owner, config));

        FlowRow ToFlowRow(AutomationFlow flow, Account? owner)
        {
            var (ok, fail) = flow.TodayCounts(now);
            string executions = $"完成 {flow.RunCount} 轮";
            if (ok > 0 || fail > 0) executions += $" · 今日成功 {ok}／失败 {fail}";
            return new(flow.DisplayName, owner == null ? "账号已移除" : FlowOwnerLabel(owner, config),
                AutomationStatusPresentation.ForFlow(flow, now), executions,
                !flow.Enabled ? "启用" : flow.Paused ? "恢复" : "暂停", owner != null && CanManageFlowOwner(owner, config), flow,
                OwnerTag: owner == null ? "已移除" : AccountScope.IsPrimaryUser(owner, config) ? "主账号" : AccountShortName(owner),
                OwnerId: owner?.Id);
        }

        FlowRow ToEmptyFlowRow(Account owner) => new("", DescribeAccount(owner), new("暂无自动化", "TextSecondary"),
            "", "", CanEdit: false, Flow: null, OwnerTag: AccountShortName(owner), OwnerId: owner.Id);
    }

    private void ManageFlows_Click(object sender, RoutedEventArgs e)
        => Host?.NavigateTo("launch");

    private void NewFlow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var config = App.Config;
        var owners = GetFlowOwners(config).Where(owner => CanManageFlowOwner(owner, config)).ToArray();
        ShowOwnerMenu(button, owners, config, CreateFlow);
    }

    private static void ShowOwnerMenu(Button button, IReadOnlyList<Account> owners, AppConfig config, Action<Account> select)
    {
        if (owners.Count == 1)
        {
            select(owners[0]);
            return;
        }
        if (owners.Count == 0) return;

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var owner in owners)
        {
            var item = new MenuItem { Header = FlowOwnerLabel(owner, config) };
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                select(owner);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void CreateFlow(Account owner)
    {
        var config = App.Config;
        if (!config.Accounts.Contains(owner) || !CanManageFlowOwner(owner, config)) return;
        Host?.CreateOverviewFlow(owner);
        RefreshFlows(config);
    }

    private static Account? GetFlowOwner(AutomationFlow flow, AppConfig config)
        => config.Automations.Contains(flow)
            ? config.Accounts.FirstOrDefault(account => account?.Id == flow.AccountId && CanManageFlowOwner(account, config)) : null;

    private void WorkbenchCopyMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement placement } menu) return;
        switch (placement.Tag)
        {
            case FlowRow { Flow: { } flow } row:
                WorkbenchCopyMenu.Populate(menu, placement, "automation", flow.Id,
                    () => RefreshFlows(App.Config), CanManageFlowOwner);
                var delete = new MenuItem { Header = "删除流程", IsEnabled = row.CanEdit };
                delete.Click += (_, _) =>
                {
                    var config = App.Config;
                    if (GetFlowOwner(flow, config) is not { } owner) return;
                    var window = Window.GetWindow(this);
                    if (!ThemedMessage.Confirm(window, "删除流程",
                        $"确定删除「{FlowOwnerLabel(owner, config)}」的流程「{flow.DisplayName}」吗？")) return;
                    if (GetFlowOwner(flow, config) == null) return;
                    if (!FlowRunner.TryEditIdleFlow(flow.Id, () => config.Automations.Remove(flow)))
                    {
                        ThemedMessage.Info(window, "无法删除", "流程正在执行，完成后可以删除。");
                        return;
                    }
                    ConfigStore.Save(config);
                    RefreshFlows(config);
                };
                menu.Items.Add(delete);
                break;
            default:
                menu.IsOpen = false;
                break;
        }
    }

    private void Flow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FlowRow row } || Host is not { } host) return;
        var config = App.Config;
        if (row.Profile is { } profile && config.AutomationProfiles.Contains(profile))
            host.EditOverviewProfile(profile, () => RefreshFlows(App.Config));
        else if (row.Flow is { } flow && GetFlowOwner(flow, config) is { } owner)
        {
            host.EditOverviewFlow(flow, owner);
            RefreshFlows(config);
        }
    }

    private void ToggleFlow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FlowRow { Flow: { } flow } }) return;
        var config = App.Config;
        if (GetFlowOwner(flow, config) == null) return;
        flow.ToggleAutomaticRun();
        ConfigStore.Save(config);
        RefreshFlows(config);
    }

    private void ClearFlowToday_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FlowRow { Flow: { } flow } }) return;
        var config = App.Config;
        if (GetFlowOwner(flow, config) == null) return;
        AutomationStatusPresentation.ClearToday(config, flow, DateTime.Now);
        RefreshFlows(config);
    }
}
