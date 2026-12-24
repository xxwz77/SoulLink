using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private void RdpQuickActions_Click(object sender, RoutedEventArgs e)
        => ShowRdpActions((Button)sender, chooseOwner: false);

    private void ShowRdpActions(Button anchor, bool chooseOwner)
    {
        if (!anchor.IsVisible || !IsActive) return;
        var menu = new ContextMenu
        {
            PlacementTarget = anchor, Placement = PlacementMode.Bottom,
            Template = (ControlTemplate)anchor.FindResource("RdpActionsMenu"),
            MinWidth = 238, MaxWidth = 430, MaxHeight = Math.Min(520, ActualHeight * .75)
        };

        MenuItem Add(string text, bool heading = false)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                    FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal },
                IsEnabled = !heading
            };
            AutomationProperties.SetName(item, text);
            menu.Items.Add(item);
            return item;
        }

        // Wait for the previous menu to release its mouse capture and keyboard focus.
        void Reopen(bool select) => Dispatcher.BeginInvoke(DispatcherPriority.Input,
            new Action(() => ShowRdpActions(anchor, select)));

        var config = App.Config;
        var owners = OverviewPage.GetActionOwners(config);
        if (chooseOwner)
        {
            Add("选择会话", true);
            foreach (var owner in owners)
            {
                Add(OverviewPage.DescribeAccount(owner)).Click += (_, _) =>
                {
                    var current = OverviewPage.GetActionOwners(App.Config).FirstOrDefault(a => a.Id == owner.Id);
                    if (current != null && ReferenceEquals(config, App.Config))
                        CreateOverviewAction(current);
                    Reopen(false);
                };
            }
        }
        else
        {
            Add("＋ 新增快捷动作").Click += (_, _) => Reopen(true);
            var groups = config.Actions.Where(a => a != null)
                .Select(action => (Action: action, Targets: RdpActionTargets(action, config, owners)))
                .Where(row => row.Targets.Length > 0)
                .GroupBy(row => row.Targets.Length == 1 ? Array.IndexOf(owners, row.Targets[0]) : owners.Length)
                .OrderBy(group => group.Key);
            foreach (var group in groups)
            {
                menu.Items.Add(new Separator());
                bool multi = group.Key == owners.Length;
                string heading = multi ? "多会话" : OverviewPage.DescribeAccount(owners[group.Key]);
                Add(heading, true);
                foreach (var (action, targets) in group)
                {
                    string names = string.Join("、", targets.Select(OverviewPage.DescribeAccount));
                    string label = multi ? $"{action.Name} · {names}" : action.Name;
                    var item = Add(label);
                    AutomationProperties.SetName(item, $"执行快捷动作，{action.Name}，{names}");
                    item.ToolTip = $"执行目标 · {names}";
                    item.Click += async (_, _) =>
                    {
                        if (multi && !Dialogs.ConfirmAction($"将对以下会话执行「{action.Name}」：\n{names}",
                            "执行多会话快捷动作", "执行")) return;
                        var latest = App.Config;
                        var current = RdpActionTargets(action, latest, OverviewPage.GetActionOwners(latest));
                        if (!ReferenceEquals(config, latest) ||
                            !current.Select(a => a.Id).SequenceEqual(targets.Select(a => a.Id)) ||
                            names != string.Join("、", current.Select(OverviewPage.DescribeAccount)))
                        {
                            ThemedMessage.Info(this, "快捷动作已变更", "请重新打开快捷动作列表并核对目标会话。");
                            return;
                        }
                        var result = await RunOverviewActionAsync(action);
                        if (!result.Ok) ThemedMessage.Info(this, "执行失败", result.Message);
                    };
                }
            }
            if (menu.Items.Count == 1) Add("暂无快捷动作", true);
        }
        menu.IsOpen = true;
    }

    private static Account[] RdpActionTargets(ActionItem action, AppConfig config, Account[] owners)
    {
        // Resolve every configured step, never substitute a selected tile or run a partial batch.
        if (QuickActionPlan.IsBatch(action) && action.Steps.Any(step =>
            step == null || QuickActionPlan.IsBatch(step) || string.IsNullOrWhiteSpace(step.AccountId))) return [];
        var ids = QuickActionPlan.Targets(action).ToArray();
        if (ids.Any(id => LaunchPage.ResolveQuickActionOwner(action, id, config) == null)) return [];
        return owners.Where(owner => ActionEditorWindow.TargetsOwner(action, owner, config)).ToArray();
    }
}
