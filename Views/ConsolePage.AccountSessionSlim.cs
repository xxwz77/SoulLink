using System;
using System.Windows;
using System.Windows.Automation.Peers;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private bool _syncingSessionSlimControl;

    private void WireAccountSessionSlimControl()
    {
        Loaded += (_, _) => AccountSessionSlimming.Changed += OnAccountSessionSlimStatusChanged;
        Unloaded += (_, _) => AccountSessionSlimming.Changed -= OnAccountSessionSlimStatusChanged;
    }

    private void OnAccountSessionSlimStatusChanged(Account account)
    {
        if (ReferenceEquals(_editing?.Account, account)) RefreshAccountSessionSlimControl(account);
    }

    private void RefreshAccountSessionSlimControl(Account account, string? message = null)
    {
        _syncingSessionSlimControl = true;
        try { AccountSessionSlimCheck.IsChecked = account.SessionSlimEnabled; }
        finally { _syncingSessionSlimControl = false; }

        AccountSessionSlimCheck.IsEnabled = !AccountSessionSlimming.IsSaving(account) &&
            (account.SessionSlimEnabled || AccountSessionSlimming.CanEnable(account, out _));
        string detail = message ?? AccountSessionSlimming.Describe(account);
        if (AccountSessionSlimHint.Text == detail) return;
        AccountSessionSlimHint.Text = detail;
        UIElementAutomationPeer.FromElement(AccountSessionSlimHint)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void AccountSessionSlim_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingConfig || _syncingSessionSlimControl || _editing?.Account is not { } account) return;
        bool requested = AccountSessionSlimCheck.IsChecked == true;
        if (requested == account.SessionSlimEnabled) return;
        var message = await AccountSessionSlimming.SetEnabledAsync(account, requested);
        if (ReferenceEquals(_editing?.Account, account)) RefreshAccountSessionSlimControl(account, message);
    }
}
