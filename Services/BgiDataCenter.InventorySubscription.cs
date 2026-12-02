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
        private readonly string _target;
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _watcherGate = new();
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
            _target = InventoryDirectory(root);
            _ = Task.Run(() => RunAsync(_stop.Token));
            Signal();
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
                    Signal();
        }

        internal void ClearSnapshot(string profile, long clearedThrough)
        {
            // Capture and clear both publish under InventoryHistoryGate.
            _snapshot = _snapshot.Select(folder => folder.Profile.Id == profile
                ? folder with { Files = [], Records = [], ClearedThrough = clearedThrough } : folder).ToArray();
        }

        private void Signal() => _events.Writer.TryWrite(0);

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (byte signal in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    while (_events.Reader.TryRead(out _)) { }
                    try
                    {
                        RequireCurrentInventoryRoot(_account, Root);
                        ArmWatcher(ct);
                        var folders = DiscoverInventory(Root, ct);
                        if (!folders.Any(folder => folder.Files.Length > 0) &&
                            _snapshot.Any(folder => folder.Files.Length > 0) && Directory.Exists(_target))
                        {
                            // Writers can still hold the file on the first notification.
                            await Task.Delay(650, ct).ConfigureAwait(false);
                            folders = DiscoverInventory(Root, ct);
                        }
                        lock (InventoryHistoryGate)
                        {
                            RequireCurrentInventoryRoot(_account, Root);
                            folders = CaptureInventoryHistory(_account, Root, folders, ct);
                            ct.ThrowIfCancellationRequested();
                            _snapshot = folders;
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

        private void ArmWatcher(CancellationToken ct)
        {
            string? scope = Path.GetDirectoryName(Path.GetDirectoryName(_target)); // User/JsScript
            while (scope != null && (SameInventoryRoot(scope, Root) || Under(scope, Root)) && !Directory.Exists(scope))
                scope = Path.GetDirectoryName(scope);
            if (scope != null && !SameInventoryRoot(scope, Root) && !Under(scope, Root)) scope = null;
            if (scope != null) RequireInventoryDirectory(scope);
            lock (_watcherGate)
            {
                ct.ThrowIfCancellationRequested();
                bool replace = Interlocked.Exchange(ref _replaceWatcher, 0) != 0;
                if (!replace && _watcher != null && scope != null && SameInventoryRoot(_watcher.Path, scope)) return;
                _watcher?.Dispose();
                _watcher = null;
                if (scope == null) return;

                var watch = new FileSystemWatcher(scope)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                try
                {
                    watch.Changed += OnInventoryFileEvent;
                    watch.Created += OnInventoryFileEvent;
                    watch.Deleted += OnInventoryFileEvent;
                    watch.Renamed += OnInventoryRename;
                    watch.Error += (_, _) =>
                    {
                        Interlocked.Exchange(ref _replaceWatcher, 1);
                        Signal();
                    };
                    watch.EnableRaisingEvents = true;
                    _watcher = watch;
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

        private bool Relevant(string path) => SameInventoryRoot(path, _target) || Under(path, _target) || Under(_target, path);

        private void OnInventoryFileEvent(object sender, FileSystemEventArgs e)
        {
            if (Relevant(e.FullPath)) Signal();
        }

        private void OnInventoryRename(object sender, RenamedEventArgs e)
        {
            if (Relevant(e.FullPath) || Relevant(e.OldFullPath)) Signal();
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
