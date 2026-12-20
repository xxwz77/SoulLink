using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private readonly HashSet<string> _overviewManualRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AutomationProfile> _overviewLegacyRuns = new();
    private readonly HashSet<string> _overviewTogglePending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<AutomationFlow, RunOnceShape> RunOnceShapes = new();

    private sealed class RunOnceShape(AutomationFlow flow)
    {
        private readonly List<FlowNode>? _nodes = flow.Nodes;
        private readonly List<FlowEdge>? _edges = flow.Edges;
        private readonly List<FlowEditorTree>? _trees = flow.EditorTrees;
        private readonly int _nodeCount = flow.Nodes?.Count ?? 0;
        private readonly int _edgeCount = flow.Edges?.Count ?? 0;
        private readonly int _treeCount = flow.EditorTrees?.Count ?? 0;
        internal bool Supported { get; } = SupportsOverviewRunOnce(flow);

        internal bool Matches(AutomationFlow current) =>
            ReferenceEquals(_nodes, current.Nodes) && ReferenceEquals(_edges, current.Edges) &&
            ReferenceEquals(_trees, current.EditorTrees) && _nodeCount == current.Nodes?.Count &&
            _edgeCount == current.Edges?.Count && _treeCount == (current.EditorTrees?.Count ?? 0);
    }

    private sealed record FlowRow(string Name, string Owner, AutomationStatusPresentation Status, string Executions,
        string CountText, string ToggleText, bool CanEdit, AutomationFlow? Flow, AutomationProfile? Profile = null,
        string OwnerTag = "", string? OwnerId = null, bool ShowRunOnce = false, string? RunOnceBlock = null,
        bool ManualRunPending = false, bool TogglePending = false, string TodayText = "")
    {
        public string AccessibleName => $"{Name}，{Owner}，{Status.Text}，{Executions}";
        public string EditHint => !CanEdit ? "" : Profile == null ? "打开流程编辑器" : "编辑一条龙";
        public string EditTooltip => CanEdit ? $"编辑 {Name}" : AccessibleName;
        public string StatusDetails => Executions.Length == 0 ? Status.Text : $"{Status.Text} · {Executions}";
        public string ShortStatus => ManualRunPending ? "执行中" : Flow switch
        {
            null => Status.Text,
            _ when Status.Text.StartsWith("回执待确认", StringComparison.Ordinal) => "回执待确认",
            { Enabled: false } => "未启用",
            { Paused: true } => "已暂停",
            _ when Status.DoneToday => "今日已完成",
            _ when !string.IsNullOrEmpty(Flow.WaitingChannel) => "等待就绪",
            _ when Status.BrushKey == "RoseBrush" => "执行失败",
            _ when Status.BrushKey == "MintBrush" => "执行成功",
            _ when ShowRunOnce && Flow?.NeedsManualTrigger == true => "等待手动",
            _ => "已启用"
        };
        public bool CanToggle => CanEdit && Flow != null;
        public bool ShowClearToday => CanEdit && Status.CanClearToday && ShortStatus == "今日已完成";
        public bool CanRunOnce => ShowRunOnce && RunOnceBlock == null && !ManualRunPending && !TogglePending;
        public bool CanChangeAutomaticRun => CanToggle && !ManualRunPending && !TogglePending;
        public string RunOnceName => $"运行一次，{Name}，{Owner}";
        public string RunOnceTooltip => ManualRunPending ? "正在执行" : RunOnceBlock ??
            (Flow == null ? RunOnceName : $"{RunOnceName}。按当前条件检查一次，仍需满足定时等条件。");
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

    private void FlowsList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ItemsControl list || !e.WidthChanged) return;
        // Reserve the name and action columns first on narrow windows.
        var visibility = e.NewSize.Width >= 480 ? Visibility.Visible : Visibility.Collapsed;
        if (!Equals(list.Resources["FlowTodayVisibility"], visibility))
            list.Resources["FlowTodayVisibility"] = visibility;
    }

    private void RefreshFlows(AppConfig config)
    {
        if (!_refresh.Visible) return;
        var now = DateTime.Now;
        var owners = GetFlowOwners(config);
        var flowsByOwner = config.Automations.ToLookup(flow => flow.AccountId);
        // Compute status and graph support only for rows that can appear in this scope.
        var flows = owners.Where(owner => _selectedAccountId == null || owner.Id == _selectedAccountId)
            .DistinctBy(owner => owner.Id)
            .SelectMany(owner => flowsByOwner[owner.Id].Select(flow => ToFlowRow(flow, owner)));
        if (_selectedAccountId == null)
        {
            var ownerIds = owners.Select(owner => owner.Id).ToHashSet();
            flows = flows.Concat(config.Automations.Where(flow => !ownerIds.Contains(flow.AccountId))
                .Select(flow => ToFlowRow(flow, null)));
        }
        var profiles = config.AutomationProfiles.Select(profile => new FlowRow(
            string.IsNullOrWhiteSpace(profile.Name) ? "未命名配置组" : profile.Name,
            "旧版一条龙", profile.Enabled ? new("已定时", "DesktopAccent") : new("手动", "TextMuted"),
            $"已记录 {profile.RecordedRunCount} 次", $"{profile.RecordedRunCount} 次", "",
            CanEdit: true, Flow: null, Profile: profile, OwnerTag: "旧版",
            ShowRunOnce: AutomationRunner.ResolveSteps(config, profile).Length > 0,
            ManualRunPending: _overviewLegacyRuns.Contains(profile)));

        var rows = (_selectedAccountId == null ? flows.Concat(profiles) : flows).ToArray();
        ShowRows(FlowsList, rows);
        NoFlows.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewFlowButton.IsEnabled = owners.Any(owner => CanManageFlowOwner(owner, config));

        FlowRow ToFlowRow(AutomationFlow flow, Account? owner)
        {
            var (ok, fail) = flow.TodayCounts(now);
            string executions = $"完成 {flow.RunCount} 轮 · 今日成功 {ok}／失败 {fail}";
            var status = AutomationStatusPresentation.ForFlow(flow, now);
            bool canEdit = owner != null && CanManageFlowOwner(owner, config);
            bool showRunOnce = canEdit && ReadRunOnceSupport(flow);
            return new(flow.DisplayName, owner == null ? "账号已移除" : FlowOwnerLabel(owner, config),
                status, executions, $"{flow.RunCount} 轮",
                !flow.Enabled ? "启用" : flow.Paused ? "恢复" : "暂停", canEdit, flow,
                OwnerTag: owner == null ? "已移除" : AccountScope.IsPrimaryUser(owner, config) ? "主账号" : AccountShortName(owner),
                OwnerId: owner?.Id, ShowRunOnce: showRunOnce, RunOnceBlock: showRunOnce ? RunOnceBlocked(flow, status) : null,
                ManualRunPending: _overviewManualRuns.Contains(flow.Id), TogglePending: _overviewTogglePending.Contains(flow.Id),
                TodayText: $"今日成功 {ok} · 失败 {fail}");
        }
    }

    private static bool ReadRunOnceSupport(AutomationFlow flow)
    {
        // Saved edits replace the flow. Live scans only change runtime state;
        // rebuild the projection if a legacy model is normalized in place.
        if (RunOnceShapes.TryGetValue(flow, out var shape) && !shape.Matches(flow))
            RunOnceShapes.Remove(flow);
        return RunOnceShapes.GetValue(flow, static current => new(current)).Supported;
    }

    internal static bool SupportsOverviewRunOnce(AutomationFlow flow) =>
        // The existing manual runner scans the whole saved graph.
        flow.Nodes?.Any(n => n is { Kind: FlowNodeKind.Action or FlowNodeKind.Terminate }) == true &&
        FlowTreeEditing.Read(flow) is { Error.Length: 0, Trees: [{ Combined: false }] };

    private static string? RunOnceBlocked(AutomationFlow flow, AutomationStatusPresentation status) =>
        !flow.Enabled ? "请先启用流程。" : flow.Paused ? "请先恢复流程。" :
        AutomationStatusPresentation.HasPendingReceipt(flow) ? "请先核对待确认的动作回执。" :
        status.DoneToday ? "今天已完成，清除今日标记后可以再运行。" : null;

    private void ManageFlows_Click(object sender, RoutedEventArgs e)
        => Host?.NavigateToFlowManagement();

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

    private async void RunFlowOnce_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FlowRow { CanRunOnce: true } row }) return;
        e.Handled = true;
        var config = App.Config;
        if (row.Profile is { } profile)
        {
            await RunLegacyProfileOnceAsync(config, profile);
            return;
        }
        if (row.Flow is not { } flow) return;
        if (GetFlowOwner(flow, config) is not { } owner || !SupportsOverviewRunOnce(flow) ||
            RunOnceBlocked(flow, AutomationStatusPresentation.ForFlow(flow, DateTime.Now)) != null ||
            _overviewTogglePending.Contains(flow.Id) || !_overviewManualRuns.Add(flow.Id)) return;
        RefreshFlows(config);
        try
        {
            string login = owner.UserName;
            bool local = AccountScope.UsesLocalDelivery(owner);
            string definition = FlowEdits.DefinitionOf(flow);
            var sessions = local ? await SessionService.QueryAsync() : null;
            if (!ReferenceEquals(App.Config, config) || !ReferenceEquals(GetFlowOwner(flow, config), owner) ||
                config.Automations.Count(item => string.Equals(item.Id, flow.Id, StringComparison.OrdinalIgnoreCase)) != 1 ||
                !string.Equals(owner.UserName, login, StringComparison.OrdinalIgnoreCase) ||
                local != AccountScope.UsesLocalDelivery(owner) || definition != FlowEdits.DefinitionOf(flow) ||
                RunOnceBlocked(flow, AutomationStatusPresentation.ForFlow(flow, DateTime.Now)) != null) return;

            int sessionId = sessions == null ? 0 : SessionService.Find(sessions, login)?.Id ?? 0;
            var result = await FlowRunner.RunAsync(flow, sessionId, config, manual: true, bringToForeground: true);
            string details = string.Join(Environment.NewLine, result.Steps);
            LogBus.Write(result.Passed ? LogLevel.Ok : LogLevel.Info, $"手动运行「{flow.DisplayName}」", result.Message);
            ThemedMessage.Info(Window.GetWindow(this), "执行结果",
                details.Length == 0 ? result.Message : result.Message + Environment.NewLine + Environment.NewLine + details);
        }
        catch (Exception error)
        {
            App.AppendErrorLog("OverviewFlowRunOnce", error);
            ThemedMessage.Error(Window.GetWindow(this), "运行失败", error.Message);
        }
        finally
        {
            _overviewManualRuns.Remove(flow.Id);
            RefreshFlows(App.Config);
        }
    }

    private async Task RunLegacyProfileOnceAsync(AppConfig config, AutomationProfile profile)
    {
        if (!config.AutomationProfiles.Contains(profile) || _overviewLegacyRuns.Contains(profile)) return;
        var steps = AutomationRunner.ResolveSteps(config, profile);
        if (steps.Length == 0) return;
        int accounts = steps.Select(step => step.Account.Id).Distinct().Count();
        var window = Window.GetWindow(this);
        if (!ThemedMessage.Confirm(window, "运行一次",
            $"将按「{profile.Name}」已保存的顺序，在 {accounts} 个账号执行 {steps.Length} 项动作。确认执行？")) return;
        if (!ReferenceEquals(config, App.Config) || !config.AutomationProfiles.Contains(profile) ||
            !AutomationRunner.ResolveSteps(config, profile).SequenceEqual(steps) || !_overviewLegacyRuns.Add(profile)) return;
        RefreshFlows(config);
        try
        {
            var result = new TextBlock();
            await AutomationRunner.RunAsync(config, profile, result);
            ThemedMessage.Info(window, "执行结果", result.Text);
        }
        catch (Exception error)
        {
            App.AppendErrorLog("OverviewLegacyAutomationRunOnce", error);
            ThemedMessage.Error(window, "运行失败", error.Message);
        }
        finally
        {
            _overviewLegacyRuns.Remove(profile);
            RefreshFlows(App.Config);
        }
    }

    private async void ToggleFlow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FlowRow { Flow: { } flow, CanChangeAutomaticRun: true } row }) return;
        e.Handled = true;
        var config = App.Config;
        if (GetFlowOwner(flow, config) is not { } owner || _overviewManualRuns.Contains(flow.Id) ||
            !_overviewTogglePending.Add(flow.Id)) return;
        RefreshFlows(config);
        try
        {
            await FlowRunner.SetAutomaticRunAsync(config, flow.Id, owner.Id, enabled: row.ToggleText != "暂停");
        }
        catch (Exception error)
        {
            App.AppendErrorLog("OverviewFlowToggle", error);
            ThemedMessage.Error(Window.GetWindow(this), "自动运行设置未保存", "请刷新任务后重试。");
        }
        finally
        {
            _overviewTogglePending.Remove(flow.Id);
            RefreshFlows(App.Config);
        }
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
