using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    private static readonly Lock InventorySubscriptionsGate = new();
    private static readonly Dictionary<string, InventorySubscription> InventorySubscriptions = new(StringComparer.OrdinalIgnoreCase);
    private static IDisposable? _inventoryBindingTick;

    internal static void StartInventory()
    {
        lock (InventorySubscriptionsGate)
        {
            if (_inventoryBindingTick != null) return;
            AccountDataChanged += InventoryBindingChanged;
            _inventoryBindingTick = TickHub.RegisterBackground("BgiInventory.Bindings", 30, ReconcileInventoryBindings);
        }
        _ = Task.Run(ReconcileInventoryBindings);
    }

    internal static void StopInventory()
    {
        lock (InventorySubscriptionsGate)
        {
            AccountDataChanged -= InventoryBindingChanged;
            _inventoryBindingTick?.Dispose();
            _inventoryBindingTick = null;
            foreach (var subscription in InventorySubscriptions.Values) subscription.Dispose();
            InventorySubscriptions.Clear();
        }
        StopConfigurationWatchers();
    }

    private static void InventoryBindingChanged(string user) => _ = Task.Run(ReconcileInventoryBindings);

    private static void ReconcileInventoryBindings()
    {
        try
        {
            var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in AccountScope.Accounts(App.Config))
            {
                try
                {
                    var (account, root) = FindInventoryRoot(entry.UserName);
                    current[account] = root;
                }
                catch (Exception error) when (error is InventoryFault or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // This account has no accessible and exclusive binding.
                }
            }
            lock (InventorySubscriptionsGate)
            {
                if (_inventoryBindingTick == null) return;
                foreach (string account in InventorySubscriptions.Keys.ToArray())
                    if (!current.TryGetValue(account, out string? root) || !SameInventoryRoot(InventorySubscriptions[account].Root, root))
                    {
                        InventorySubscriptions[account].Dispose();
                        InventorySubscriptions.Remove(account);
                    }
                foreach (var (account, root) in current)
                    GetOrStartInventorySubscription(account, root).RetryIfNeeded();
            }
        }
        catch (Exception error) { LogBus.Warn("更新背包扫描订阅失败", error.GetType().Name); }
    }

    private static bool SameInventoryRoot(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static InventorySubscription GetOrStartInventorySubscription(string account, string root)
    {
        // The caller holds InventorySubscriptionsGate.
        if (InventorySubscriptions.TryGetValue(account, out var existing))
        {
            if (SameInventoryRoot(existing.Root, root)) return existing;
            existing.Dispose();
        }
        var subscription = new InventorySubscription(account, root);
        InventorySubscriptions[account] = subscription;
        return subscription;
    }

    private static InventorySubscription GetInventorySubscription(string account, string root)
    {
        lock (InventorySubscriptionsGate) return GetOrStartInventorySubscription(account, root);
    }

    private static Task<InventoryFolder[]> ReadInventorySnapshotAsync(string account, string root) =>
        ReadInventorySnapshotAsync(GetInventorySubscription(account, root));

    private static async Task<InventoryFolder[]> ReadInventorySnapshotAsync(InventorySubscription subscription)
    {
        try { return await subscription.ReadAsync().ConfigureAwait(false); }
        catch (TimeoutException) { throw new InventoryFault(503, "正在读取背包扫描，请稍后刷新"); }
        catch (OperationCanceledException) { throw new InventoryFault(409, "账号绑定已更改，请稍后重试"); }
    }

    private sealed class InventorySubscription : IDisposable
    {
        private readonly string _account;
        private readonly string _scripts;
        private readonly string _preferred;
        private readonly string _legacy;
        private volatile string _target;
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _watcherGate = new();
        private readonly Lock _changesGate = new();
        private readonly HashSet<string> _changes = new(StringComparer.OrdinalIgnoreCase);
        private bool _fullScan = true;
        private readonly Dictionary<string, InventoryFolder> _sourceFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly Channel<byte> _events = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile InventoryFolder[] _snapshot = [];
        private volatile InventoryFault? _failure;
        private long _retentionDay;
        private FileSystemWatcher? _watcher;
        private int _replaceWatcher;
        private bool _disposed;

        internal string Root { get; }
        internal InventoryFolder[] Snapshot => _snapshot;

        internal InventorySubscription(string account, string root)
        {
            _account = account;
            Root = root;
            _scripts = Path.Combine(root, "User", "JsScript");
            _preferred = Path.Combine(_scripts, InventoryScannerName, "record");
            _legacy = Path.Combine(_scripts, LegacyInventoryScannerName, "record");
            _target = _legacy;
            _ = Task.Run(() => RunAsync(_stop.Token));
            SignalFullScan();
        }

        internal async Task<InventoryFolder[]> ReadAsync()
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (_failure is { } error) throw error;
            return _snapshot;
        }

        internal void RetryIfNeeded()
        {
            lock (_watcherGate)
                if (_watcher == null || _failure != null || Interlocked.Read(ref _retentionDay) < DateTime.Today.Ticks)
                    SignalFullScan();
        }

        internal void ClearSnapshot(string profile, long clearedThrough)
        {
            // Capture and clear both publish under InventoryHistoryGate.
            _snapshot = _snapshot.Select(folder => folder.Profile.Id == profile
                ? folder with { Files = [], Records = [], ClearedThrough = clearedThrough } : folder).ToArray();
        }

        private void SignalFullScan()
        {
            lock (_changesGate)
            {
                _fullScan = true;
                _changes.Clear();
            }
            _events.Writer.TryWrite(0);
        }

        private void SignalPath(string path)
        {
            string target = _target;
            if (!Under(path, target))
            {
                if (SameInventoryRoot(path, _preferred) || Under(_preferred, path) ||
                    SameInventoryRoot(path, _legacy) || Under(_legacy, path))
                    SignalFullScan();
                return;
            }
            string relative = Path.GetRelativePath(target, path);
            string[] parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length > 2 || parts.Length == 2 && !IsInventoryScanName(parts[1]) &&
                !parts[1].Equals(InventoryArchiveName, StringComparison.OrdinalIgnoreCase)) return;
            lock (_changesGate)
            {
                if (!_fullScan && _changes.Add(path) && _changes.Count > 1024)
                {
                    _fullScan = true;
                    _changes.Clear();
                }
            }
            _events.Writer.TryWrite(0);
        }

        private (bool Full, string[] Paths) TakeChanges()
        {
            lock (_changesGate)
            {
                var result = (_fullScan, _changes.ToArray());
                _fullScan = false;
                _changes.Clear();
                return result;
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (byte signal in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    while (_events.Reader.TryRead(out _)) { }
                    var (full, paths) = TakeChanges();
                    if (!full && paths.Length == 0) continue;
                    try
                    {
                        RequireCurrentInventoryRoot(_account, Root);
                        full |= ArmWatcher(ct);
                        string target = Directory.Exists(Path.GetDirectoryName(_preferred)) ? _preferred : _legacy;
                        full |= !SameInventoryRoot(target, _target);
                        _target = target;
                        var delta = full ? null : await ReadChangedFoldersAsync(target, paths, ct).ConfigureAwait(false);
                        var folders = delta == null ? DiscoverInventory(target, ct) : delta.Folders;
                        if (delta == null && !folders.Any(folder => folder.Files.Length > 0) &&
                            _snapshot.Any(folder => folder.Files.Length > 0) && Directory.Exists(target))
                        {
                            // Writers can still hold the file on the first notification.
                            await Task.Delay(650, ct).ConfigureAwait(false);
                            folders = DiscoverInventory(target, ct);
                        }
                        lock (InventoryHistoryGate)
                        {
                            RequireCurrentInventoryRoot(_account, Root);
                            var published = CaptureInventoryHistory(_account, Root, target, folders.ToArray(), ct, delta?.Changes);
                            ct.ThrowIfCancellationRequested();
                            if (delta == null)
                            {
                                _sourceFolders.Clear();
                                _snapshot = published;
                            }
                            else
                            {
                                foreach (string profile in delta.Changes.Keys) _sourceFolders.Remove(profile);
                                _snapshot = SortInventoryFolders(_snapshot.Where(folder =>
                                    !delta.Changes.ContainsKey(folder.Profile.Id)).Concat(published));
                            }
                            foreach (var folder in folders) _sourceFolders[folder.Profile.Id] = folder;
                            _failure = null;
                            Interlocked.Exchange(ref _retentionDay, DateTime.Today.Ticks);
                        }
                    }
                    catch (InventoryFault error) { _failure = error; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
                    {
                        LogBus.Warn("读取背包扫描失败", error.GetType().Name);
                        _failure = new InventoryFault(503, "无法读取背包扫描，请稍后刷新");
                    }
                    _ready.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                _ready.TrySetCanceled(ct);
                _stop.Dispose();
            }
        }

        private sealed record InventoryDelta(InventoryFolder[] Folders, Dictionary<string, InventoryHistoryChange> Changes);

        private async Task<InventoryDelta> ReadChangedFoldersAsync(string directory, string[] paths, CancellationToken ct)
        {
            var parsed = new List<InventoryFolder>();
            var changes = new Dictionary<string, InventoryHistoryChange>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in paths.Where(path => Under(path, directory))
                         .Select(path => Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar))
                         .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string profile = group.Key;
                string folderPath = Path.Combine(directory, profile);
                var folder = new DirectoryInfo(folderPath);
                if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    changes.Add(profile, new(null, false));
                    continue;
                }
                RequireInventoryDirectory(folderPath);
                if (!_sourceFolders.TryGetValue(profile, out var previous) || group.Any(parts => parts.Length == 1))
                {
                    changes.Add(profile, new(null, true));
                    parsed.Add(ReadInventoryFolder(folder, ct));
                    continue;
                }

                var files = previous.Files.ToDictionary(file => file.Record.Name, StringComparer.OrdinalIgnoreCase);
                bool archiveChanged = false;
                foreach (var parts in group)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = parts[1];
                    if (name.Equals(InventoryArchiveName, StringComparison.OrdinalIgnoreCase))
                    {
                        archiveChanged = true;
                        continue;
                    }
                    string path = Path.Combine(folderPath, name);
                    var file = ReadInventoryFile(profile, path);
                    if (file == null && File.Exists(path))
                    {
                        // A writer may still own an incomplete version. Retry just this file.
                        await Task.Delay(650, ct).ConfigureAwait(false);
                        file = ReadInventoryFile(profile, path);
                    }
                    if (file == null) files.Remove(name);
                    else files[name] = file;
                }
                var sorted = SortInventoryFiles(files.Values);
                var oldByTime = previous.Files.DistinctBy(file => file.Scan.ScannedAt)
                    .ToDictionary(file => file.Scan.ScannedAt);
                var candidates = sorted.DistinctBy(file => file.Scan.ScannedAt)
                    .Where(file => !oldByTime.TryGetValue(file.Scan.ScannedAt, out var old) || !ReferenceEquals(old, file))
                    .Select(file => file.Scan.ScannedAt.Ticks).ToHashSet();
                changes.Add(profile, new(candidates, archiveChanged));
                parsed.Add(previous with { Files = sorted });
            }
            return new(parsed.ToArray(), changes);
        }

        private bool ArmWatcher(CancellationToken ct)
        {
            string? scope = _scripts;
            while (scope != null && (SameInventoryRoot(scope, Root) || Under(scope, Root)) && !Directory.Exists(scope))
                scope = Path.GetDirectoryName(scope);
            if (scope != null && !SameInventoryRoot(scope, Root) && !Under(scope, Root)) scope = null;
            if (scope != null) RequireInventoryDirectory(scope);
            lock (_watcherGate)
            {
                ct.ThrowIfCancellationRequested();
                bool replace = Interlocked.Exchange(ref _replaceWatcher, 0) != 0;
                if (!replace && _watcher != null && scope != null && SameInventoryRoot(_watcher.Path, scope)) return false;
                _watcher?.Dispose();
                _watcher = null;
                if (scope == null) return true;

                var watch = new FileSystemWatcher(scope)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                try
                {
                    watch.Changed += (_, e) =>
                    {
                        if (Path.GetDirectoryName(e.FullPath) is { } parent && Under(parent, _target)) SignalPath(e.FullPath);
                    };
                    watch.Created += OnInventoryFileEvent;
                    watch.Deleted += OnInventoryFileEvent;
                    watch.Renamed += OnInventoryRename;
                    watch.Error += (_, _) =>
                    {
                        Interlocked.Exchange(ref _replaceWatcher, 1);
                        SignalFullScan();
                    };
                    watch.EnableRaisingEvents = true;
                    _watcher = watch;
                    return true;
                }
                catch
                {
                    watch.Dispose();
                    throw;
                }
            }
        }

        private static bool Under(string path, string root) => path.StartsWith(
            Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private void OnInventoryFileEvent(object sender, FileSystemEventArgs e) => SignalPath(e.FullPath);

        private void OnInventoryRename(object sender, RenamedEventArgs e)
        {
            SignalPath(e.OldFullPath);
            SignalPath(e.FullPath);
        }

        public void Dispose()
        {
            lock (_watcherGate)
            {
                if (_disposed) return;
                _disposed = true;
                try { _stop.Cancel(); } catch (ObjectDisposedException) { }
                _events.Writer.TryComplete();
                _watcher?.Dispose();
                _watcher = null;
            }
        }
    }
}
