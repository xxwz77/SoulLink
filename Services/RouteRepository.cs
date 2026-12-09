using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record RouteRepositoryVersion(long Number, string Sha256, long Size, DateTimeOffset PublishedAt);
internal sealed record RouteRepositoryItem(string Path, RouteRepositoryVersion[] Versions);
internal sealed record RouteRepositoryCatalog(string Revision, bool CanUpload, RouteRepositoryItem[] Routes,
    bool SupportsMergedUpload = false, bool SupportsPathBundles = false, bool SupportsRouteDeletion = false);
internal sealed record RouteRepositoryReference(string Path, string Sha256);
internal sealed record RouteRepositoryTarget(string Key, string Name, string DefaultPath, string CollectorRoot);
internal sealed record RouteRepositoryChoice(bool Include, long Installed, long BlockedThrough = 0, long? Requested = null);
internal sealed record RouteRepositorySelection(string Cloud, string Target, string Path, string? Collector,
    Dictionary<string, RouteRepositoryChoice> Choices, bool CollectorPending = false, bool? AutoUpdate = null,
    HashSet<string>? Folders = null, string? FolderRevision = null)
{
    internal bool Includes(string path)
    {
        if (Choices.TryGetValue(path, out var choice) && choice.Include) return true;
        if (Folders is not { Count: > 0 }) return false;
        for (int separator = path.LastIndexOf('/'); separator > 0; separator = path.LastIndexOf('/', separator - 1))
            if (Folders.Contains(path[..separator])) return true;
        return false;
    }

    internal bool Subscribed => Folders is { Count: > 0 } || Choices.Values.Any(choice => choice.Include);
    internal bool UpdatesAutomatically => AutoUpdate != false && Subscribed;
}
internal sealed record RouteRepositoryResult(int Updated, int Failed);

internal static partial class RouteRepository
{
    private const long MaxBundleBytes = 128L * 1024 * 1024;
    private const long MaxPackBytes = 512L * 1024 * 1024;
    private const int MaxRoutes = 100_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private static readonly object Sync = new();
    private static RouteRepositorySelection[]? _selections;
    private static RouteRepositoryCatalog? _catalog;
    private static RouteCloudSession? _catalogSession;
    private static string? _etag;
    private static string? _seenRevision;
    private static string? _seenCloud;
    private static bool? _seenPermission;
    private static IDisposable? _poll;
    private static CancellationTokenSource? _enabled;
    private static bool _queued;
    private static Task? _background;
    private static bool _pageActive;

    internal static event Action? Changed;

    internal static void SetEnabled(bool enabled)
    {
        lock (Sync)
        {
            if (enabled == (_enabled != null)) return;
            if (enabled)
            {
                _enabled = new();
                RemoteLink.Changed += OnAccountChanged;
                _poll = TickHub.RegisterBackground("路线仓库", 3600, RequestUpdate);
            }
            else
            {
                RemoteLink.Changed -= OnAccountChanged;
                _poll?.Dispose();
                _poll = null;
                _queued = false;
                _enabled?.Cancel();
                _enabled?.Dispose();
                _enabled = null;
                _seenCloud = _seenRevision = null;
                _seenPermission = null;
                ClearCatalog();
            }
        }
        if (enabled) RequestUpdate();
    }

    internal static void SetPageActive(bool active)
    {
        lock (Sync) _pageActive = active;
    }

    internal static void Notify(string cloud, string? revision, bool? canUpload)
    {
        lock (Sync)
        {
            if (_enabled == null || _seenCloud == cloud && _seenRevision == revision && _seenPermission == canUpload) return;
            _seenCloud = cloud;
            _seenRevision = revision;
            _seenPermission = canUpload;
        }
        Changed?.Invoke();
        if (revision != null) RequestUpdate();
    }

    internal static bool UploadVisible(RouteRepositoryCatalog? catalog)
    {
        var session = RemoteLink.GetRouteCloudSession();
        lock (Sync)
        {
            if (session == null || session.CanUpload == false ||
                (session.Key == _seenCloud && _seenPermission == false)) return false;
            return catalog?.CanUpload ?? session.CanUpload == true;
        }
    }

    private static void OnAccountChanged()
    {
        var session = RemoteLink.GetRouteCloudSession();
        bool reload;
        lock (Sync)
        {
            reload = _catalogSession?.Identity != session?.Identity;
            if (reload) ClearCatalog();
        }
        Changed?.Invoke();
        if (reload) RequestUpdate();
    }

    private static void ClearCatalog()
    {
        _catalogSession = null;
        _catalog = null;
        _etag = null;
    }

    private static void RequestUpdate()
    {
        lock (Sync)
        {
            if (_enabled == null) return;
            _queued = true;
            if (_background is { IsCompleted: false }) return;
            var lifetime = _enabled.Token;
            _background = Task.Run(() => RunQueuedUpdatesAsync(lifetime));
        }
    }

    private static async Task RunQueuedUpdatesAsync(CancellationToken lifetime)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                lock (Sync)
                {
                    if (!_queued) return;
                    _queued = false;
                }
                try
                {
                    var session = RemoteLink.GetRouteCloudSession();
                    if (session == null) continue;
                    bool observePage;
                    lock (Sync) observePage = _pageActive;
                    if (!observePage && ForCloud(session.Key).All(selection => !selection.UpdatesAutomatically)) continue;
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.Lifetime);
                    await Operations.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        var catalog = await LoadCatalogAsync(session, linked.Token).ConfigureAwait(false);
                        await ApplyAsync(session, catalog, null, linked.Token, automatic: true).ConfigureAwait(false);
                    }
                    finally { Operations.Release(); }
                    Changed?.Invoke();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (error is IOException or InvalidOperationException or HttpRequestException or
                    JsonException or UnauthorizedAccessException)
                {
                    ApplicationLog.Write("route-repository", "自动更新未完成：" + error.Message);
                }
            }
        }
        finally
        {
            bool retry;
            lock (Sync)
            {
                _background = null;
                retry = _enabled != null && _queued;
            }
            if (retry) RequestUpdate();
        }
    }

    internal static Task<RouteRepositoryCatalog> RefreshAsync(CancellationToken cancellationToken)
        => RunAsync((session, ct) => LoadCatalogAsync(session, ct), cancellationToken);

    internal static RouteRepositoryCatalog? CurrentCatalog()
    {
        var session = RemoteLink.GetRouteCloudSession();
        lock (Sync) return _catalogSession?.Identity == session?.Identity ? _catalog : null;
    }

    internal static RouteRepositorySelection? Selection(string target)
    {
        string? key = RemoteLink.GetRouteCloudSession()?.Key;
        return key == null ? null : ForCloud(key).FirstOrDefault(selection => selection.Target == target);
    }

    internal static IReadOnlyList<RouteRepositoryTarget> SessionTargets()
    {
        var config = App.Config;
        var targets = new List<RouteRepositoryTarget>();
        foreach (var account in AccountScope.Accounts(config))
        {
            if (AccountScope.IsLanAgentPaired(account)) continue;
            var matching = config.Settings.BgiPaths?.FirstOrDefault(pair =>
                string.Equals(pair.Key, account.UserName, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(matching)) continue;
            string? root = Path.GetDirectoryName(BgiPathResolver.Normalize(matching));
            if (root == null) continue;
            string path = Path.Combine(root, "User", "AutoPathing");
            targets.Add(new(account.Id, account.Caption, path, path));
        }
        return targets;
    }

    private static bool IsLegacyTarget(string key) => key.StartsWith("path:", StringComparison.Ordinal);

    internal static RouteRepositorySelection? LegacySelection(string path)
    {
        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path)) return null;
        string? cloud = RemoteLink.GetRouteCloudSession()?.Key;
        try
        {
            path = Path.GetFullPath(path);
            return cloud == null ? null : ForCloud(cloud).FirstOrDefault(selection =>
                IsLegacyTarget(selection.Target) && selection.Subscribed && SameLocation(selection.Path, path));
        }
        catch (ArgumentException) { return null; }
    }

    private static IReadOnlyList<RouteRepositoryTarget> Targets()
    {
        var targets = SessionTargets().ToList();
        var defaults = targets.Select(target => target.DefaultPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var previous in App.Config.Settings.RouteUpdate.Targets ?? [])
        {
            string path = previous.Path.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || !defaults.Add(path)) continue;
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            targets.Add(new("path:" + Path.GetFullPath(path).ToUpperInvariant(), name.Length == 0 ? path : name, path, path));
        }
        return targets;
    }

    internal static bool ManagesTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim().Trim('"'))) return false;
        try
        {
            path = Path.GetFullPath(path.Trim().Trim('"'));
            lock (Sync) return LoadSelections().Any(selection => selection.Subscribed && LocationsOverlap(selection.Path, path));
        }
        catch (ArgumentException) { return false; }
    }

    private static HashSet<string> ScheduledTargets(RouteCloudSession session, IEnumerable<string> paths)
    {
        var roots = paths.Select(path => path.Trim().Trim('"')).Where(Path.IsPathFullyQualified).Select(Path.GetFullPath).ToArray();
        return ForCloud(session.Key).Where(selection => selection.UpdatesAutomatically &&
            roots.Any(root => LocationsOverlap(selection.Path, root))).Select(selection => selection.Target)
            .ToHashSet(StringComparer.Ordinal);
    }

    internal static bool HasScheduledTargets(IEnumerable<string> paths) =>
        RemoteLink.GetRouteCloudSession() is { } session && ScheduledTargets(session, paths).Count > 0;

    internal static Task<RouteRepositoryResult> RunScheduledAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
        => RunAsync(async (session, ct) =>
        {
            var targets = ScheduledTargets(session, paths);
            if (targets.Count == 0) return new(0, 0);
            var catalog = await LoadCatalogAsync(session, ct).ConfigureAwait(false);
            return await ApplyAsync(session, catalog, null, ct, scheduledTargets: targets, automatic: true).ConfigureAwait(false);
        }, cancellationToken);

    internal static Task<RouteRepositoryResult> SaveAsync(string target, string path, string? collector, bool autoUpdate,
        HashSet<string> folders, IReadOnlyDictionary<string, bool> fileChanges, CancellationToken cancellationToken,
        bool apply = true)
        => RunAsync(async (session, ct) =>
        {
            var targetModel = SessionTargets().FirstOrDefault(item => item.Key == target)
                ?? throw new InvalidOperationException("找不到所选会话。");
            path = NormalizeRoot(path);
            if (folders.Count > MaxRoutes || folders.Any(folder => string.IsNullOrEmpty(folder) || !SafeRelativePath(folder + "/.json")))
                throw new InvalidDataException("订阅的文件夹路径无效。");
            if (!string.IsNullOrEmpty(collector))
                CollectCdRouteSync.Resolve(targetModel.CollectorRoot, ct, collector);
            var settings = ForCloud(session.Key);
            var legacy = settings.Where(selection => IsLegacyTarget(selection.Target) && SameLocation(selection.Path, path))
                .Select(selection => selection.Target).ToHashSet(StringComparer.Ordinal);
            var current = settings.FirstOrDefault(selection => selection.Target == target);
            if (current == null || !SameLocation(current.Path, path))
                current = settings.FirstOrDefault(selection => legacy.Contains(selection.Target)) ?? current;
            bool sameRoot = current != null && SameLocation(current.Path, path);
            var choices = current == null
                ? new Dictionary<string, RouteRepositoryChoice>(StringComparer.OrdinalIgnoreCase)
                : new(current.Choices, StringComparer.OrdinalIgnoreCase);
            if (!sameRoot)
                foreach (var (route, choice) in choices.ToArray())
                {
                    if (choice.Include) choices[route] = new(true, 0);
                    else choices.Remove(route);
                }
            foreach (var (route, include) in fileChanges)
            {
                if (choices.TryGetValue(route, out var old)) choices[route] = old with { Include = include };
                else if (include) choices[route] = new(true, 0);
            }
            var next = new RouteRepositorySelection(session.Key, target, path, collector, choices,
                collector != null && sameRoot && current?.Target == target && current.Collector == collector && current.CollectorPending,
                autoUpdate, folders, sameRoot && current?.Folders?.SetEquals(folders) == true ? current.FolderRevision : null);
            if (next.Subscribed && settings.Any(selection => selection.Target != target && !legacy.Contains(selection.Target) &&
                    selection.Subscribed && LocationsOverlap(selection.Path, path)))
                throw new InvalidOperationException("此目录已被另一会话订阅，请为会话选择独立的路线目录。");
            Store(next, legacy);
            if (!apply) return new(0, 0);
            var catalog = await LoadCatalogAsync(session, ct).ConfigureAwait(false);
            return await ApplyAsync(session, catalog, target, ct).ConfigureAwait(false);
        }, cancellationToken);

    internal static Task<RouteRepositoryResult> RollbackAsync(string target, string path, long number,
        CancellationToken cancellationToken) => RunAsync(async (session, ct) =>
    {
        var catalog = await LoadCatalogAsync(session, ct).ConfigureAwait(false);
        var route = catalog.Routes.FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        var selection = ForCloud(session.Key).FirstOrDefault(item => item.Target == target);
        if (route == null || selection == null || !selection.Includes(path)
            || route.Versions.Length == 0 || route.Versions[0].Number <= number
            || route.Versions.All(version => version.Number != number))
            throw new InvalidOperationException("请先订阅路线，并选择可用的历史版本。");
        var choices = new Dictionary<string, RouteRepositoryChoice>(selection.Choices, StringComparer.OrdinalIgnoreCase);
        var previous = choices.GetValueOrDefault(path) ?? new(false, 0);
        choices[path] = previous with { Requested = number, BlockedThrough = route.Versions[0].Number };
        Store(selection with { Choices = choices });
        return await ApplyAsync(session, catalog, target, ct, route.Path).ConfigureAwait(false);
    }, cancellationToken);

    internal static Task<(bool Ok, string Message)> PublishAsync(string path, CancellationToken cancellationToken)
        => RunAsync(async (session, ct) =>
        {
            var catalog = await LoadCatalogAsync(session, ct).ConfigureAwait(false);
            if (!catalog.CanUpload) throw new InvalidOperationException("此账号没有路线上传权限。");
            if (!catalog.SupportsMergedUpload) throw new InvalidOperationException("当前服务器尚未开放路线包合并上传。");
            string? temporary = null;
            try
            {
                if (Directory.Exists(path))
                {
                    temporary = Path.Combine(Path.GetTempPath(), $"soullink-routes-{Guid.NewGuid():N}.zip");
                    await Task.Run(() => PackFolder(path, temporary, ct), ct).ConfigureAwait(false);
                    path = temporary;
                }
                if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请选择路线 ZIP 或文件夹。");
                using var zip = File.OpenRead(path);
                if (zip.Length == 0)
                    throw new InvalidDataException("所选 ZIP 是空文件，请重新压缩路线。");
                if (zip.Length > MaxPackBytes)
                    throw new InvalidDataException("本地路线 ZIP 不能超过 512 MiB。");
                using var body = new StreamContent(zip);
                body.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                using var response = await RemoteLink.OpenRouteRepositoryAsync(session, "/package", HttpMethod.Post, body,
                    null, timeout.Token).ConfigureAwait(false);
                try { await LoadCatalogAsync(session, ct).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidOperationException ||
                    error is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    return (true, "路线包已发布，暂时无法刷新自由路线。");
                }
                return (true, "路线包已合并发布。");
            }
            finally { if (temporary != null) TryDelete(temporary); }
        }, cancellationToken);

    internal static Task<bool> DeleteAsync(IReadOnlyCollection<RouteRepositoryReference> routes, CancellationToken cancellationToken)
        => RunAsync(async (session, ct) =>
        {
            var catalog = await LoadCatalogAsync(session, ct).ConfigureAwait(false);
            if (!catalog.SupportsRouteDeletion || !catalog.CanUpload)
                throw new InvalidOperationException("当前账号或服务器不支持删除仓库路线。");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { routes }, Json);
            if (routes.Count is 0 or > 512 || payload.Length > 64 * 1024)
                throw new InvalidOperationException("所选路线过多，请分批删除。");
            using var body = new ByteArrayContent(payload);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var response = await RemoteLink.OpenRouteRepositoryAsync(session, "/delete", HttpMethod.Post, body,
                null, timeout.Token).ConfigureAwait(false);
            try
            {
                await LoadCatalogAsync(session, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidOperationException ||
                error is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return false;
            }
        }, cancellationToken);

    private static async Task<T> RunAsync<T>(Func<RouteCloudSession, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var session = RemoteLink.GetRouteCloudSession() ?? throw new InvalidOperationException("请先登录 SoulLink。");
        CancellationToken lifetime;
        lock (Sync) lifetime = _enabled?.Token ?? throw new InvalidOperationException("路线仓库尚未就绪。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime, lifetime);
        await Operations.WaitAsync(linked.Token).ConfigureAwait(false);
        try { return await operation(session, linked.Token).ConfigureAwait(false); }
        finally
        {
            Operations.Release();
            Changed?.Invoke();
        }
    }

    private static async Task<RouteRepositoryCatalog> LoadCatalogAsync(RouteCloudSession session, CancellationToken ct)
    {
        string? etag;
        lock (Sync) etag = _catalogSession?.Identity == session.Identity ? _etag : null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await RemoteLink.OpenRouteRepositoryAsync(session, "", HttpMethod.Get, null, etag,
            timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified && CurrentCatalog() is { } cached) return cached;
        var catalog = await response.Content.ReadFromJsonAsync<RouteRepositoryCatalog>(Json, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("路线仓库目录无效。");
        if (catalog.Routes is not { Length: <= MaxRoutes } || catalog.Routes
            .Any(route => route == null || !SafeRelativePath(route.Path) || route.Versions is not { Length: > 0 } ||
                route.Versions.Any(version => version == null || version.Number <= 0 || !ValidHash(version.Sha256)
                    || version.Size is <= 0 or > 16 * 1024 * 1024) ||
                route.Versions.Zip(route.Versions.Skip(1)).Any(pair => pair.First.Number <= pair.Second.Number)) ||
            catalog.Routes.Select(route => route.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Routes.Length)
            throw new InvalidDataException("路线仓库目录包含无效路线。");
        ct.ThrowIfCancellationRequested();
        lock (Sync)
        {
            _catalogSession = session;
            _catalog = catalog;
            _etag = response.Headers.ETag?.Tag;
        }
        return catalog;
    }

    private static RouteRepositorySelection[] ForCloud(string key)
    {
        lock (Sync) return LoadSelections().Where(selection => selection.Cloud == key).ToArray();
    }

    private static RouteRepositorySelection[] LoadSelections()
    {
        if (_selections != null) return _selections;
        string file = SettingsFile;
        if (!File.Exists(file)) return _selections = [];
        using var stream = File.OpenRead(file);
        var saved = JsonSerializer.Deserialize<RouteRepositorySelection[]>(stream, Json) ?? [];
        return _selections = saved.Select(selection => selection with
        {
            Choices = new(selection.Choices, StringComparer.OrdinalIgnoreCase),
            Folders = selection.Folders == null ? null : new(selection.Folders, StringComparer.OrdinalIgnoreCase)
        }).ToArray();
    }

    private static string SettingsFile => Path.Combine(AppIdentity.DataDir, "route-repository.json");

    private static void Store(RouteRepositorySelection selection, IReadOnlySet<string>? replaced = null)
    {
        lock (Sync)
        {
            RouteRepositorySelection[] next = [.. LoadSelections().Where(old => old.Cloud != selection.Cloud ||
                (old.Target != selection.Target && replaced?.Contains(old.Target) != true)), selection];
            string path = SettingsFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next, Json);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                _selections = next;
            }
            finally { TryDelete(temporary); }
        }
    }
}
