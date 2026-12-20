using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class LaunchPage
{
    private readonly HashSet<string> _selectedAutomationIds = new(StringComparer.OrdinalIgnoreCase);
    private string? _automationSelectionAccountId;
    private bool IsSelectingAutomations => _automationSelectionAccountId != null;

    private string AutomationSelectionLabel(int available) => $"已选 {_selectedAutomationIds.Count} / {available}";

    private void UpdateAutomationSelectionScope(Account? account, List<CardState> cards)
    {
        bool canSelect = account != null && (AccountScope.IsAllowed(account, App.Config)
            || AccountScope.IsPrimaryUser(account.UserName, App.Config)) && cards.Count(c => c.Owner == account) >= 2;
        if (IsSelectingAutomations && (!canSelect || _automationSelectionAccountId != account?.Id))
            EndAutomationSelection();

        if (IsSelectingAutomations)
            _selectedAutomationIds.IntersectWith(cards.Select(card => card.Flow.Id));
        AutomationMultiSelectButton.IsEnabled = canSelect;
        AutomationMultiSelectButton.Content = IsSelectingAutomations ? "取消多选" : "多选";
        AutomationMergeButton.Visibility = IsSelectingAutomations ? Visibility.Visible : Visibility.Collapsed;
        AutomationMergeButton.IsEnabled = _selectedAutomationIds.Count >= 2;
        BtnNewAutomation.Visibility = IsSelectingAutomations ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EndAutomationSelection()
    {
        _automationSelectionAccountId = null;
        _selectedAutomationIds.Clear();
        _renderedCards = null;
    }

    private void AutomationMultiSelect_Click(object sender, RoutedEventArgs e)
    {
        if (IsSelectingAutomations) EndAutomationSelection();
        else
        {
            if (_renderedAccount is not { } account || !SelectOwner(account)) return;
            _allSessions = false;
            SyncSessionButtons();
            _automationSelectionAccountId = account.Id;
            _renderedCards = null;
        }
        RefreshAutomationList();
    }

    private CheckBox BuildAutomationSelection(AutomationFlow flow)
    {
        var check = new CheckBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = _selectedAutomationIds.Contains(flow.Id)
        };
        check.SetResourceReference(StyleProperty, "GlassCheckBox");
        AutomationProperties.SetName(check, $"选择流程 {flow.DisplayName}");

        void UpdateSelection(object sender, RoutedEventArgs e)
        {
            if (!IsSelectingAutomations || _automationSelectionAccountId != flow.AccountId) return;
            if (check.IsChecked == true) _selectedAutomationIds.Add(flow.Id);
            else _selectedAutomationIds.Remove(flow.Id);
            AutomationMergeButton.IsEnabled = _selectedAutomationIds.Count >= 2;
            AutomationMeta.Text = AutomationSelectionLabel(_renderedCards?.Count ?? AutomationList.Children.Count);
        }

        check.Checked += UpdateSelection;
        check.Unchecked += UpdateSelection;
        return check;
    }

    private void AutomationMerge_Click(object sender, RoutedEventArgs e)
    {
        if (!IsSelectingAutomations || _selectedAutomationIds.Count < 2) return;
        try
        {
            var config = App.Config;
            var merge = WorkbenchMergeService.CreateDraft(config, _selectedAutomationIds.ToArray());
            var account = config.Accounts.FirstOrDefault(owner => owner.Id == merge.Flow.AccountId);
            if (account == null) throw new InvalidOperationException("流程所属会话已移除。");

            OpenFlowEditor(merge.Flow, account, isNew: true, merge: merge);
            if (merge.Saved) EndAutomationSelection();
            RefreshAutomationList();
        }
        catch (InvalidOperationException ex)
        {
            ThemedMessage.Info(Window.GetWindow(this), "无法合并流程图", ex.Message);
            RefreshAutomationList();
        }
    }
}
