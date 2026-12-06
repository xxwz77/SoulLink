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
        internal string? Collector { get; set; } = saved?.Collector;
        internal bool FollowAll { get; set; } = saved?.FollowAll ?? false;
        internal Dictionary<string, bool> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal bool Includes(string path) => Overrides.TryGetValue(path, out bool include) ? include
            : Saved?.Choices.TryGetValue(path, out var choice) == true ? choice.Include : FollowAll;
    }

    private sealed record CollectorChoice(string? Id, string Name);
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
        if (_draft is { } draft && _collectorLoad == null && CollectorList.ItemsSource == null)
            _ = LoadCollectorsAsync(draft, _lifetime.Token);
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

        var targets = RouteRepository.Targets();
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
        _collectorLoad?.Cancel();
        if (target == null) _draft = null;
        else if (!_drafts.TryGetValue(target.Key, out _draft) || _draft.Target != target)
            _drafts[target.Key] = _draft = new Draft(target, RouteRepository.Selection(target.Key));

        _rendering = true;
        TargetFields.Visibility = _draft == null ? Visibility.Collapsed : Visibility.Visible;
        PathBox.Text = _draft?.Path ?? "";
        FollowAllCheck.IsChecked = _draft?.FollowAll == true;
        CollectorList.ItemsSource = null;
        CollectorStatus.Text = "";
        _rendering = false;
        ApplyDraftToTree();
        UpdateRollback();
        UpdateActions();
        if (_draft is { } draft && _lifetime is { } lifetime) _ = LoadCollectorsAsync(draft, lifetime.Token);
    }

    private async Task LoadCollectorsAsync(Draft draft, CancellationToken token)
    {
        using var load = CancellationTokenSource.CreateLinkedTokenSource(token);
        _collectorLoad = load;
        CollectorStatus.Text = "正在查找采集 JS…";
        UpdateActions();
        var choices = new List<CollectorChoice> { new(null, "不重建路径组") };
        string message = "";
        try
        {
            var options = await Task.Run(() => CollectCdRouteSync.ListOptions(draft.Target.CollectorRoot, load.Token), load.Token);
            choices.AddRange(options.Select(option => new CollectorChoice(option.Id, option.Name)));
            if (choices.Count == 1) message = "未找到可重建路径组的采集 JS，仍可更新到所填目录。";
        }
        catch (Exception) when (load.IsCancellationRequested) { }
        catch (Exception) { message = "无法读取采集 JS。"; }
        finally
        {
            if (ReferenceEquals(_collectorLoad, load)) _collectorLoad = null;
        }
        if (load.IsCancellationRequested || !ReferenceEquals(_draft, draft)) return;
        if (draft.Collector is { Length: > 0 } missing && choices.All(choice => choice.Id != missing))
        {
            choices.Add(new(missing, "已绑定的采集器当前不可用"));
            message = message.Length > 0 ? message : "请选择可用的采集 JS，或选择不重建。";
        }
        _rendering = true;
        CollectorList.ItemsSource = choices;
        CollectorList.SelectedItem = choices.FirstOrDefault(choice => choice.Id == draft.Collector) ?? choices[0];
        CollectorStatus.Text = message;
        _rendering = false;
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
        foreach (var node in selected.Descendants().Where(node => node.Item != null))
            draft.Overrides[node.RelativePath] = node.Included == true;
        UpdateSelectionCount();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAllRoutes(true);
    private void ClearSelection_Click(object sender, RoutedEventArgs e) => SetAllRoutes(false);

    private void SetAllRoutes(bool include)
    {
        if (_draft is not { } draft) return;
        foreach (var root in _roots) root.SetBranch(include);
        foreach (string route in _leaves.Keys) draft.Overrides[route] = include;
        UpdateSelectionCount();
    }

    private void UpdateSelectionCount()
    {
        int count = _roots.Sum(root => root.SelectedCount);
        SelectionCount.Text = _catalog == null ? ""
            : _leaves.Count == 0 ? "仓库暂时没有路线。"
            : _draft == null ? $"共 {_leaves.Count} 条路线。选择更新目标后可勾选。"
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
        UpdateRollback();
        UpdateActions();
    }

    private void CollectorList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_rendering && _draft != null && CollectorList.SelectedItem is CollectorChoice choice) _draft.Collector = choice.Id;
    }

    private void FollowAll_Changed(object sender, RoutedEventArgs e)
    {
        if (_rendering || _draft is not { } draft) return;
        foreach (var leaf in _leaves.Values) draft.Overrides[leaf.RelativePath] = leaf.Included == true;
        draft.FollowAll = FollowAllCheck.IsChecked == true;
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
        SaveButton.IsEnabled = !_busy && _draft is { Path.Length: > 0 } && _collectorLoad == null;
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
        var selected = _leaves.Values.Where(node => node.Included == true).Select(node => node.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var displayed = _leaves.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await RunAsync(apply ? "正在保存会话订阅并更新路线…" : "正在保存会话设置…", async token =>
        {
            var result = await RouteRepository.SaveAsync(draft.Target.Key, draft.Path, draft.Collector, draft.FollowAll, selected, displayed, token, apply);
            token.ThrowIfCancellationRequested();
            draft.Saved = RouteRepository.Selection(draft.Target.Key);
            draft.Overrides.Clear();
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
        private bool? _included = false;
        public string Name { get; } = name;
        public string RelativePath { get; } = path;
        public string DateLabel => _latest?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "";
        public List<RouteNode> Children { get; } = [];
        public bool Expanded { get; set; }
        public bool CanCheck { get; private set; }
        internal RouteRepositoryItem? Item { get; } = item;
        internal int SelectedCount { get; private set; }
        internal RouteNode? Parent { get; } = parent;
        public event PropertyChangedEventHandler? PropertyChanged;
        private DateTimeOffset? _latest = item?.Versions.FirstOrDefault()?.PublishedAt;

        public bool? Included
        {
            get => _included;
            set
            {
                if (!CanCheck || _included == value) return;
                bool include = value == true || _included == null;
                SetBranch(include);
                for (var folder = Parent; folder != null; folder = folder.Parent) folder.Aggregate();
                changed(this);
            }
        }

        internal void Reset(Draft? draft)
        {
            bool enabled = draft != null;
            if (enabled != CanCheck)
            {
                CanCheck = enabled;
                PropertyChanged?.Invoke(this, new(nameof(CanCheck)));
            }
            if (Item != null) SetLeaf(draft?.Includes(RelativePath) == true);
            else
            {
                foreach (var child in Children) child.Reset(draft);
                Aggregate();
            }
        }

        internal void SetBranch(bool include)
        {
            if (Item != null) SetLeaf(include);
            else
            {
                foreach (var child in Children) child.SetBranch(include);
                Aggregate();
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

        private void SetLeaf(bool value)
        {
            SelectedCount = value ? 1 : 0;
            SetIncluded(value);
        }

        private void Aggregate()
        {
            SelectedCount = Children.Sum(child => child.SelectedCount);
            SetIncluded(SelectedCount == 0 ? false : Children.All(child => child.Included == true) ? true : null);
        }

        private void SetIncluded(bool? value)
        {
            if (_included == value) return;
            _included = value;
            PropertyChanged?.Invoke(this, new(nameof(Included)));
        }
    }
}
