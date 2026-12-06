using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class BgiTrustPage : UserControl
{
    private sealed record TargetChoice(DesktopSessionTrustTarget Session)
    {
        public string Caption => $"{Session.DeviceName} · {Session.Label}";
        public bool Selected { get; set; }
    }

    private sealed record GrantRow(DesktopSessionTrustGrant Grant, bool Incoming)
    {
        public string Caption => $"{(Incoming ? Grant.Owner : Grant.Username)} · {Grant.DeviceName} · {Grant.Label}";

        public string Detail => string.Join(" · ", AccessText, ExpirationText,
            Grant.IsExpired ? "已到期" : Grant.Paused ? "已暂停" : Incoming && !Grant.Online ? "离线" : "有效");

        private string AccessText => Grant.Access switch
        {
            "view" => "仅观看",
            "full" when Grant.AllowLogs => "完全访问，允许下载日志",
            "full" => "完全访问",
            _ => "权限未知"
        };

        private string ExpirationText => Grant.ExpiresAt is { } end
            ? end.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) + " 到期"
            : "长期";
    }

    private sealed record IncomingOwner(string Name, GrantRow[] Grants, DesktopSessionTrustPlacement Placement)
    {
        public string Caption => $"{Name} · {Grants.Length} 个会话";
    }

    private CancellationTokenSource? _lifetime;
    private bool _busy;
    private bool _rendering;
    private bool _showGranted;
    private TargetChoice[] _targets = [];

    private DesktopSessionTrustGrant? EditedGrant => (Outgoing.SelectedItem as GrantRow)?.Grant;
    private bool HasFullAccess => Choice(AccessChoice) == "full";
    private string? FriendUsername => Friend.Text.Trim() is { Length: > 0 and <= 32 } name && !name.Any(char.IsControl)
        ? name : null;
    private static string? Choice(ComboBox source) => (source.SelectedItem as ComboBoxItem)?.Tag as string;

    public BgiTrustPage()
    {
        InitializeComponent();
        Friend.TextChanged += (_, _) => RefreshActions();
        AccessChoice.SelectionChanged += (_, _) => RefreshActions();
        RevisedDuration.SelectionChanged += (_, _) => RefreshActions();
        Outgoing.SelectionChanged += (_, _) => { if (!_rendering) PopulateEditor(); };
        IncomingOwners.SelectionChanged += (_, _) => { if (!_rendering) PopulateIncomingOwner(); };
        Incoming.SelectionChanged += (_, _) => RefreshActions();
        LegacyOutgoing.SelectionChanged += (_, _) => RefreshLegacyActions();
        LegacyIncoming.SelectionChanged += (_, _) => RefreshLegacyActions();
        LogDay.SelectedDate = LegacyLogDay.SelectedDate = DateTime.Today;
        RefreshActions();
    }

    internal void SetActive(bool active)
    {
        if (!active)
        {
            var lifetime = _lifetime;
            _lifetime = null;
            lifetime?.Cancel();
            lifetime?.Dispose();
            _busy = false;
            return;
        }
        if (_lifetime != null) return;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(RemoteLink.DesktopPluginAccountLifetime);
        _ = RunAsync("正在读取会话授信…", ReloadAsync);
    }

    private async Task ReloadAsync(CancellationToken token)
    {
        var legacy = ReloadLegacyAsync(token);
        try
        {
            var state = await RemoteLink.DesktopSessionTrustListAsync(token);
            token.ThrowIfCancellationRequested();
            RenderList(state);
        }
        finally { await legacy; }
    }

    private void RenderList(DesktopSessionTrustList state)
    {
        var previouslySelected = _targets.Where(row => row.Selected).Select(row => (row.Session.Device, row.Session.Target)).ToHashSet();
        _targets = (state.Owned ?? []).Where(target => RemoteLink.IsIdentifier(target.Device) && IsTargetId(target.Target))
            .DistinctBy(target => (target.Device, target.Target))
            .Select(target => new TargetChoice(target) { Selected = previouslySelected.Contains((target.Device, target.Target)) })
            .ToArray();
        Targets.ItemsSource = _targets;
        TargetsStatus.Text = _targets.Length == 0 ? "暂无可授权的会话。" : "可同时选择多个会话。";
        string? previousGrant = EditedGrant?.Id;
        string? previousIncoming = (Incoming.SelectedItem as GrantRow)?.Grant.Id;
        string? previousOwner = (IncomingOwners.SelectedItem as IncomingOwner)?.Name;
        var outgoing = (state.Outgoing ?? []).Where(grant => RemoteLink.IsIdentifier(grant.Id))
            .Select(grant => new GrantRow(grant, false)).ToArray();
        var owners = (state.Incoming ?? []).Where(grant => RemoteLink.IsIdentifier(grant.Id) && !string.IsNullOrWhiteSpace(grant.Owner))
            .GroupBy(grant => grant.Owner, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCulture)
            .Select(group => new IncomingOwner(group.Key, group.Select(grant => new GrantRow(grant, true)).ToArray(), state.PlacementFor(group.Key)))
            .ToArray();
        _rendering = true;
        try
        {
            Outgoing.ItemsSource = outgoing;
            Outgoing.SelectedItem = outgoing.FirstOrDefault(row => row.Grant.Id == previousGrant);
            IncomingOwners.ItemsSource = owners;
            IncomingOwners.SelectedItem = owners.FirstOrDefault(owner => string.Equals(owner.Name, previousOwner, StringComparison.OrdinalIgnoreCase))
                ?? owners.FirstOrDefault();
            OutgoingEmpty.Visibility = outgoing.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            IncomingEmpty.Visibility = owners.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Outgoing.Visibility = outgoing.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            IncomingOwners.Visibility = owners.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _showGranted = state.ShowGranted;
            ShowGranted.IsChecked = _showGranted;
        }
        finally { _rendering = false; }
        PopulateIncomingOwner(previousIncoming);
        if (previousGrant != null) PopulateEditor();
    }

    private void PopulateIncomingOwner(string? grantId = null)
    {
        var owner = IncomingOwners.SelectedItem as IncomingOwner;
        IncomingOwnerDetail.Visibility = owner == null ? Visibility.Collapsed : Visibility.Visible;
        Incoming.ItemsSource = owner?.Grants;
        Incoming.SelectedItem = owner?.Grants.FirstOrDefault(row => row.Grant.Id == grantId) ?? owner?.Grants.FirstOrDefault();
        var placement = owner?.Placement ?? DesktopSessionTrustPlacement.All;
        PlaceHome.IsChecked = placement.Home;
        PlaceRemote.IsChecked = placement.Remote;
        PlaceConsole.IsChecked = placement.Console;
        PlaceUpdates.IsChecked = placement.Updates;
        PlaceAutomation.IsChecked = placement.Automation;
        PlaceQuickActions.IsChecked = placement.QuickActions;
        RefreshActions();
    }

    private void PopulateEditor()
    {
        var grant = EditedGrant;
        bool editing = grant != null;
        EditorTitle.Text = editing ? "修改授信" : "新增授信";
        Friend.IsReadOnly = editing;
        Friend.Text = grant?.Username ?? "";
        EditedTarget.Text = editing ? $"{grant!.DeviceName} · {grant.Label}" : "";
        EditedTarget.Visibility = OutgoingActions.Visibility = DurationActions.Visibility = NewGrant.Visibility =
            editing ? Visibility.Visible : Visibility.Collapsed;
        NewTargetsPanel.Visibility = NewDurationPanel.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        AccessChoice.SelectedIndex = grant?.Access == "full" ? 1 : 0;
        AllowLogs.IsChecked = grant is { Access: "full", AllowLogs: true };
        NewDuration.SelectedIndex = 0;
        RevisedDuration.SelectedIndex = -1;
        SaveGrant.Content = editing ? "保存权限" : "添加授信";
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (_rendering) return;
        var grant = EditedGrant;
        AllowLogs.IsEnabled = HasFullAccess;
        if (!HasFullAccess) AllowLogs.IsChecked = false;
        SaveGrant.IsEnabled = grant != null || (FriendUsername != null && _targets.Any(target => target.Selected));
        PauseGrant.Content = grant?.Paused == true ? "恢复" : "暂停";
        PauseGrant.IsEnabled = grant is { IsExpired: false };
        ChangeDuration.IsEnabled = grant != null && Choice(RevisedDuration) != null;
        var incoming = (Incoming.SelectedItem as GrantRow)?.Grant;
        bool canDownload = incoming is { Access: "full", AllowLogs: true, IsAvailable: true };
        LogActions.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
        OpenIncoming.Visibility = incoming?.CanOpen == true ? Visibility.Visible : Visibility.Collapsed;
        OpenIncoming.Content = incoming?.Access == "view" ? "观看会话" : "打开会话";
    }

    private async Task RunAsync(string progress, Func<CancellationToken, Task> operation, string? success = null, int timeoutSeconds = 25)
    {
        if (_lifetime is not { IsCancellationRequested: false } lifetime || _busy) return;
        _busy = true;
        RefreshButton.IsEnabled = TrustBody.IsEnabled = false;
        ShowStatus(progress);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await operation(timeout.Token);
            if (ReferenceEquals(_lifetime, lifetime)) ShowStatus(success);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_lifetime, lifetime))
                ShowStatus(ex is OperationCanceledException ? "请求已超时。" : ex.Message, error: true);
        }
        finally
        {
            if (ReferenceEquals(_lifetime, lifetime))
            {
                _busy = false;
                RefreshButton.IsEnabled = TrustBody.IsEnabled = true;
                ShowGranted.IsChecked = _showGranted;
                RefreshActions();
            }
        }
    }

    private void ShowStatus(string? text, bool error = false)
    {
        Status.Text = text;
        Status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
    }

    private Task MutateAsync(string path, object body, string message) => RunAsync("正在保存授信设置…", async ct =>
    {
        await RemoteLink.DesktopSessionTrustAsync(path, body, ct);
        var state = await RemoteLink.DesktopSessionTrustListAsync(ct);
        ct.ThrowIfCancellationRequested();
        RenderList(state);
    }, message);

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync("正在读取会话授信…", ReloadAsync);
    private void TargetSelection_Click(object sender, RoutedEventArgs e) => RefreshActions();

    private void NewGrant_Click(object sender, RoutedEventArgs e)
    {
        Outgoing.SelectedIndex = -1;
        Friend.Focus();
    }

    private async void SaveGrant_Click(object sender, RoutedEventArgs e)
    {
        string access = HasFullAccess ? "full" : "view";
        bool allowLogs = HasFullAccess && AllowLogs.IsChecked == true;
        if (EditedGrant is { } grant)
        {
            await MutateAsync("permissions/" + grant.Id, new { access, allowLogs }, "授信权限已保存。");
            return;
        }
        string? username = FriendUsername;
        var targets = _targets.Where(row => row.Selected)
            .Select(row => new { device = row.Session.Device, target = row.Session.Target }).ToArray();
        if (username == null || targets.Length == 0 || Choice(NewDuration) is not { } duration) return;
        await MutateAsync("grant", new { username, access, allowLogs, duration, targets }, $"已保存 {targets.Length} 项会话授信。");
    }

    private async void PauseGrant_Click(object sender, RoutedEventArgs e)
    {
        if (EditedGrant is not { IsExpired: false } grant) return;
        await MutateAsync("pause/" + grant.Id, new { paused = !grant.Paused }, grant.Paused ? "已恢复授信。" : "已暂停授信。");
    }

    private async void DeleteGrant_Click(object sender, RoutedEventArgs e)
    {
        if (EditedGrant is not { } grant) return;
        await MutateAsync("revoke/" + grant.Id, new { }, "已删除授信。");
        if (EditedGrant == null) Friend.Focus();
    }

    private async void ChangeDuration_Click(object sender, RoutedEventArgs e)
    {
        if (EditedGrant is not { } grant || Choice(RevisedDuration) is not { } duration) return;
        await MutateAsync("duration/" + grant.Id, new { duration }, "已更新授信有效期。");
    }

    private async void ShowGranted_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ShowGranted.IsChecked == true;
        if (enabled == _showGranted) return;
        await MutateAsync("visibility", new { enabled }, "展示设置已保存。");
    }

    private async void SavePlacement_Click(object sender, RoutedEventArgs e)
    {
        if (IncomingOwners.SelectedItem is not IncomingOwner owner) return;
        await MutateAsync("placement", new
        {
            owner = owner.Name,
            home = PlaceHome.IsChecked == true,
            remote = PlaceRemote.IsChecked == true,
            console = PlaceConsole.IsChecked == true,
            updates = PlaceUpdates.IsChecked == true,
            automation = PlaceAutomation.IsChecked == true,
            quickActions = PlaceQuickActions.IsChecked == true
        }, "展示位置已保存。");
    }

    private void OpenIncoming_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime is { IsCancellationRequested: false } && Incoming.SelectedItem is GrantRow row)
            SessionTrustEntries.OpenViewer(row.Grant);
    }

    private async void DownloadLogs_Click(object sender, RoutedEventArgs e)
    {
        if ((Incoming.SelectedItem as GrantRow)?.Grant is not { IsAvailable: true, Access: "full", AllowLogs: true } grant ||
            LogDay.SelectedDate is not { } day) return;
        var date = DateOnly.FromDateTime(day);
        await SaveLogsAsync(date, (output, ct) => RemoteLink.DownloadDesktopSessionTrustLogAsync(grant.Id, date, output, ct));
    }

    private async Task SaveLogsAsync(DateOnly day, Func<Stream, CancellationToken, Task> download)
    {
        var dialog = new SaveFileDialog { Filter = "BGI 日志 (*.zip)|*.zip", FileName = $"BetterGI-{day:yyyy-MM-dd}.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await RunAsync("等待设备打包并传输日志…", async ct =>
        {
            string destination = dialog.FileName;
            string staged = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
            try
            {
                await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await download(output, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(staged, destination, true);
            }
            finally
            {
                try { File.Delete(staged); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }, "日志已保存。", timeoutSeconds: 120);
    }

    private static bool IsTargetId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
