using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RouteRepository
{
    private const int MaxBatchFiles = 256;
    private const long MaxExpandedPackBytes = 4L * 1024 * 1024 * 1024;

    private sealed record Work(RouteRepositorySelection Selection, string Path, RouteRepositoryVersion Version);
    private sealed record BundleItem(string Entry, RouteRepositoryVersion Version)
    {
        internal string StagingName => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Entry))) + "-" + Version.Sha256;
    }

    internal static RouteRepositoryVersion? DesiredVersion(RouteRepositoryChoice choice, RouteRepositoryVersion[] versions)
    {
        var latest = versions[0];
        if (latest.Number > choice.BlockedThrough)
            return latest.Number > choice.Installed ? latest : null;
        return choice.Requested is { } requested ? versions.FirstOrDefault(version => version.Number == requested) : null;
    }

    private static async Task<RouteRepositoryResult> ApplyAsync(RouteCloudSession session, RouteRepositoryCatalog catalog,
        string? targetKey, CancellationToken ct, string? singleRoute = null, IReadOnlySet<string>? scheduledTargets = null,
        bool automatic = false)
    {
        var selections = ForCloud(session.Key).Where(selection => (automatic ? selection.UpdatesAutomatically : selection.Subscribed) &&
            (targetKey == null || selection.Target == targetKey) &&
            (scheduledTargets == null || scheduledTargets.Contains(selection.Target))).ToArray();
        if (selections.Length == 0) return new(0, 0);
        var targets = Targets().ToDictionary(target => target.Key, StringComparer.Ordinal);
        var plans = new List<Work>();
        var collectors = new Dictionary<string, CollectCdRouteSync>(StringComparer.Ordinal);
        Dictionary<string, string> touched = new(StringComparer.Ordinal);
        var needsFolderSync = new HashSet<string>(StringComparer.Ordinal);
        var failedTargets = new HashSet<string>(StringComparer.Ordinal);
        int updated = 0;
        int failed = 0;
        string? backup = null;
        foreach (var selection in selections)
        {
            if (!targets.TryGetValue(selection.Target, out var target)) continue;
            var work = new List<Work>();
            bool syncFolders = singleRoute == null && selection.Folders is { Count: > 0 } &&
                (targetKey != null || selection.FolderRevision != catalog.Revision);
            foreach (var route in catalog.Routes)
            {
                if (!selection.Includes(route.Path) ||
                    (singleRoute != null && !string.Equals(singleRoute, route.Path, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var choice = selection.Choices.GetValueOrDefault(route.Path) ?? new(true, 0);
                var version = DesiredVersion(choice, route.Versions);
                if (version == null && syncFolders && !choice.Requested.HasValue &&
                    !File.Exists(Path.Combine(selection.Path, route.Path)))
                    version = route.Versions.FirstOrDefault(candidate => candidate.Number == choice.Installed);
                if (version != null)
                    work.Add(new(selection, route.Path, version));
                else if (choice.Requested.HasValue)
                {
                    failedTargets.Add(target.Key);
                    failed++;
                    ApplicationLog.Write("route-repository", "所选路线历史版本已不可用。", target.Name);
                }
            }
            if (work.Count == 0 && !selection.CollectorPending && !syncFolders) continue;
            try
            {
                NormalizeRoot(selection.Path);
                if (selection.Collector is { Length: > 0 } collector)
                    collectors[target.Key] = CollectCdRouteSync.Resolve(target.CollectorRoot, ct, collector);
                plans.AddRange(work);
                if (syncFolders) needsFolderSync.Add(target.Key);
            }
            catch (Exception error) when (IsFileError(error))
            {
                failed += Math.Max(1, work.Count);
                ApplicationLog.Write("route-repository", error.Message, target.Name);
            }
        }
        if (plans.Count == 0 && collectors.Count == 0 && needsFolderSync.Count == 0) return new(0, failed);

        bool preservePaths = catalog.SupportsPathBundles;
        var operations = plans.ToLookup(work => new BundleItem(preservePaths ? work.Path : work.Version.Sha256, work.Version));
        var choices = plans.Select(work => work.Selection).DistinctBy(selection => selection.Target)
            .ToDictionary(selection => selection.Target, selection =>
                new Dictionary<string, RouteRepositoryChoice>(selection.Choices, StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        var folder = Path.Combine(Path.GetTempPath(), $"soullink-route-bundle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var batch in Batches(operations.Select(group => group.Key)))
            {
                ct.ThrowIfCancellationRequested();
                try { await DownloadBundleAsync(session, batch, folder, preservePaths, ct).ConfigureAwait(false); }
                catch (Exception error) when (IsFileError(error) || error is HttpRequestException)
                {
                    failed += batch.Sum(item => operations[item].Count());
                    foreach (var item in batch)
                        foreach (var work in operations[item]) failedTargets.Add(work.Selection.Target);
                    ApplicationLog.Write("route-repository", "下载路线失败：" + error.Message);
                    ResetBatchFiles(folder, batch);
                    continue;
                }
                await DesktopUpdateGate.Instance.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var changed = new Dictionary<string, RouteRepositorySelection>(StringComparer.Ordinal);
                    foreach (var item in batch)
                        foreach (var operation in operations[item])
                        {
                            ct.ThrowIfCancellationRequested();
                            var selection = operation.Selection;
                            string targetName = targets[selection.Target].Name;
                            try
                            {
                                InstallFile(selection, operation.Path, item.Version, Path.Combine(folder, item.StagingName), ref backup);
                                var state = choices[selection.Target];
                                var prior = state.GetValueOrDefault(operation.Path) ?? new(false, 0);
                                state[operation.Path] = prior with
                                {
                                    Installed = operation.Version.Number,
                                    BlockedThrough = operation.Version.Number > prior.BlockedThrough ? 0 : prior.BlockedThrough,
                                    Requested = null
                                };
                                changed[selection.Target] = selection;
                                touched[selection.Target] = targetName;
                                updated++;
                            }
                            catch (Exception error) when (IsFileError(error))
                            {
                                failed++;
                                failedTargets.Add(selection.Target);
                                ApplicationLog.Write("route-repository", $"{operation.Path} 安装失败：{error.Message}", targetName);
                            }
                        }
                    foreach (var (target, selection) in changed)
                        Store(selection with
                        {
                            Choices = new(choices[target], StringComparer.OrdinalIgnoreCase),
                            CollectorPending = collectors.ContainsKey(target)
                        });
                }
                finally { DesktopUpdateGate.Instance.Release(); }
                ResetBatchFiles(folder, batch);
            }

            foreach (var selection in ForCloud(session.Key).Where(selection =>
                         needsFolderSync.Contains(selection.Target) && !failedTargets.Contains(selection.Target)))
            {
                await DesktopUpdateGate.Instance.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    int removed = CleanSubscribedFolders(selection, catalog.Routes, ref backup, ct);
                    Store(selection with
                    {
                        FolderRevision = catalog.Revision,
                        CollectorPending = selection.CollectorPending || (removed > 0 && collectors.ContainsKey(selection.Target))
                    });
                    if (removed > 0)
                        ApplicationLog.Write("route-repository", $"已清理订阅文件夹中 {removed} 个旧文件。", targets[selection.Target].Name);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    failed++;
                    ApplicationLog.Write("route-repository", "清理订阅文件夹失败：" + error.Message, targets[selection.Target].Name);
                }
                finally { DesktopUpdateGate.Instance.Release(); }
            }

            foreach (var (key, collector) in collectors)
                if (ForCloud(session.Key).FirstOrDefault(selection => selection.Target == key) is { CollectorPending: true } state)
                {
                    await DesktopUpdateGate.Instance.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await collector.RunAsync(ct).ConfigureAwait(false);
                        Store(state with { CollectorPending = false });
                    }
                    catch (Exception error) when (IsFileError(error))
                    {
                        failed++;
                        ApplicationLog.Write("route-repository", "采集 JS 路径组重建失败：" + error.Message, targets[key].Name);
                    }
                    finally { DesktopUpdateGate.Instance.Release(); }
                }
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(folder)) TryDelete(file);
            try { Directory.Delete(folder); } catch (IOException) { }
        }
        foreach (var name in touched.Values) ApplicationLog.Write("route-repository", "路线订阅同步完成。", name);
        return new(updated, failed);
    }

    private static IEnumerable<List<BundleItem>> Batches(IEnumerable<BundleItem> items)
    {
        var batch = new List<BundleItem>();
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        int requestBytes = 0;
        foreach (var item in items)
        {
            int entryBytes = Encoding.UTF8.GetByteCount(item.Entry) * 3 + 96;
            if (batch.Count >= MaxBatchFiles || size + item.Version.Size > MaxBundleBytes ||
                requestBytes + entryBytes > 60 * 1024 || entries.Contains(item.Entry))
            {
                yield return batch;
                batch = [];
                entries.Clear();
                size = 0;
                requestBytes = 0;
            }
            entries.Add(item.Entry);
            batch.Add(item);
            size += item.Version.Size;
            requestBytes += entryBytes;
        }
        if (batch.Count > 0) yield return batch;
    }

    private static async Task DownloadBundleAsync(RouteCloudSession session, List<BundleItem> items,
        string folder, bool preservePaths, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        using var body = preservePaths
            ? JsonContent.Create(new { routes = items.Select(item => new RouteRepositoryReference(item.Entry, item.Version.Sha256)).ToArray() }, options: Json)
            : JsonContent.Create(new { hashes = items.Select(item => item.Version.Sha256).ToArray() });
        using var response = await RemoteLink.OpenRouteRepositoryAsync(session, "/bundle", HttpMethod.Post, body, null,
            timeout.Token).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        string temp = Path.Combine(folder, "bundle.zip");
        try
        {
            await using var zip = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await CopyBoundedAsync(source, zip, items.Sum(item => item.Version.Size) + 1024 * 1024, timeout.Token).ConfigureAwait(false);
            zip.Position = 0;
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count != items.Count) throw new InvalidDataException("路线下载内容与请求不符。");
            var expected = items.ToDictionary(item => item.Entry, StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (!expected.Remove(entry.FullName, out var item) || entry.Length != item.Version.Size)
                    throw new InvalidDataException("路线下载内容与目录不符。");
                var version = item.Version;
                string file = Path.Combine(folder, item.StagingName);
                await using var input = entry.Open();
                await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                    FileOptions.Asynchronous);
                await CopyBoundedAsync(input, output, version.Size, timeout.Token).ConfigureAwait(false);
                output.Position = 0;
                if (output.Length != version.Size || Convert.ToHexStringLower(
                        await SHA256.HashDataAsync(output, timeout.Token).ConfigureAwait(false)) != version.Sha256)
                    throw new InvalidDataException("路线文件校验失败。");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("下载路线超时。");
        }
        finally { TryDelete(temp); }
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long limit, CancellationToken ct)
    {
        byte[] bytes = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            while ((count = await source.ReadAsync(bytes.AsMemory(), ct).ConfigureAwait(false)) != 0)
            {
                limit -= count;
                if (limit < 0) throw new InvalidDataException("路线文件超出允许的大小。");
                await destination.WriteAsync(bytes.AsMemory(0, count), ct).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static void ResetBatchFiles(string folder, IEnumerable<BundleItem> batch)
    {
        foreach (var item in batch) TryDelete(Path.Combine(folder, item.StagingName));
    }

    private static void InstallFile(RouteRepositorySelection selection, string path, RouteRepositoryVersion version,
        string verifiedFile, ref string? backup)
    {
        string root = NormalizeRoot(selection.Path);
        if (!SafeRelativePath(path)) throw new InvalidDataException("路线相对路径无效。");
        string[] segments = path.Split('/');
        string targetDirectory = root;
        foreach (string segment in segments.Take(segments.Length - 1))
        {
            targetDirectory = Path.Combine(targetDirectory, segment);
            Directory.CreateDirectory(targetDirectory);
            RejectLink(targetDirectory);
        }
        string target = Path.Combine(targetDirectory, segments[^1]);
        if (File.Exists(target))
        {
            RejectLink(target);
            using (var current = File.OpenRead(target))
                if (current.Length == version.Size && Convert.ToHexStringLower(SHA256.HashData(current)) == version.Sha256) return;
            if (App.Config.Settings.RouteUpdate.BackupBeforeReplace)
            {
                backup ??= Path.Combine(RouteUpdater.BackupRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_repository_{Guid.NewGuid():N}");
                string safeTargetKey = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(selection.Target)))[..16];
                string oldFile = Path.Combine(backup, safeTargetKey, Path.Combine(segments));
                Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
                File.Copy(target, oldFile);
            }
        }
        string pending = Path.Combine(targetDirectory, $"soullink-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(verifiedFile, pending);
            if (Path.Exists(target)) RejectLink(target);
            File.Move(pending, target, overwrite: true);
        }
        finally { TryDelete(pending); }
    }

    private static int CleanSubscribedFolders(RouteRepositorySelection selection, RouteRepositoryItem[] routes,
        ref string? backup, CancellationToken ct)
    {
        string root = NormalizeRoot(selection.Path);
        var expected = selection.Folders!.ToDictionary(folder => folder,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var route in routes)
            for (int i = route.Path.LastIndexOf('/'); i > 0; i = route.Path.LastIndexOf('/', i - 1))
                if (expected.TryGetValue(route.Path[..i], out var folderFiles))
                    folderFiles.Add(Path.GetFullPath(Path.Combine(root, route.Path)));

        int removed = 0;
        foreach (var (folder, files) in expected)
        {
            // A folder absent from this catalog has no verified replacement.
            if (files.Count == 0) continue;
            if (!SafeRelativePath(folder + "/.json")) throw new InvalidDataException("订阅文件夹路径无效。");
            string destination = NormalizeRoot(Path.Combine(root, folder));
            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(file)) throw new IOException("订阅文件夹仍有路线未写入，无法清理旧文件。");
                NormalizeRoot(Path.GetDirectoryName(file)!);
                RejectLink(file);
            }

            var pending = new Stack<string>();
            var obsolete = new List<string>();
            pending.Push(destination);
            while (pending.TryPop(out var directory))
            {
                ct.ThrowIfCancellationRequested();
                RejectLink(directory);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    RejectLink(entry.FullName);
                    if (entry is DirectoryInfo child) pending.Push(child.FullName);
                    else if (!files.Contains(entry.FullName)) obsolete.Add(entry.FullName);
                }
            }

            foreach (string file in obsolete)
            {
                ct.ThrowIfCancellationRequested();
                NormalizeRoot(Path.GetDirectoryName(file)!);
                RejectLink(file);
                if (App.Config.Settings.RouteUpdate.BackupBeforeReplace)
                {
                    backup ??= Path.Combine(RouteUpdater.BackupRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_repository_{Guid.NewGuid():N}");
                    string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(selection.Target)))[..16];
                    string saved = Path.Combine(backup, key, Path.GetRelativePath(root, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    if (!File.Exists(saved)) File.Copy(file, saved);
                }
                File.Delete(file);
                removed++;
            }
        }
        return removed;
    }

    private static void PackFolder(string path, string zip, CancellationToken ct)
    {
        string root = NormalizeRoot(path);
        string name = Path.GetFileName(root);
        string prefix = string.Equals(name, "AutoPathing", StringComparison.OrdinalIgnoreCase) ? "" : name + "/";
        var pending = new Stack<string>();
        pending.Push(root);
        int entries = 0, routes = 0;
        long expanded = 0;
        using var file = new FileStream(zip, FileMode.CreateNew);
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            while (pending.TryPop(out string? directory))
            {
                RejectLink(directory);
                foreach (string child in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++entries > MaxRoutes) throw new InvalidDataException("路线文件夹包含的条目过多。");
                    RejectLink(child);
                    if (Directory.Exists(child))
                    {
                        pending.Push(child);
                        continue;
                    }
                    if (!string.Equals(Path.GetExtension(child), ".json", StringComparison.OrdinalIgnoreCase)) continue;
                    string route = prefix + Path.GetRelativePath(root, child).Replace('\\', '/');
                    if (!SafeRelativePath(route)) throw new InvalidDataException("路线名称无法用于仓库：" + route);
                    using var source = File.OpenRead(child);
                    if (source.Length is <= 0 or > 16L * 1024 * 1024)
                        throw new InvalidDataException("单条 JSON 路线须非空且不能超过 16 MiB：" + route);
                    routes++;
                    expanded += source.Length;
                    if (expanded > MaxExpandedPackBytes) throw new InvalidDataException("路线文件夹不能超过 4 GiB。");
                    using var destination = archive.CreateEntry(route, CompressionLevel.Fastest).Open();
                    CopyBoundedAsync(source, destination, 16L * 1024 * 1024, ct).GetAwaiter().GetResult();
                    if (file.Length > MaxPackBytes) throw new InvalidDataException("压缩后的路线包不能超过 512 MiB。");
                }
            }
        }
        if (routes == 0) throw new InvalidDataException("所选文件夹没有可上传的 JSON 路线。");
        if (file.Length > MaxPackBytes) throw new InvalidDataException("压缩后的路线包不能超过 512 MiB。");
    }

    private static string NormalizeRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path.Trim().Trim('"'))) throw new InvalidOperationException("请选择有效的路线目录。");
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));
        for (DirectoryInfo? folder = new(normalized); folder != null; folder = folder.Parent) RejectLink(folder.FullName);
        if (!Directory.Exists(normalized)) throw new DirectoryNotFoundException("所选路线目录不存在。");
        return normalized;
    }

    private static bool SameLocation(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private static bool LocationsOverlap(string left, string right) => SameLocation(left, right) ||
        left.StartsWith(Path.TrimEndingDirectorySeparator(right) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(Path.TrimEndingDirectorySeparator(left) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool SafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 420 || !path.IsNormalized() ||
            !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length is 0 or > 180 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Any(c => char.IsControl(c) || "<>:\"|?*\\".Contains(c))) return false;
            string name = segment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                name.Length == 4 && (name.StartsWith("COM") || name.StartsWith("LPT")) && "0123456789¹²³".Contains(name[^1]))
                return false;
        }
        return true;
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsFileError(Exception error) => error is IOException or InvalidOperationException or
        UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception;

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("路线目录和压缩文件不能包含文件链接。");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("route-repository", "未能清理路线仓库的临时文件。");
        }
    }
}
