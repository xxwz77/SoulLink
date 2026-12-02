using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class BgiUpdatePage
{
    private sealed record TrustEntry(string Id, string Target, string Label);
    private bool _trustBusy;
    private bool _experimentalVisible;

    private void RefreshTrustVisibility()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.InvokeAsync(RefreshTrustVisibility); return; }
        TrustPanel.Visibility = BgiTrust.Enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!BgiTrust.Enabled) TrustPanel.IsExpanded = false;
        var experimental = ExperimentalModule.Enabled;
        if (_experimentalVisible == experimental) return;
        _experimentalVisible = experimental;
        foreach (var row in _rows)
            if (row.AfterUpdateButton is { } button) ShowAfterUpdateSummary(row, button);
    }

    private async Task TrustOperationAsync(Func<CancellationToken,Task>? action = null)
    {
        if (_trustBusy || !BgiTrust.Enabled) return;
        _trustBusy = true;
        TrustPanel.IsEnabled = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(RemoteLink.DesktopPluginAccountLifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            if (action != null) await action(timeout.Token);
            var reply = await RemoteLink.TrustRequestAsync("list", null, timeout.Token);
            var jobs = await RemoteLink.TrustRequestAsync("jobs", null, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!BgiTrust.Enabled) return;
            var choices = AccountScope.Accounts(App.Config).Where(a => MobileUpdateService.TrustedBgiTarget(a.Id) != null)
                .Select(a => new TrustEntry(a.Id,a.Id,a.Caption)).ToList();
            if (choices.Count > 1) choices.Insert(0,new("*","*","本设备全部已配置会话"));
            TrustAccount.ItemsSource = choices;
            TrustAccount.SelectedIndex = choices.Count == 0 ? -1 : choices[0].Id == "*" ? 1 : 0;
            var grants = reply.GetProperty("grants").EnumerateArray().ToArray();
            TrustEntry Entry(JsonElement g) => new(g.GetProperty("id").GetString()!,g.GetProperty("target").GetString()!,
                g.GetProperty(g.GetProperty("canManage").GetBoolean() ? "username" : "owner").GetString() + " · " +
                g.GetProperty("deviceName").GetString() + " · " + g.GetProperty("label").GetString());
            TrustEntries.ItemsSource = grants.Where(g => g.GetProperty("canManage").GetBoolean() &&
                g.GetProperty("device").GetString() == RemoteLink.BgiTrustDevice).Select(Entry).ToArray();
            TrustEntries.SelectedIndex = 0;
            TrustReceived.ItemsSource = grants.Where(g => !g.GetProperty("canManage").GetBoolean()).Select(Entry).ToArray();
            TrustReceived.SelectedIndex = 0;
            TrustStatus.Text = string.Join("\n", jobs.GetProperty("jobs").EnumerateArray().Take(3).Select(j =>
                "BGI " + j.GetProperty("version").GetString() + " · " + (j.GetProperty("state").GetString() switch
                { "queued" => "等待设备接收", "running" => "更新中", "expired" => "请求已过期",
                    _ => j.GetProperty("message").GetString() })));
        }
        catch (Exception ex) { TrustStatus.Text = ex is OperationCanceledException ? "请求已取消或超时" : ex.Message; }
        finally { _trustBusy = false; TrustPanel.IsEnabled = true; }
    }

    private async void TrustPanel_Expanded(object sender,RoutedEventArgs e) => await TrustOperationAsync();
    private async void TrustRefresh_Click(object sender,RoutedEventArgs e) => await TrustOperationAsync();
    private async void TrustGrant_Click(object sender,RoutedEventArgs e)
    {
        if (TrustAccount.SelectedItem is not TrustEntry selected || string.IsNullOrWhiteSpace(TrustFriend.Text)) return;
        string friend = TrustFriend.Text.Trim(), device = RemoteLink.BgiTrustDevice;
        var targets = selected.Id == "*" ? TrustAccount.Items.OfType<TrustEntry>().Where(t => t.Id != "*").ToArray() : [selected];
        await TrustOperationAsync(async ct =>
        {
            foreach (var target in targets)
                await RemoteLink.TrustRequestAsync("grant", new { device, target = target.Id, label = target.Label, username = friend }, ct);
        });
    }

    private async void TrustRevoke_Click(object sender,RoutedEventArgs e)
    {
        if (TrustEntries.SelectedItem is TrustEntry grant)
            await TrustOperationAsync(ct => RemoteLink.TrustRequestAsync("revoke/" + grant.Id,new { },ct));
    }

    private async void TrustUpdate_Click(object sender,RoutedEventArgs e)
    {
        if (TrustReceived.SelectedItem is not TrustEntry grant) return;
        await TrustOperationAsync(ct => RemoteLink.TrustRequestAsync("request", new { grantId = grant.Id,
            target = grant.Target, version = TrustVersion.Text.Trim(), url = TrustUrl.Text.Trim() },ct));
    }
}
