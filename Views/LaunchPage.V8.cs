using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class LaunchPage
{
    private string? _selectedFlow;
    private bool _allSessions = true;
    private bool _hasFlowDetail;

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (FlowBoard == null) return;
        bool managing = FlowMode.IsChecked == true;
        FlowBoard.Visibility = managing ? Visibility.Visible : Visibility.Collapsed;
        ActionsBoard.Visibility = ActionMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AllSessions.Visibility = FlowBoard.Visibility;
        if (!managing) EndAutomationSelection();
        SyncSessionButtons();
        RefreshAutomationList();
        LayoutFlowDetail();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (FlowBoard == null || AutomationList == null) return;
        _renderedCards = null;
        RefreshAutomationList();
    }

    private void SessionChoice_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton button)
            button.IsChecked = !(_allSessions && FlowMode.IsChecked == true) && button.DataContext == _selectedSession;
    }

    private void SyncSessionButtons()
    {
        AllSessions.IsChecked = _allSessions && FlowMode.IsChecked == true;
        foreach (var choice in SessionChoices.FindChildren<RadioButton>())
            choice.IsChecked = AllSessions.IsChecked != true && choice.DataContext == _selectedSession;
    }

    private void AllSessions_Click(object sender, RoutedEventArgs e)
    {
        EndAutomationSelection();
        _allSessions = true;
        RefreshAutomationList();
    }

    private void SessionChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { DataContext: SessionVm selected }) return;
        _allSessions = false;
        SelectSession(selected);
    }

    // The all-accounts list only contains the same local sessions that the session selector can manage.
    private Account? SessionOwner(SessionVm vm)
        => App.Config.Accounts.FirstOrDefault(a => string.Equals(a.UserName, vm.UserName, StringComparison.OrdinalIgnoreCase)
            && !AccountScope.IsLanAgentPaired(a) && (AccountScope.IsAllowed(a) || AccountScope.IsPrimaryUser(a)));

    private bool SelectOwner(Account account)
    {
        var owner = _sessions.FirstOrDefault(vm => SessionOwner(vm) == account);
        if (owner == null) return false;
        SelectSession(owner);
        return _selectedSession == owner && string.Equals(owner.UserName, account.UserName, StringComparison.OrdinalIgnoreCase);
    }

    private void LayoutFlowDetail()
    {
        bool stacked = ActualWidth < 905;
        FlowDetail.Visibility = _hasFlowDetail ? Visibility.Visible : Visibility.Collapsed;
        FlowDetailColumn.Width = new GridLength(_hasFlowDetail && !stacked ? Math.Clamp(ActualWidth * .25, 275, 342) + 14 : 0);
        Grid.SetRow(FlowDetail, stacked ? 1 : 0);
        Grid.SetColumn(FlowDetail, stacked ? 0 : 1);
        FlowDetail.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(14, 0, 0, 0);
        FlowDetail.MaxHeight = stacked ? Math.Max(120, ActualHeight * .32) : double.PositiveInfinity;
    }

    private void ShowFlowDetail(CardState state)
    {
        var flow = state.Flow;
        FlowName.Text = state.Name;
        FlowAccount.Text = state.Owner.UserName;
        FlowOwner.Text = state.Owner.Caption;
        FlowOwner.ToolTip = state.Owner.Caption;
        FlowSummary.Text = state.Summary;
        FlowStatus.SetResourceReference(TextBlock.ForegroundProperty, state.Status.BrushKey);
        FlowStatus.Text = state.Status.Text;
        FlowSteps.Children.Clear();
        foreach (var node in flow.Nodes.OrderBy(n => n.Y).ThenBy(n => n.X))
        {
            string label = node.Kind switch
            {
                FlowNodeKind.Trigger => "触发条件",
                FlowNodeKind.Condition => "条件",
                FlowNodeKind.Action => "动作",
                _ => "结束"
            };
            var line = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var icon = new TextBlock
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
                Text = node.IsContact ? "\uE823" : node.Kind == FlowNodeKind.Action ? "\uE768" : "\uE73E",
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, node.Kind == FlowNodeKind.Terminate ? "MintBrush" : "DesktopAccent");
            var iconPlate = new Border
            {
                CornerRadius = new CornerRadius(6), Width = 25, Height = 25, Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Top, Child = icon
            };
            iconPlate.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
            line.Children.Add(iconPlate);
            var info = new StackPanel();
            var tag = new TextBlock { Text = label, FontSize = 11, Margin = new Thickness(0,0,0,3) };
            tag.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            info.Children.Add(tag);
            var name = new TextBlock { Text = node.Title, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            info.Children.Add(name);
            line.Children.Add(info);
            FlowSteps.Children.Add(line);
        }
    }
}
