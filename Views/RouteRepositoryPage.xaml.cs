using Microsoft.Win32;
using SoulLink.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Views;

public partial class RouteRepositoryPage : UserControl
{
    private sealed class Draft(RouteRepositoryTarget target, RouteRepositorySelection? saved)
    {
        internal RouteRepositoryTarget Target { get; } = target;
        internal RouteRepositorySelection? Saved { get; set; } = saved;
        internal string Path { get; set; } = saved?.Path ?? target.DefaultPath;
        private bool? _autoUpdate;
        internal RouteRepositorySelection? Legacy { get; set; }
        internal bool RebuildCollector { get; set; } = saved?.Collector != null;
        internal string? Collector { get; set; } = saved?.Collector;
        internal RouteRepositorySelection? Subscription => Saved ?? Legacy;
        internal bool AutoUpdate
        {
            get => _autoUpdate ?? Subscription?.AutoUpdate ?? true;
            set => _autoUpdate = value;
        }
        internal Dictionary<string, bool> FileChanges { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, bool> FolderChanges { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal bool IncludesFile(string path) => FileChanges.TryGetValue(path, out bool selected)
            ? selected : Subscription?.Choices.GetValueOrDefault(path)?.Include == true;

        internal bool IncludesFolder(string path) => FolderChanges.TryGetValue(path, out bool selected)
            ? selected : Subscription?.Folders?.Contains(path) == true;

        internal HashSet<string> SelectedFolders()
        {
            var folders = new HashSet<string>(Subscription?.Folders ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var (path, selected) in FolderChanges)
            {
                if (selected) folders.Add(path);
                else folders.Remove(path);
            }
            return folders;
        }

    }

    private sealed record HistoryChoice(RouteRepositoryVersion Version)
    {
        public string Label => $"第 {Version.Number} 版 · {Version.PublishedAt.LocalDateTime:yyyy-MM-dd}";
    }

    private readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RouteNode> _leaves = new(StringComparer.OrdinalIgnoreCase);
    private List<RouteNode> _roots = [];
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _collectorLoad;
    private object? _account;
    private RouteRepositoryCatalog? _catalog;
    private Draft? _draft;
    private bool _busy;
    private bool _rendering;

    public RouteRepositoryPage() => InitializeComponent();

    internal void FocusUpload() => UploadZipButton.Focus();

    internal void SetActive(bool active)
    {
        if (active == (_lifetime != null)) return;
        RouteRepository.SetPageActive(active);
        if (!active)
        {
            RouteRepository.Changed -= RepositoryChanged;
            var lifetime = _lifetime!;
            _lifetime = null;
            lifetime.Cancel();
            lifetime.Dispose();
            _collectorLoad = null;
            return;
        }

        _lifetime = new CancellationTokenSource();
        RouteRepository.Changed += RepositoryChanged;
        ApplySnapshot();
        if (_draft?.RebuildCollector == true && _collectorLoad == null && CollectorList.ItemsSource == null)
            RefreshCollectorOptions();
        if (_account != null) _ = RefreshAsync();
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
            if (_lifetime == null) return;
            UploadActions.Visibility = RouteRepository.UploadVisible(RouteRepository.CurrentCatalog()) ? Visibility.Visible : Visibility.Collapsed;
            if (_busy) return;
            var previous = _account;
            ApplySnapshot();
            if (_account != null && !ReferenceEquals(previous, _account)) _ = RefreshAsync();
        });
    }

    private void ApplySnapshot()
    {
        var session = RemoteLink.GetRouteCloudSession();
        if (!ReferenceEquals(_account, session?.Identity))
        {
            _account = session?.Identity;
            _drafts.Clear();
            _catalog = null;
            SetStatus("");
            SetDraft(null);
            RebuildTree();
        }
        RepositoryContent.Visibility = session != null ? Visibility.Visible : Visibility.Collapsed;
        SignInNotice.Visibility = session == null ? Visibility.Visible : Visibility.Collapsed;
        if (session == null) return;

        string? revision = _catalog?.Revision;
        _catalog = RouteRepository.CurrentCatalog();
        if (revision != _catalog?.Revision) RebuildTree();
        UploadActions.Visibility = RouteRepository.UploadVisible(_catalog) ? Visibility.Visible : Visibility.Collapsed;
        DeleteRoutesButton.Visibility = _catalog is { CanUpload: true, SupportsRouteDeletion: true }
            ? Visibility.Visible : Visibility.Collapsed;

        var targets = RouteRepository.SessionTargets();
        if (TargetList.ItemsSource is not IReadOnlyList<RouteRepositoryTarget> previous || !previous.SequenceEqual(targets))
        {
            var selected = (TargetList.SelectedItem as RouteRepositoryTarget)?.Key;
            _rendering = true;
            TargetList.ItemsSource = targets;
            TargetList.SelectedValue = selected;
            if (TargetList.SelectedIndex < 0 && targets.Count > 0) TargetList.SelectedIndex = 0;
            _rendering = false;
        }
        NoTargetText.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var target = TargetList.SelectedItem as RouteRepositoryTarget;
        if (_draft?.Target != target)
            SetDraft(target);
        else
        {
            if (revision != _catalog?.Revision) ApplyDraftToTree();
            UpdateRollback();
        }
        UpdateActions();
    }

    private void RebuildTree()
    {
        var expanded = _roots.SelectMany(root => root.Descendants()).Where(node => node.Item == null && node.Expanded)
            .Select(node => node.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, RouteNode>(StringComparer.OrdinalIgnoreCase);
        _roots = [];
        _leaves.Clear();
        foreach (var route in (_catalog?.Routes ?? []).OrderBy(route => route.Path, StringComparer.OrdinalIgnoreCase))
        {
            string[] parts = route.Path.Replace('\\', '/').Split('/');
            List<RouteNode> children = _roots;
            RouteNode? parent = null;
            string path = "";
            foreach (string part in parts.SkipLast(1))
            {
                path = path.Length == 0 ? part : path + "/" + part;
                if (!folders.TryGetValue(path, out var folder))
                {
                    folder = new RouteNode(part, path, null, parent, NodeChanged) { Expanded = expanded.Contains(path) };
                    folders.Add(path, folder);
                    children.Add(folder);
                }
                parent = folder;
                children = folder.Children;
            }
            var leaf = new RouteNode(parts[^1], route.Path, route, parent, NodeChanged);
            _leaves.Add(route.Path, leaf);
            children.Add(leaf);
        }
        foreach (var root in _roots) root.GatherLatestDate();
        RouteTree.ItemsSource = _roots;
    }

    private void TargetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_rendering) SetDraft(TargetList.SelectedItem as RouteRepositoryTarget);
    }

    private void SetDraft(RouteRepositoryTarget? target)
    {
        if (target == null) _draft = null;
        else if (!_drafts.TryGetValue(target.Key, out _draft) || _draft.Target != target)
            _drafts[target.Key] = _draft = new Draft(target, RouteRepository.Selection(target.Key));

        _rendering = true;
        TargetFields.Visibility = _draft == null ? Visibility.Collapsed : Visibility.Visible;
        PathBox.Text = _draft?.Path ?? "";
        RebuildCollectorCheck.IsChecked = _draft?.RebuildCollector == true;
        _rendering = false;
        UpdateLegacySelection(force: true);
        RefreshCollectorOptions();
        UpdateRollback();
    }

    private void UpdateLegacySelection(bool force = false)
    {
        var legacy = _draft is { Saved: null } draft ? RouteRepository.LegacySelection(draft.Path) : null;
        if (!force && ReferenceEquals(_draft?.Legacy, legacy)) return;
        if (_draft != null) _draft.Legacy = legacy;
        LegacyNotice.Visibility = legacy != null ? Visibility.Visible : Visibility.Collapsed;
        _rendering = true;
        AutoUpdateCheck.IsChecked = _draft?.AutoUpdate == true;
        _rendering = false;
        ApplyDraftToTree();
    }

    private void RefreshCollectorOptions()
    {
        _collectorLoad?.Cancel();
        _collectorLoad = null;
        CollectorList.ItemsSource = null;
        CollectorVersionFields.Visibility = Visibility.Collapsed;
        CollectorFields.Visibility = _draft?.RebuildCollector == true ? Visibility.Visible : Visibility.Collapsed;
        if (_draft is { RebuildCollector: true } draft && _lifetime is { } lifetime)
            _ = LoadCollectorsAsync(draft, lifetime.Token);
        else
            UpdateActions();
    }

    private async Task LoadCollectorsAsync(Draft draft, CancellationToken token)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(token);
        _collectorLoad = load;
        CollectorStatus.Text = "正在查找采集 JS…";
        UpdateActions();
        IReadOnlyList<CollectCdRouteSync.CollectorOption> choices = [];
        string message = "路线更新完成后重建路径组。";
        try
        {
            choices = await Task.Run(() => CollectCdRouteSync.ListOptions(draft.Target.CollectorRoot, load.Token), load.Token);
            if (choices.Count == 0) message = "此会话未找到可重建路径组的采集 JS。仅更新路线时请取消勾选。";
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception) { message = "无法读取此会话的采集 JS。"; }
        finally
        {
            if (ReferenceEquals(_collectorLoad, load)) _collectorLoad = null;
        }
        if (load.IsCancellationRequested || !ReferenceEquals(_draft, draft)) return;

        var selected = choices.FirstOrDefault(choice => choice.Id == draft.Collector);
        if (draft.Collector == null && choices.Count == 1) selected = choices[0];
        _rendering = true;
        CollectorList.ItemsSource = choices;
        CollectorList.SelectedItem = selected;
        CollectorVersionFields.Visibility = choices.Count > 1 || (choices.Count == 1 && selected == null)
            ? Visibility.Visible : Visibility.Collapsed;
        CollectorStatus.Text = choices.Count > 0 && selected == null ? "请选择要重建路径组的采集 JS。" : message;
        _rendering = false;
        if (selected != null) draft.Collector = selected.Id;
        UpdateActions();
    }

    private void ApplyDraftToTree()
    {
        foreach (var root in _roots) root.Reset(_draft);
        UpdateSelectionCount();
    }

    private void NodeChanged(RouteNode selected)
    {
        if (_draft is not { } draft) return;
        bool include = selected.Included;
        if (selected.Item != null) draft.FileChanges[selected.RelativePath] = include;
        else
        {
            draft.FolderChanges[selected.RelativePath] = include;
            foreach (var node in selected.Descendants().Skip(1))
            {
                if (node.Item != null && draft.IncludesFile(node.RelativePath)) draft.FileChanges[node.RelativePath] = false;
                if (node.Item == null && draft.IncludesFolder(node.RelativePath)) draft.FolderChanges[node.RelativePath] = false;
            }
        }
        ApplyDraftToTree();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft) return;
        var currentFolders = draft.SelectedFolders();
        foreach (var folder in _roots.SelectMany(root => root.Descendants()).Where(node => node.IsLeafFolder))
        {
            bool covered = false;
            for (var parent = folder.Parent; parent != null && !covered; parent = parent.Parent)
                covered = currentFolders.Contains(parent.RelativePath);
            if (!covered) draft.FolderChanges[folder.RelativePath] = true;
        }
        ApplyDraftToTree();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft) return;
        foreach (string folder in draft.SelectedFolders()) draft.FolderChanges[folder] = false;
        foreach (string file in draft.FileChanges.Keys.Concat(draft.Subscription?.Choices.Keys.AsEnumerable() ?? []).Where(draft.IncludesFile).ToArray())
            draft.FileChanges[file] = false;
        ApplyDraftToTree();
    }

    private void UpdateSelectionCount()
    {
        int count = _roots.Sum(root => root.SelectedCount);
        SelectionCount.Text = _catalog == null ? ""
            : _leaves.Count == 0 ? "仓库暂时没有路线。"
            : _draft == null ? $"共 {_leaves.Count} 条路线。选择 BetterGI 会话后可勾选。"
            : $"已选 {count} / {_leaves.Count} 条路线";
    }

    private void BrowsePath_Click(object sender, RoutedEventArgs e)
    {
        if (_draft == null || _busy) return;
        var dialog = new OpenFolderDialog { Title = "选择该会话的 BetterGI 路线目录" };
        if (Directory.Exists(PathBox.Text)) dialog.InitialDirectory = PathBox.Text;
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) PathBox.Text = dialog.FolderName;
    }

    private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_rendering || _draft == null) return;
        _draft.Path = PathBox.Text;
        if (_draft.Saved == null) UpdateLegacySelection();
        UpdateRollback();
        UpdateActions();
    }

    private void RebuildCollector_Changed(object sender, RoutedEventArgs e)
    {
        if (_rendering || _draft is not { } draft) return;
        draft.RebuildCollector = RebuildCollectorCheck.IsChecked == true;
        RefreshCollectorOptions();
    }

    private void CollectorList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _draft is not { RebuildCollector: true } draft ||
            CollectorList.SelectedItem is not CollectCdRouteSync.CollectorOption choice) return;
        draft.Collector = choice.Id;
        CollectorStatus.Text = "路线更新完成后重建路径组。";
        UpdateActions();
    }

    private void AutoUpdate_Changed(object sender, RoutedEventArgs e)
    {
        if (!_rendering && _draft is { } draft) draft.AutoUpdate = AutoUpdateCheck.IsChecked == true;
    }

    private void RouteTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        UpdateRollback();
        UpdateActions();
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateRollback()
    {
        if (HistoryList == null) return;
        long? selected = (HistoryList.SelectedItem as HistoryChoice)?.Version.Number;
        var route = (RouteTree.SelectedItem as RouteNode)?.Item;
        var selection = _draft is { } draft ? RouteRepository.Selection(draft.Target.Key) : null;
        RouteRepositoryChoice? state = route != null ? selection?.Choices.GetValueOrDefault(route.Path) : null;
        var history = route != null && selection?.Includes(route.Path) == true && state is { Installed: > 0 } &&
            SameDirectory(selection.Path, _draft!.Path)
            ? route.Versions.Where(version => version.Number < state.Installed).Select(version => new HistoryChoice(version)).ToArray()
            : [];
        if (HistoryList.ItemsSource is not HistoryChoice[] previous || !previous.SequenceEqual(history))
        {
            HistoryList.ItemsSource = history;
            HistoryList.SelectedItem = history.FirstOrDefault(option => option.Version.Number == selected);
        }
        RollbackStatus.Text = route == null ? "在左侧选择一条已安装的路线。"
            : state is not { Installed: > 0 } ? $"{route.Path} · 未安装"
            : $"{route.Path} · 当前第 {state.Installed} 版";
        if (route != null && selection != null && !SameDirectory(selection.Path, _draft!.Path))
            RollbackStatus.Text += "。请先保存此会话的新目录。";
        else if (state is { BlockedThrough: > 0 } blocked)
            RollbackStatus.Text += $" · 等待高于第 {blocked.BlockedThrough} 版的新版本";
    }

    private static bool SameDirectory(string left, string right)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim().Trim('"'))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim().Trim('"'))), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    private void UpdateActions()
    {
        if (RollbackButton == null) return;
        RefreshButton.IsEnabled = TargetList.IsEnabled = TargetFields.IsEnabled = RouteTree.IsEnabled = UploadActions.IsEnabled = !_busy;
        SelectAllButton.IsEnabled = ClearSelectionButton.IsEnabled = !_busy && _draft != null && _leaves.Count > 0;
        DeleteRoutesButton.IsEnabled = !_busy && RouteTree.SelectedItem is RouteNode;
        CollectorList.IsEnabled = !_busy && _collectorLoad == null;
        SaveButton.Content = _catalog == null ? "保存会话设置" : "保存并应用";
        SaveButton.IsEnabled = !_busy && _draft is { Path.Length: > 0 } draft &&
            (!draft.RebuildCollector || (_collectorLoad == null && CollectorList.SelectedItem != null));
        HistoryList.IsEnabled = !_busy && HistoryList.Items.Count > 0;
        RollbackButton.IsEnabled = !_busy && HistoryList.SelectedItem is HistoryChoice;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private Task RefreshAsync() => RunAsync("正在加载路线仓库…", async token =>
    {
        var catalog = await RouteRepository.RefreshAsync(token);
        return ($"仓库共有 {catalog.Routes.Length} 条路线。", false);
    });

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft) return;
        bool apply = _catalog != null;
        var folders = draft.SelectedFolders();
        var fileChanges = new Dictionary<string, bool>(draft.FileChanges, StringComparer.OrdinalIgnoreCase);
        await RunAsync(apply ? "正在保存会话订阅并更新路线…" : "正在保存会话设置…", async token =>
        {
            string? collector = draft.RebuildCollector ? draft.Collector : null;
            var result = await RouteRepository.SaveAsync(draft.Target.Key, draft.Path, collector, draft.AutoUpdate, folders, fileChanges, token, apply);
            token.ThrowIfCancellationRequested();
            draft.Saved = RouteRepository.Selection(draft.Target.Key);
            draft.FileChanges.Clear();
            draft.FolderChanges.Clear();
            UpdateLegacySelection(force: true);
            return apply ? ($"已保存订阅。更新 {result.Updated} 条，失败 {result.Failed} 条。", result.Failed > 0)
                : ("已保存会话设置。", false);
        });
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft || (RouteTree.SelectedItem as RouteNode)?.Item is not { } route ||
            HistoryList.SelectedItem is not HistoryChoice choice) return;
        await RunAsync("正在回退路线…", async token =>
        {
            var result = await RouteRepository.RollbackAsync(draft.Target.Key, route.Path, choice.Version.Number, token);
            return (result.Updated > 0 ? $"已回退到第 {choice.Version.Number} 版。" : "本次回退未更新路线。", result.Failed > 0);
        });
    }

    private async void UploadZip_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !RouteRepository.UploadVisible(_catalog)) return;
        var dialog = new OpenFileDialog { Title = "选择路线 ZIP", Filter = "ZIP 压缩包 (*.zip)|*.zip", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await PublishAsync(dialog.FileName);
    }

    private async void UploadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !RouteRepository.UploadVisible(_catalog)) return;
        var dialog = new OpenFolderDialog { Title = "选择要上传的路线文件夹" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await PublishAsync(dialog.FolderName);
    }

    private Task PublishAsync(string path) => RunAsync("正在上传路线…", async token =>
    {
        if (!RouteRepository.UploadVisible(_catalog)) return ("当前账号没有路线上传权限。", true);
        var result = await RouteRepository.PublishAsync(path, token);
        return (result.Message, !result.Ok);
    });

    private async void DeleteRoutes_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _catalog is not { CanUpload: true, SupportsRouteDeletion: true } ||
            !RouteRepository.UploadVisible(_catalog) || RouteTree.SelectedItem is not RouteNode node) return;
        var routes = node.Descendants().Where(item => item.Item != null)
            .Select(item => new RouteRepositoryReference(item.RelativePath, item.Item!.Versions[0].Sha256)).ToArray();
        if (routes.Length == 0) return;
        string selection = string.Join("\n", routes.Take(8).Select(route => route.Path));
        if (routes.Length > 8) selection += $"\n另有 {routes.Length - 8} 条。";
        if (MessageBox.Show(Window.GetWindow(this), $"将从仓库永久删除以下 {routes.Length} 条路线。\n\n{selection}",
            "删除路线", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await RunAsync("正在删除所选路线…", async token =>
        {
            bool refreshed = await RouteRepository.DeleteAsync(routes, token);
            return (refreshed ? $"已删除 {routes.Length} 条路线。" : "已删除路线，暂时无法刷新仓库。", false);
        });
    }

    private async Task RunAsync(string pending, Func<CancellationToken, Task<(string Message, bool Error)>> operation)
    {
        if (_lifetime is not { } lifetime || _busy) return;
        var token = lifetime.Token;
        _busy = true;
        SetStatus(pending);
        UpdateActions();
        try
        {
            var result = await operation(token);
            if (!token.IsCancellationRequested) SetStatus(result.Message, result.Error);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error) { SetStatus(error.Message, error: true); }
        finally
        {
            _busy = false;
            if (ReferenceEquals(_lifetime, lifetime)) ApplySnapshot();
            else if (_lifetime != null && _account != null) _ = RefreshAsync();
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
    }

    private sealed class RouteNode(string name, string path, RouteRepositoryItem? item, RouteNode? parent,
        Action<RouteNode> changed) : INotifyPropertyChanged
    {
        private bool _included;
        private Visibility _checkVisibility = Visibility.Collapsed;
        private bool _canCheck;
        public string Name { get; } = name;
        public string RelativePath { get; } = path;
        public string DateLabel => _latest?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "";
        public List<RouteNode> Children { get; } = [];
        public bool Expanded { get; set; }
        public bool CanCheck => _canCheck;
        public Visibility CheckVisibility => _checkVisibility;
        internal RouteNode? Parent { get; } = parent;
        internal RouteRepositoryItem? Item { get; } = item;
        internal bool IsLeafFolder => Item == null && Children.Count > 0 && Children.All(child => child.Item != null);
        internal int SelectedCount { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;
        private DateTimeOffset? _latest = item?.Versions.FirstOrDefault()?.PublishedAt;

        public bool Included
        {
            get => _included;
            set
            {
                if (!CanCheck || _included == value) return;
                _included = value;
                changed(this);
            }
        }

        internal void Reset(Draft? draft, bool covered = false)
        {
            bool selected = Item == null ? draft?.IncludesFolder(RelativePath) == true
                : draft?.IncludesFile(RelativePath) == true;
            bool show = IsLeafFolder || selected;
            bool canCheck = draft != null && show && !covered;
            var visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (_canCheck != canCheck)
            {
                _canCheck = canCheck;
                PropertyChanged?.Invoke(this, new(nameof(CanCheck)));
            }
            if (_checkVisibility != visibility)
            {
                _checkVisibility = visibility;
                PropertyChanged?.Invoke(this, new(nameof(CheckVisibility)));
            }
            bool include = selected || covered;
            if (_included != include)
            {
                _included = include;
                PropertyChanged?.Invoke(this, new(nameof(Included)));
            }
            if (Item != null) SelectedCount = include ? 1 : 0;
            else
            {
                foreach (var child in Children) child.Reset(draft, include);
                SelectedCount = Children.Sum(child => child.SelectedCount);
            }
        }

        internal IEnumerable<RouteNode> Descendants()
        {
            yield return this;
            foreach (var child in Children)
                foreach (var descendant in child.Descendants()) yield return descendant;
        }

        internal DateTimeOffset? GatherLatestDate()
        {
            foreach (var child in Children)
                if (child.GatherLatestDate() is { } latest && (_latest == null || latest > _latest)) _latest = latest;
            return _latest;
        }

    }
}
