using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Services;
using static SoulLink.Services.BgiDataCenter;

namespace SoulLink.Views;

public partial class DataCenterPage
{
    private CollectionAccount[] _collectionAccounts = [];
    private CollectionSnapshot? _collection;
    private CancellationTokenSource? _collectionRead;
    private bool _settingCollection;
    private long _nextCollectionRead;
    private IDisposable? _collectionWatcher;
    private string? _watchedScript;
    private int _collectionDirty;
    private DateTimeOffset? _nextExpiry;
    private readonly HashSet<string> _openCollectionRows = new(StringComparer.Ordinal);

    private void CancelCollection()
    {
        _collectionRead?.Cancel();
        _collectionRead = null;
        _collectionWatcher?.Dispose();
        _collectionWatcher = null;
        _watchedScript = null;
    }

    private void RefreshCollection(bool force = false)
    {
        if (!_refreshTick.Visible || !CollectionTab.IsSelected || !IsVisible) return;
        var accounts = AnalysisAccounts().Where(AccountScope.UsesLocalDelivery)
            .Select(a => new CollectionAccount(a.Id, a.UserName, a.Caption, a.CollectionScriptDirectory)).ToArray();
        if (!_collectionAccounts.SequenceEqual(accounts))
        {
            string? id = (CollectionSession.SelectedItem as CollectionAccount)?.Id;
            _collectionAccounts = accounts;
            _settingCollection = true;
            CollectionSession.ItemsSource = accounts;
            CollectionSession.SelectedItem = accounts.FirstOrDefault(a => a.Id == id) ?? accounts.FirstOrDefault();
            CollectionProfile.ItemsSource = null;
            _settingCollection = false;
            ClearCollection();
            force = true;
        }
        var now = DateTimeOffset.Now;
        if (now > _nextExpiry) RenderCollectionRoutes();
        else if (CollectionRoutes.ItemsSource is CollectionRow[] rows)
            foreach (var row in rows) row.Tick(now);
        if (!force && (_collectionRead != null || (Volatile.Read(ref _collectionDirty) == 0 && Environment.TickCount64 < _nextCollectionRead))) return;
        _collectionRead?.Cancel();
        Interlocked.Exchange(ref _collectionDirty, 0);
        if (CollectionSession.SelectedItem is not CollectionAccount account)
        {
            CancelCollection();
            CollectionNotice.Text = "没有可查看的本机会话";
            return;
        }
        var request = _collectionRead = new CancellationTokenSource();
        _ = LoadCollectionAsync(account, request);
    }

    private void ClearCollection()
    {
        _collection = null;
        CollectionPath.Text = "";
        _nextExpiry = null;
        _openCollectionRows.Clear();
        CollectionDays.ItemsSource = CollectionPicks.ItemsSource = CollectionRoutes.ItemsSource = null;
        CollectionTotals.Text = CollectionCounts.Text = "";
        EmptyCollectionPicks.Visibility = EmptyCollectionRoutes.Visibility = Visibility.Collapsed;
    }

    private async Task LoadCollectionAsync(CollectionAccount account, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            if (_collection == null) CollectionNotice.Text = "正在读取采集记录…";
            var sources = await Task.Run(() => CollectionSources(account, token), token);
            if (token.IsCancellationRequested) return;
            var old = CollectionProfile.SelectedItem as CollectionSource;
            var source = sources.FirstOrDefault(s => s == old)
                ?? sources.FirstOrDefault(s => s.Script == old?.Script) ?? sources.FirstOrDefault();
            if (source != old) ClearCollection();
            if (CollectionProfile.ItemsSource is not CollectionSource[] current || !current.SequenceEqual(sources))
            {
                _settingCollection = true;
                CollectionProfile.ItemsSource = sources;
                CollectionProfile.SelectedItem = source;
                _settingCollection = false;
            }
            if (_watchedScript != source?.Script || _collectionWatcher == null)
            {
                _collectionWatcher?.Dispose();
                _watchedScript = source?.Script;
                _collectionWatcher = source == null ? null : WatchCollection(source.Script,
                    () => Interlocked.Exchange(ref _collectionDirty, 1));
            }
            var manual = !string.IsNullOrWhiteSpace(account.ScriptDirectory);
            CollectionReset.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            CollectionPath.Text = (manual ? "手动选择  " : "跟随会话  ") + (source?.Script ?? account.ScriptDirectory ?? "未找到采集 JS");
            if (source == null)
            {
                CollectionNotice.Text = manual ? "所选脚本目录不可用，请重新选择或恢复跟随会话" : "请检查该会话的 BetterGI 路径及采集 JS";
                return;
            }
            var snapshot = await Task.Run(() => ReadCollection(source, token), token);
            if (token.IsCancellationRequested) return;
            CollectionNotice.Text = snapshot.Notice.Length == 0
                ? $"采集 JS 更新于 {DateTime.Now:HH:mm:ss}" : snapshot.Notice;
            if (_collection != null && SameCollection(_collection, snapshot)) return;
            _collection = snapshot;
            _settingCollection = true;
            string[] dates = [.. snapshot.Days.Keys.OrderDescending(), "全部日期"];
            string? selected = CollectionDays.SelectedItem as string;
            bool followLatest = CollectionDays.SelectedIndex <= 0;
            CollectionDays.ItemsSource = dates;
            CollectionDays.SelectedItem = !followLatest && selected != null && dates.Contains(selected) ? selected : dates[0];
            _settingCollection = false;
            RenderCollectionPicks();
            RenderCollectionRoutes();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            CollectionNotice.Text = "采集记录读取失败，请稍后刷新";
            App.AppendErrorLog("DataCenterCollectCd", error);
        }
        finally
        {
            if (_collectionRead == request)
            {
                _collectionRead = null;
                _nextCollectionRead = Environment.TickCount64 + 60_000;
            }
            request.Dispose();
        }
    }

    private static bool SameCollection(CollectionSnapshot a, CollectionSnapshot b)
    {
        if (a.HasCd != b.HasCd || a.Days.Count != b.Days.Count || a.Routes.Length != b.Routes.Length ||
            a.Days.Any(day => !b.Days.TryGetValue(day.Key, out var items) || !items.SequenceEqual(day.Value))) return false;
        for (int i = 0; i < a.Routes.Length; i++)
        {
            var x = a.Routes[i];
            var y = b.Routes[i];
            if (x.Name != y.Name || x.Folder != y.Folder || x.Until != y.Until || x.Unknown != y.Unknown ||
                !x.Durations.SequenceEqual(y.Durations) || (x.ScriptPicks == null) != (y.ScriptPicks == null) ||
                !(x.ScriptPicks ?? []).SequenceEqual(y.ScriptPicks ?? [])) return false;
        }
        return true;
    }

    private void CollectionChoose_Click(object sender, RoutedEventArgs e)
    {
        if (CollectionSession.SelectedItem is not CollectionAccount account) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"选择 {account.Label} 的采集 JS 目录（含 pathing 或 record）" };
        if (CollectionProfile.SelectedItem is CollectionSource current) dialog.InitialDirectory = current.Script;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!IsCollectionScript(dialog.FolderName))
        {
            CollectionNotice.Text = "请选择包含 pathing 或 record 的采集 JS 目录，当前目录未更改";
            return;
        }
        SetCollectionDirectory(account, dialog.FolderName);
    }

    private void CollectionReset_Click(object sender, RoutedEventArgs e)
    {
        if (CollectionSession.SelectedItem is CollectionAccount account) SetCollectionDirectory(account, null);
    }

    private void SetCollectionDirectory(CollectionAccount target, string? directory)
    {
        var account = AnalysisAccounts().FirstOrDefault(a => a.Id == target.Id && a.UserName == target.User && AccountScope.UsesLocalDelivery(a));
        if (account == null || CollectionSession.SelectedItem as CollectionAccount != target) return;
        account.CollectionScriptDirectory = directory;
        ConfigStore.Save(App.Config);
        RefreshCollection(force: true);
    }

    private void CollectionSession_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_analysisReady || _settingCollection) return;
        CancelCollection();
        _settingCollection = true;
        CollectionProfile.ItemsSource = null;
        _settingCollection = false;
        ClearCollection();
        RefreshCollection(force: true);
    }

    private void CollectionProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_analysisReady || _settingCollection) return;
        ClearCollection();
        RefreshCollection(force: true);
    }

    private void CollectionPicks_Changed(object sender, RoutedEventArgs e)
    {
        if (_analysisReady && !_settingCollection) RenderCollectionPicks();
    }

    private void RenderCollectionPicks()
    {
        if (_collection == null || CollectionDays.SelectedItem is not string date) return;
        string keyword = CollectionItemSearch.Text.Trim();
        IEnumerable<CollectionItem> items = _collection.Days.TryGetValue(date, out var day) ? day :
            _collection.Days.Values.SelectMany(x => x).GroupBy(item => item.Name)
                .Select(g => new CollectionItem(g.Key, g.Sum(x => x.Count)));
        items = items.Where(x => x.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        var result = (CollectionPickSort.SelectedIndex switch
        {
            1 => items.OrderBy(x => x.Count).ThenBy(x => x.Name),
            2 => items.OrderBy(x => x.Name),
            _ => items.OrderByDescending(x => x.Count).ThenBy(x => x.Name)
        }).ToArray();
        CollectionPicks.ItemsSource = result;
        EmptyCollectionPicks.Text = _collection.Days.Count == 0 ? "该脚本暂无拾取记录" : "暂无匹配的拾取记录";
        CollectionTotals.Text = $"{result.Length:N0} 种  ·  {result.Sum(x => x.Count):N0} 次";
        EmptyCollectionPicks.Visibility = result.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed class CollectionRow : INotifyPropertyChanged
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public required Thickness Indent { get; init; }
        public CollectionRoute? Route { get; init; }
        public bool Folder => Route == null;
        public bool ShowSummary { get; init; }
        public bool Open { get; init; }
        public string Arrow => Open ? "\uE70D" : "\uE76C";
        public bool Cooling { get; init; }
        public string Green { get; init; } = "";
        public string Red { get; init; } = "";
        public string Other { get; init; } = "";
        public string Window { get; init; } = "";
        public string Duration => Route?.DurationMs is long ms ? FormatDuration(ms / 1000.0) : "—";
        public string FolderDuration { get; init; } = "";
        public string DurationHistory => Route?.Durations.Length > 1
            ? "耗时记录（新到旧）  " + string.Join("  ·  ", Route.Durations.Select(t => t is int s ? FormatDuration(s) : "—"))
            : "";
        public string ScriptTitle => "脚本上次拾取" + (Route?.DurationSec is int s ? "  ·  耗时 " + FormatDuration(s) : "");
        public string Expiry => Route?.Until is { } until ? $"刷新于 {until.LocalDateTime:yyyy-MM-dd HH:mm:ss}" :
            Route?.Unknown == true ? "刷新时间未知" : "未设置 CD";
        public string Remaining => Route?.Until is { } until && Cooling ?
            FormatDuration(Math.Max(0, Math.Ceiling((until - _now).TotalSeconds))) : "";
        private DateTimeOffset _now = DateTimeOffset.Now;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Tick(DateTimeOffset now)
        {
            if (!Cooling || Route == null) return;
            _now = now;
            PropertyChanged?.Invoke(this, new(nameof(Remaining)));
        }
        internal static string FormatDuration(double seconds)
        {
            var span = TimeSpan.FromSeconds(seconds);
            return $"{(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
        }
    }

    private void CollectionRoutes_Changed(object sender, RoutedEventArgs e)
    {
        if (_analysisReady && !_settingCollection) RenderCollectionRoutes();
    }

    private void RenderCollectionRoutes()
    {
        if (_collection == null) return;
        var now = DateTimeOffset.Now;
        var routes = _collection.Routes;
        _nextExpiry = routes.Where(r => r.Cooling(now)).Min(r => r.Until);
        string keyword = CollectionRouteSearch.Text.Trim();
        bool Matches(CollectionRoute r) =>
            (r.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) || r.Folder.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || (r.ScriptPicks ?? []).Any(p => p.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            && (CollectionStatus.SelectedIndex switch
            {
                1 => r.Ready(now), 2 => r.Cooling(now), 3 => r.Unknown, _ => true
            });
        var filtered = routes.Where(Matches).ToArray();
        CollectionCounts.Text = $"{filtered.Length:N0} / {routes.Length:N0} 条";
        EmptyCollectionRoutes.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var rows = new List<CollectionRow>();
        void AddLevel(CollectionRoute[] group, string parent, int depth)
        {
            var indent = new Thickness(Math.Min(6, depth) * 13, 0, 0, 0);
            var folders = group.Where(r => r.Folder != parent)
                .GroupBy(r => r.Folder[(parent.Length == 0 ? 0 : parent.Length + 1)..].Split('/')[0])
                .Select(g => new
                {
                    Name = g.Key, Routes = g.ToArray(),
                    First = g.Where(x => x.Cooling(now)).Min(x => x.Until),
                    // Each group contains the matching routes in this entire subtree exactly once.
                    Recorded = g.Count(r => r.DurationMs.HasValue),
                    TotalMs = g.Sum(r => r.DurationMs)
                });
            var leaves = group.Where(r => r.Folder == parent);
            int sort = CollectionRouteSort.SelectedIndex;
            foreach (var folder in sort switch
            {
                1 => folders.OrderBy(f => f.First ?? DateTimeOffset.MaxValue),
                2 => folders.OrderByDescending(f => f.Recorded == 0 ? null : f.TotalMs).ThenBy(f => f.Name),
                _ => folders.OrderBy(f => f.Name)
            })
            {
                string path = parent.Length == 0 ? folder.Name : parent + "/" + folder.Name;
                var subset = folder.Routes;
                int cooling = subset.Count(r => r.Cooling(now)), ready = subset.Count(r => r.Ready(now));
                int unknown = subset.Length - cooling - ready;
                var last = subset.Max(r => r.Until);
                var row = new CollectionRow
                {
                    Key = path, Name = folder.Name, Indent = indent, Open = _openCollectionRows.Contains(path),
                    Green = unknown == subset.Length ? "" : $"已刷新 {ready}", Red = unknown == subset.Length ? "" : $"未刷新 {cooling}",
                    ShowSummary = _collection.HasCd,
                    Other = !_collection.HasCd ? $"{subset.Length:N0} 条路线" : unknown == 0 ? "" : $"CD 未知 {unknown}",
                    FolderDuration = folder.Recorded == 0 ? "暂无耗时记录" :
                        $"总耗时 {CollectionRow.FormatDuration(folder.TotalMs.GetValueOrDefault() / 1000.0)}（{folder.Recorded}/{subset.Length} 条）",
                    Window = folder.First == null ? (unknown == 0 ? "全部已刷新" : "暂无可确认的刷新时间") :
                        $"最早 {folder.First.Value.LocalDateTime:MM-dd HH:mm:ss}    最晚 {last!.Value.LocalDateTime:MM-dd HH:mm:ss}"
                };
                rows.Add(row);
                if (row.Open) AddLevel(subset, path, depth + 1);
            }
            foreach (var r in sort switch
            {
                1 => leaves.OrderBy(r => r.Cooling(now) ? r.Until : DateTimeOffset.MaxValue),
                2 => leaves.OrderByDescending(r => r.DurationMs),
                _ => leaves.OrderBy(r => r.Name)
            })
            {
                string key = r.Folder + "/" + r.Name + ".json";
                rows.Add(new CollectionRow
                {
                    Key = key, Name = r.Name, Route = r, Indent = indent, Open = _openCollectionRows.Contains(key),
                    Cooling = r.Cooling(now), Red = r.Cooling(now) ? "未刷新" : "",
                    Green = r.Ready(now) ? "已刷新" : "", Other = r.Unknown ? "未知" : ""
                });
            }
        }
        AddLevel(filtered, "", 0);
        string? selected = (CollectionRoutes.SelectedItem as CollectionRow)?.Key;
        var scroller = CollectionRoutes.FindChildren<ScrollViewer>().FirstOrDefault();
        double offset = scroller?.VerticalOffset ?? 0;
        CollectionRoutes.ItemsSource = rows.ToArray();
        if (offset > 0 && rows.Any(r => r.Key == selected)) scroller!.ScrollToVerticalOffset(offset);
        if (selected != null) CollectionRoutes.SelectedItem = rows.FirstOrDefault(row => row.Key == selected);
    }

    private void ToggleCollectionRow(CollectionRow row)
    {
        if (!_openCollectionRows.Add(row.Key)) _openCollectionRows.Remove(row.Key);
        CollectionRoutes.SelectedItem = row;
        RenderCollectionRoutes();
        CollectionRoutes.UpdateLayout();
        if (CollectionRoutes.SelectedItem is { } selected)
        {
            CollectionRoutes.ScrollIntoView(selected);
            CollectionRoutes.UpdateLayout();
            if (CollectionRoutes.ItemContainerGenerator.ContainerFromItem(selected) is ListViewItem item)
                item.Focus();
        }
    }

    private void CollectionRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem { Content: CollectionRow row } && e.ClickCount == 1)
        {
            e.Handled = true;
            ToggleCollectionRow(row);
        }
    }

    private void CollectionRow_KeyDown(object sender, KeyEventArgs e)
    {
        if (CollectionRoutes.SelectedItem is not CollectionRow row) return;
        if (e.Key is Key.Enter or Key.Space || e.Key == Key.Right && !row.Open || e.Key == Key.Left && row.Open)
        {
            e.Handled = true;
            ToggleCollectionRow(row);
        }
    }
}
