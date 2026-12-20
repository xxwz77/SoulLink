using Microsoft.Win32;
using SoulLink.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoulLink.Views;

public partial class BgiJsRepositoryPage : UserControl
{
    private sealed record UploadDestination(string Name, string? ScriptId);
    private sealed record TargetRow(BgiJsTarget Target, CheckBox Check, TextBlock State, TextBlock Result);

    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _catalogNoticeRefresh;
    private BgiJsCatalog? _catalog;
    private object? _account;
    private bool _accountRefreshPending;
    private bool _busy;
    private bool _rendering;
    private readonly List<TargetRow> _rows = [];
    private Dictionary<string, BgiJsSubscription> _subscriptions = new(StringComparer.Ordinal);
    private Dictionary<string, BgiJsInstallResult> _results = new(StringComparer.Ordinal);

    public BgiJsRepositoryPage() => InitializeComponent();

    private BgiJsScript? SelectedScript => ScriptList.SelectedItem as BgiJsScript;

    internal void SetActive(bool active)
    {
        if (!active)
        {
            if (_lifetime is not { } lifetime) return;
            _lifetime = null;
            BgiJsRepository.Changed -= RepositoryChanged;
            RemoteLink.Changed -= AccountChanged;
            lifetime.Cancel();
            lifetime.Dispose();
            return;
        }

        if (_lifetime != null) return;
        _lifetime = new CancellationTokenSource();
        BgiJsRepository.Changed += RepositoryChanged;
        RemoteLink.Changed += AccountChanged;
        SyncAccount(initial: true);
    }

    private void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo("settings");
    }

    private void RepositoryChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            UploadPanel.Visibility = BgiJsRepository.UploadVisible(_catalog) ? Visibility.Visible : Visibility.Collapsed;
            if (_lifetime is not { } lifetime || _busy) return;
            RefreshTargetRows();
            _ = RefreshCatalogFromNoticeAsync(lifetime.Token);
        });
    }

    private void AccountChanged()
    {
        if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(() => SyncAccount(initial: false));
    }

    private void SyncAccount(bool initial)
    {
        if (_lifetime == null) return;
        object? account = RemoteLink.DesktopPluginSession;
        if (!initial && ReferenceEquals(_account, account)) return;
        _account = account;
        _catalogNoticeRefresh?.Cancel();
        _catalog = null;
        _subscriptions.Clear();
        _results.Clear();
        ScriptList.ItemsSource = null;
        UploadPanel.Visibility = Visibility.Collapsed;
        SignedInContent.Visibility = account != null ? Visibility.Visible : Visibility.Collapsed;
        SignInNotice.Visibility = account == null ? Visibility.Visible : Visibility.Collapsed;
        _accountRefreshPending = account != null && _busy;
        if (account != null && !_busy) _ = RefreshCatalogAsync();
    }

    private async Task RefreshCatalogFromNoticeAsync(CancellationToken lifetime)
    {
        if (_catalogNoticeRefresh != null) return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _catalogNoticeRefresh = refresh;
        try
        {
            var catalog = await BgiJsRepository.RefreshAsync(refresh.Token);
            if (!refresh.IsCancellationRequested && !_busy) RenderCatalog(catalog);
        }
        catch (Exception error)
        {
            // The open view can keep showing its last catalog after connectivity changes.
            if (!refresh.IsCancellationRequested)
                ApplicationLog.Write("bgi-js", $"operation=notice-refresh result=failed reason={error.GetType().Name}");
        }
        finally { _catalogNoticeRefresh = null; }
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) => await RefreshCatalogAsync();

    private Task RefreshCatalogAsync() => RunAsync("正在加载脚本仓库…", async token =>
    {
        object? account = _account;
        var catalog = await BgiJsRepository.RefreshAsync(token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(account, _account)) return "";
        RenderCatalog(catalog);
        return catalog.Scripts.Length == 0 ? "仓库暂时没有脚本。" : "";
    });

    private void RenderCatalog(BgiJsCatalog catalog)
    {
        var previous = SelectedScript?.Id;
        var previousVersion = (VersionList.SelectedItem as BgiJsVersion)?.Version;
        var previousUpload = (UploadDestinationList.SelectedItem as UploadDestination)?.ScriptId;
        _catalog = catalog;
        _rendering = true;
        ScriptList.ItemsSource = catalog.Scripts;
        ScriptList.SelectedValue = previous;
        if (ScriptList.SelectedIndex < 0 && catalog.Scripts.Length > 0) ScriptList.SelectedIndex = 0;

        var destinations = new List<UploadDestination> { new("新脚本", null) };
        if (catalog.CanUpload)
            destinations.AddRange(catalog.Scripts.Where(script => script.CanPublish)
                .Select(script => new UploadDestination(script.Name, script.Id)));
        UploadDestinationList.ItemsSource = destinations;
        UploadDestinationList.SelectedItem = destinations.FirstOrDefault(item => item.ScriptId == previousUpload) ?? destinations[0];
        _rendering = false;
        UploadPanel.Visibility = BgiJsRepository.UploadVisible(catalog) ? Visibility.Visible : Visibility.Collapsed;

        bool sameScript = previous != null && previous == SelectedScript?.Id;
        ShowScript(clearSelection: !sameScript, sameScript ? previousVersion : null);
    }

    private void ScriptList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_rendering) ShowScript(clearSelection: true);
    }

    private void ShowScript(bool clearSelection, string? version = null)
    {
        if (clearSelection)
        {
            _results.Clear();
            foreach (var row in _rows) row.Check.IsChecked = false;
        }

        var script = SelectedScript;
        NoScriptText.Visibility = script == null ? Visibility.Visible : Visibility.Collapsed;
        ScriptDetails.Visibility = script != null ? Visibility.Visible : Visibility.Collapsed;
        if (script == null)
        {
            NoScriptText.Text = _catalog?.Scripts.Length == 0 ? "仓库暂时没有脚本。" : "请选择一个脚本。";
            return;
        }

        ScriptName.Text = script.Name;
        string latest = script.Versions.FirstOrDefault()?.Version ?? "";
        ScriptUploader.Text = latest.Length > 0 ? $"{script.UploaderLabel} · 最新版 {latest}" : script.UploaderLabel;
        ScriptAuthors.Visibility = script.Authors is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ScriptAuthors.Text = script.Authors is { Length: > 0 } authors ? $"作者 · {string.Join("、", authors)}" : "";
        ScriptDescription.Text = script.Description;
        var history = script.Versions.Skip(1).ToArray();
        VersionList.ItemsSource = history;
        VersionList.SelectedItem = history.FirstOrDefault(item => item.Version == version);
        VersionList.IsEnabled = history.Length > 0;
        RefreshTargetRows();
    }

    private void RefreshTargetRows()
    {
        if (SelectedScript is not { } script) return;
        _subscriptions = BgiJsRepository.GetSubscriptions(script.Id).ToDictionary(item => item.TargetId, StringComparer.Ordinal);
        var targets = BgiJsRepository.GetTargets();
        if (!_rows.Select(row => row.Target).SequenceEqual(targets))
        {
            var selected = SelectedTargets().ToHashSet(StringComparer.Ordinal);
            _rows.Clear();
            TargetRows.Children.Clear();
            foreach (var target in targets)
            {
                var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 0, 0, 0) };
                state.SetResourceReference(StyleProperty, "Caption");
                var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 1, 0, 0) };
                result.SetResourceReference(StyleProperty, "Caption");
                var check = new CheckBox { Content = target.Name, IsChecked = selected.Contains(target.Id), Margin = new Thickness(0, 3, 0, 1) };
                check.SetResourceReference(StyleProperty, "GlassCheckBox");
                check.Checked += TargetSelectionChanged;
                check.Unchecked += TargetSelectionChanged;
                var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
                panel.Children.Add(check);
                panel.Children.Add(state);
                panel.Children.Add(result);
                TargetRows.Children.Add(panel);
                _rows.Add(new(target, check, state, result));
            }
        }

        foreach (var row in _rows)
        {
            var subscription = _subscriptions.GetValueOrDefault(row.Target.Id);
            row.State.Text = SubscriptionText(subscription);
            AutomationProperties.SetItemStatus(row.Check, row.State.Text);
            var result = _results.GetValueOrDefault(row.Target.Id);
            row.Result.Text = result?.Message ?? "";
            row.Result.Visibility = result != null ? Visibility.Visible : Visibility.Collapsed;
            row.Result.SetResourceReference(ForegroundProperty, result?.Success == true ? "MintBrush" : "RoseBrush");
        }
        NoTargetText.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActions();
    }

    private static string SubscriptionText(BgiJsSubscription? subscription)
    {
        if (subscription == null) return "未订阅";
        string status = subscription.Enabled ? "已订阅" : "已暂停";
        if (!string.IsNullOrEmpty(subscription.Version)) status += $" · 当前版本 {subscription.Version}";
        if (!string.IsNullOrEmpty(subscription.Folder)) status += $" · 目录 {subscription.Folder}";
        if (subscription.Enabled && subscription.BlockedThrough is { Length: > 0 } blocked)
            status += $" · 等待高于 {blocked} 的新版本";
        return status;
    }

    private void TargetSelectionChanged(object sender, RoutedEventArgs e) => UpdateActions();

    private void VersionList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private string[] SelectedTargets() => _rows.Where(row => row.Check.IsChecked == true).Select(row => row.Target.Id).ToArray();

    private string[] PauseTargets() => SelectedTargets().Where(id => _subscriptions.GetValueOrDefault(id)?.Enabled == true).ToArray();

    private string[] RollbackTargets()
    {
        if (SelectedScript is not { } script || VersionList.SelectedItem is not BgiJsVersion historical) return [];
        int index = Array.IndexOf(script.Versions, historical);
        if (index <= 0) return [];
        var newer = script.Versions.Take(index).Select(version => version.Version).ToHashSet(StringComparer.Ordinal);
        return SelectedTargets().Where(id => _subscriptions.GetValueOrDefault(id) is { } subscription &&
            newer.Contains(subscription.Version)).ToArray();
    }

    private void UpdateActions()
    {
        if (RollbackButton == null) return;
        RefreshCatalog.IsEnabled = ScriptList.IsEnabled = TargetRows.IsEnabled = UploadPanel.IsEnabled = !_busy;
        VersionList.IsEnabled = !_busy && VersionList.Items.Count > 0;
        SubscribeButton.IsEnabled = !_busy && SelectedScript is { Versions.Length: > 0 } && SelectedTargets().Length > 0;
        PauseButton.IsEnabled = !_busy && PauseTargets().Length > 0;
        RollbackButton.IsEnabled = !_busy && RollbackTargets().Length > 0;
    }

    private async void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        var targetIds = SelectedTargets();
        if (SelectedScript is not { } script || targetIds.Length == 0) return;
        await RunAsync("正在订阅并安装脚本…", async token => ShowResults(await BgiJsRepository.SubscribeAsync(script, targetIds, token), token));
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        var targetIds = PauseTargets();
        if (SelectedScript is not { } script || targetIds.Length == 0) return;
        await RunAsync("正在暂停自动更新…", async token =>
        {
            await BgiJsRepository.UnsubscribeAsync(script.Id, targetIds, token);
            token.ThrowIfCancellationRequested();
            _results.Clear();
            RefreshTargetRows();
            return $"已暂停 {targetIds.Length} 个账号的自动更新。";
        });
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        var targetIds = RollbackTargets();
        if (SelectedScript is not { } script || VersionList.SelectedItem is not BgiJsVersion version || targetIds.Length == 0) return;
        await RunAsync($"正在回退到 {version.Version}…", async token =>
            ShowResults(await BgiJsRepository.RollbackAsync(script, version.Version, targetIds, token), token));
    }

    private string ShowResults(IReadOnlyList<BgiJsInstallResult> results, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _results = results.ToDictionary(result => result.TargetId, StringComparer.Ordinal);
        RefreshTargetRows();
        int successful = results.Count(result => result.Success);
        return $"{successful} 个账号成功，{results.Count - successful} 个失败。";
    }

    private async void UploadArchive_Click(object sender, RoutedEventArgs e)
    {
        if (!BgiJsRepository.UploadVisible(_catalog) || _busy) return;
        var dialog = new OpenFileDialog { Title = "选择 BGI JS 脚本压缩包", Filter = "脚本压缩包 (*.zip, *.7z)|*.zip;*.7z|ZIP 压缩包 (*.zip)|*.zip|7z 压缩包 (*.7z)|*.7z", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await UploadAsync(dialog.FileName);
    }

    private async void UploadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!BgiJsRepository.UploadVisible(_catalog) || _busy) return;
        var dialog = new OpenFolderDialog { Title = "选择包含 manifest.json 的 BGI JS 脚本文件夹" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await UploadAsync(dialog.FolderName);
    }

    private Task UploadAsync(string path)
    {
        if (!BgiJsRepository.UploadVisible(_catalog) || UploadDestinationList.SelectedItem is not UploadDestination destination)
            return Task.CompletedTask;
        return RunAsync("正在校验并上传脚本…", async token =>
        {
            await BgiJsRepository.UploadAsync(path, destination.ScriptId, token);
            token.ThrowIfCancellationRequested();
            try
            {
                var catalog = await BgiJsRepository.RefreshAsync(token);
                token.ThrowIfCancellationRequested();
                RenderCatalog(catalog);
                return "上传完成。";
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return "上传完成。暂时无法刷新列表，可稍后点击「刷新仓库」。";
            }
        });
    }

    private async Task RunAsync(string pending, Func<CancellationToken, Task<string>> operation,
        [System.Runtime.CompilerServices.CallerMemberName] string action = "")
    {
        if (_lifetime is not { } lifetime || _busy) return;
        var token = lifetime.Token;
        var focus = Keyboard.FocusedElement as FrameworkElement;
        _busy = true;
        _catalogNoticeRefresh?.Cancel();
        SetStatus(pending);
        UpdateActions();
        try
        {
            string message = await operation(token);
            if (!token.IsCancellationRequested)
            {
                ApplicationLog.Write("bgi-js", $"operation={action} result=completed");
                SetStatus(message);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            ApplicationLog.Write("bgi-js", $"operation={action} result=failed reason={error.GetType().Name}");
            SetStatus(error.Message, error: true);
        }
        finally
        {
            _busy = false;
            if (ReferenceEquals(_lifetime, lifetime))
            {
                UpdateActions();
                if (_accountRefreshPending)
                {
                    _accountRefreshPending = false;
                    _ = RefreshCatalogAsync();
                }
                if (focus is { IsEnabled: true, IsVisible: true } && Keyboard.FocusedElement is not FrameworkElement { IsEnabled: true, IsVisible: true })
                    focus.Focus();
            }
        }
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.SetResourceReference(ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
    }
}
