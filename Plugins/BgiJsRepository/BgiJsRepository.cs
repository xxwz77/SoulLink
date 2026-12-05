using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record BgiJsCatalog(bool CanUpload, BgiJsScript[] Scripts);
internal sealed record BgiJsScript(string Id, string Name, string Description, string Author,
    BgiJsVersion[] Versions, bool CanPublish = false, string[]? Authors = null)
{
    public string UploaderLabel => $"上传者 · {Author}";
}
internal sealed record BgiJsVersion(string Version, string Sha256, long Size, DateTimeOffset PublishedAt);
internal sealed record BgiJsTarget(string Id, string Name);
internal sealed record BgiJsSubscription(string TargetId, string Version, string? BlockedThrough, bool Enabled = true);
internal sealed record BgiJsInstallResult(string TargetId, bool Success, string Message);

internal static class BgiJsRepository
{
    private sealed record Target(string Id, string Name, string Directory);
    private sealed record Subscription(string ScriptId, string TargetId, string Directory, string Version,
        string? BlockedThrough, bool Enabled = true);
    private sealed record AccountNotice(object Account, string Revision, bool CanUpload);
    private const int MaxCatalogBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim Operations = new(1);
    private static readonly ConcurrentDictionary<string, Subscription[]> States = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static CancellationTokenSource? _lifetime;
    private static IDisposable? _tick;
    private static AccountNotice? _notice;
    private static bool _pending;
    private static Task? _worker;
    internal static event Action? Changed;

    internal static void Start()
    {
        lock (Gate)
        {
            if (_lifetime != null) return;
            _lifetime = new CancellationTokenSource();
            RemoteLink.BgiJsRepositoryChanged += AccountEvent;
            _tick = TickHub.RegisterBackground("BGI JS 仓库", 3600, ScheduleSync);
        }
        ScheduleSync();
    }

    internal static async Task StopAsync()
    {
        CancellationTokenSource lifetime;
        Task? worker;
        lock (Gate)
        {
            if (_lifetime is not { } active) return;
            lifetime = active;
            _lifetime = null;
            RemoteLink.BgiJsRepositoryChanged -= AccountEvent;
            _tick?.Dispose();
            _tick = null;
            _notice = null;
            _pending = false;
            worker = _worker;
        }
        using (lifetime)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (worker != null) await worker.ConfigureAwait(false);
            await Operations.WaitAsync().ConfigureAwait(false);
            Operations.Release();
        }
        States.Clear();
    }

    private static void AccountEvent(object account, string? revision, bool? canUpload)
    {
        if (revision is not { Length: > 0 and <= 128 }) return;
        var next = new AccountNotice(account, revision, canUpload == true);
        AccountNotice? previous;
        lock (Gate)
        {
            if (_lifetime == null || next == _notice) return;
            previous = _notice;
            Volatile.Write(ref _notice, next);
        }
        if (previous?.Account != account || next.CanUpload != previous.CanUpload)
            Changed?.Invoke();
        ScheduleSync();
    }

    internal static IReadOnlyList<BgiJsTarget> GetTargets() => GetCurrentTargets()
        .Select(target => new BgiJsTarget(target.Id, target.Name)).ToArray();

    internal static bool UploadVisible(BgiJsCatalog? catalog)
    {
        if (catalog?.CanUpload != true || RemoteLink.GetBgiJsAccount() is not { } account) return false;
        var notice = Volatile.Read(ref _notice);
        return notice?.Account != account.Identity || notice.CanUpload;
    }

    internal static IReadOnlyList<BgiJsSubscription> GetSubscriptions(string scriptId)
    {
        var account = RemoteLink.GetBgiJsAccount();
        if (account == null) return [];
        return ReadState(account.Key).Where(item => item.ScriptId == scriptId)
            .Select(item => new BgiJsSubscription(item.TargetId, item.Version, item.BlockedThrough, item.Enabled)).ToArray();
    }

    internal static async Task<BgiJsCatalog> RefreshAsync(CancellationToken cancellationToken)
    {
        var account = RequireAccount();
        using var lifetime = Link(account, cancellationToken);
        var catalog = await FetchCatalogAsync(account, lifetime.Token).ConfigureAwait(false);
        _ = await Task.Run(() => ReadState(account.Key), lifetime.Token).ConfigureAwait(false);
        return catalog;
    }

    internal static Task<IReadOnlyList<BgiJsInstallResult>> SubscribeAsync(BgiJsScript script,
        IReadOnlyList<string> targetIds, CancellationToken token)
        => ChangeInstallationAsync(script.Id, null, targetIds, token);

    internal static Task<IReadOnlyList<BgiJsInstallResult>> RollbackAsync(BgiJsScript script, string version,
        IReadOnlyList<string> targetIds, CancellationToken token)
        => ChangeInstallationAsync(script.Id, version, targetIds, token);

    internal static async Task UnsubscribeAsync(string scriptId, IReadOnlyList<string> targetIds, CancellationToken token)
    {
        var owner = RequireAccount();
        using var lifetime = Link(owner, token);
        await Operations.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var ids = targetIds.ToHashSet(StringComparer.Ordinal);
            await Task.Run(() => SaveState(owner.Key, ReadState(owner.Key)
                .Select(item => item.ScriptId == scriptId && ids.Contains(item.TargetId)
                    ? item with { Enabled = false } : item).ToArray()), lifetime.Token).ConfigureAwait(false);
        }
        finally { Operations.Release(); }
        Changed?.Invoke();
    }

    internal static async Task UploadAsync(string path, string? scriptId, CancellationToken token)
    {
        var account = RequireAccount();
        using var lifetime = Link(account, token);
        if (!(await FetchCatalogAsync(account, lifetime.Token).ConfigureAwait(false)).CanUpload)
            throw new InvalidOperationException("当前账号没有 BGI JS 上传权限。");
        string route = "upload";
        if (scriptId != null) route += "?scriptId=" + EncodeId(scriptId);
        using Stream archive = await Task.Run(() => OpenUpload(path, lifetime.Token), lifetime.Token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await RemoteLink.OpenBgiJsAsync(account, HttpMethod.Post, route, archive, deadline.Token)
            .ConfigureAwait(false);
        Changed?.Invoke();
        ScheduleSync();
    }

    private static Stream OpenUpload(string path, CancellationToken token)
    {
        bool packFolder = Directory.Exists(path);
        Stream archive = packFolder
            ? new FileStream(Path.Combine(Path.GetTempPath(), $"SoulLink-bgi-js-{Guid.NewGuid():N}.zip"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose)
            : File.OpenRead(path);
        try
        {
            if (packFolder) BgiJsArchive.PackDirectory(path, archive, token);
            BgiJsArchive.Inspect(archive, token);
            archive.Position = 0;
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static async Task<IReadOnlyList<BgiJsInstallResult>> ChangeInstallationAsync(string scriptId,
        string? rollbackVersion, IReadOnlyList<string> ids, CancellationToken token)
    {
        var owner = RequireAccount();
        var targetIds = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (targetIds.Length == 0) throw new InvalidOperationException("请至少选择一个会话。");
        using var lifetime = Link(owner, token);
        CancellationToken cancellation = lifetime.Token;
        await Operations.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var catalog = await FetchCatalogAsync(owner, cancellation).ConfigureAwait(false);
            var script = catalog.Scripts.FirstOrDefault(item => item.Id == scriptId)
                ?? throw new InvalidOperationException("该脚本已从仓库移除。");
            var latest = script.Versions[0];
            var version = rollbackVersion == null ? latest
                : script.Versions.Skip(1).FirstOrDefault(item => item.Version == rollbackVersion)
                    ?? throw new InvalidOperationException("请选择仍在仓库中的历史版本。");
            var state = ReadState(owner.Key).ToList();
            var targets = GetCurrentTargets().Where(target => targetIds.Contains(target.Id, StringComparer.Ordinal)).ToArray();
            var result = targetIds.Except(targets.Select(target => target.Id), StringComparer.Ordinal)
                .Select(id => new BgiJsInstallResult(id, false, "会话的 BetterGI 路径已失效。")).ToList();
            if (rollbackVersion != null)
            {
                var invalid = targets.Where(target => !state.Any(item => item.ScriptId == scriptId
                    && item.TargetId == target.Id && SameDirectory(item.Directory, target.Directory)
                    && new Version(item.Version) > new Version(version.Version))).ToArray();
                result.AddRange(invalid.Select(target => new BgiJsInstallResult(target.Id, false, "所选版本必须早于会话已安装的版本。")));
                targets = targets.Except(invalid).ToArray();
            }
            if (targets.Length == 0) return result;
            byte[] bytes = await DownloadAsync(owner, script, version, cancellation).ConfigureAwait(false);
            var configured = GetCurrentTargets().ToDictionary(target => target.Id, StringComparer.Ordinal);
            foreach (var stale in targets.Where(target => !IsCurrent(target.Id, target.Directory, configured)))
                result.Add(new(stale.Id, false, "会话的 BetterGI 路径已更改，请重新选择。"));
            targets = targets.Where(target => IsCurrent(target.Id, target.Directory, configured)).ToArray();
            foreach (var group in targets.GroupBy(target => target.Directory, StringComparer.OrdinalIgnoreCase))
            {
                var selected = group.ToArray();
                var supply = await ApplyAsync(owner, script, version, group.Key, bytes,
                    rollbackVersion == null ? null : latest.Version, automatic: false, cancellation).ConfigureAwait(false);
                if (supply.Receipt is { } receipt)
                {
                    ApplyReceipt(state, script.Id, group.Key, receipt, selected);
                    SaveState(owner.Key, state.ToArray());
                }
                result.AddRange(selected.Select(target => Report(target.Id, script, version, supply)));
            }
            return result;
        }
        finally
        {
            Operations.Release();
            Changed?.Invoke();
        }
    }

    private static void ScheduleSync()
    {
        lock (Gate)
        {
            if (_lifetime == null) return;
            _pending = true;
            _worker ??= Task.Run(SyncWorkerAsync);
        }
    }

    private static async Task SyncWorkerAsync()
    {
        try
        {
            while (true)
            {
                lock (Gate)
                {
                    if (_lifetime == null || !_pending) return;
                    _pending = false;
                }
                try { await SyncAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException
                    or UnauthorizedAccessException or InvalidOperationException or JsonException)
                {
                    ApplicationLog.Write("bgi-js", $"检查脚本更新失败 · {error.GetType().Name}");
                }
            }
        }
        finally
        {
            lock (Gate)
            {
                _worker = null;
                if (_lifetime != null && _pending) _worker = Task.Run(SyncWorkerAsync);
            }
        }
    }

    private static async Task SyncAsync()
    {
        if (RemoteLink.GetBgiJsAccount() is not { } owner) return;
        using var lifetime = Link(owner, CancellationToken.None);
        CancellationToken cancellation = lifetime.Token;
        await Operations.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var state = ReadState(owner.Key).ToList();
            if (!state.Any(item => item.Enabled)) { Changed?.Invoke(); return; }
            var catalog = await FetchCatalogAsync(owner, cancellation).ConfigureAwait(false);
            var targets = GetCurrentTargets().ToDictionary(target => target.Id, StringComparer.Ordinal);
            foreach (var script in catalog.Scripts)
            {
                var latest = script.Versions[0];
                var groups = state.Where(item => item.ScriptId == script.Id && item.Enabled
                    && IsCurrent(item.TargetId, item.Directory, targets)
                    && ShouldUpdate(item.Version, item.BlockedThrough, latest.Version))
                    .GroupBy(item => item.Directory, StringComparer.OrdinalIgnoreCase).ToArray();
                if (groups.Length == 0) continue;
                byte[] bytes;
                try { bytes = await DownloadAsync(owner, script, latest, cancellation).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or InvalidOperationException)
                {
                    ApplicationLog.Write("bgi-js", $"获取脚本更新失败 · {script.Id} · {latest.Version} · {error.GetType().Name}");
                    continue;
                }
                foreach (var group in groups)
                {
                    var configured = GetCurrentTargets().ToDictionary(target => target.Id, StringComparer.Ordinal);
                    if (!group.Any(item => IsCurrent(item.TargetId, item.Directory, configured))) continue;
                    var applied = await ApplyAsync(owner, script, latest, group.Key, bytes,
                        blockedThrough: null, automatic: true, cancellation).ConfigureAwait(false);
                    if (applied.Receipt is { } receipt)
                    {
                        ApplyReceipt(state, script.Id, group.Key, receipt, []);
                        SaveState(owner.Key, state.ToArray());
                    }
                    foreach (var item in group) _ = Report(item.TargetId, script, latest, applied);
                }
            }
            if (!cancellation.IsCancellationRequested) Changed?.Invoke();
        }
        finally { Operations.Release(); }
    }

    internal static bool ShouldUpdate(string installed, string? blocked, string offered) =>
        new Version(offered) > new Version(installed) && (blocked == null || new Version(offered) > new Version(blocked));

    private static async Task<(BgiJsInstall.Receipt? Receipt, string Message)> ApplyAsync(BgiJsAccount owner,
        BgiJsScript script, BgiJsVersion version, string directory, byte[] bytes, string? blockedThrough,
        bool automatic, CancellationToken cancellation)
    {
        try
        {
            return (await Task.Run(() => BgiJsInstall.Install(directory, owner.Key, script, version, bytes,
                blockedThrough, automatic, cancellation), cancellation).ConfigureAwait(false), "已安装");
        }
        catch (InvalidDataException error) { return (null, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, $"无法写入脚本目录（{error.GetType().Name}），请检查权限或稍后重试。");
        }
    }

    private static void ApplyReceipt(List<Subscription> state, string scriptId, string directory,
        BgiJsInstall.Receipt receipt, IReadOnlyList<Target> selected)
    {
        for (int i = 0; i < state.Count; i++)
        {
            var current = state[i];
            if (current.ScriptId == scriptId && SameDirectory(current.Directory, directory))
                state[i] = current with { Version = receipt.Version, BlockedThrough = receipt.BlockedThrough };
        }
        foreach (var target in selected)
        {
            int index = state.FindIndex(item => item.ScriptId == scriptId && item.TargetId == target.Id);
            var record = new Subscription(scriptId, target.Id, directory, receipt.Version, receipt.BlockedThrough,
                index < 0 || receipt.BlockedThrough == null || state[index].Enabled);
            if (index < 0) state.Add(record);
            else state[index] = record;
        }
    }

    private static BgiJsInstallResult Report(string id, BgiJsScript script, BgiJsVersion version,
        (BgiJsInstall.Receipt? Receipt, string Message) result)
    {
        ApplicationLog.Write("bgi-js", $"{script.Id} · {version.Version} · {(result.Receipt != null ? "成功" : "失败")} · {result.Message}", id);
        string message = result.Receipt is { } receipt ? $"已安装 {receipt.Version}" : result.Message;
        return new(id, result.Receipt != null, message);
    }

    private static Target[] GetCurrentTargets()
    {
        var config = App.Config;
        return AccountScope.Accounts(config).Where(item => !AccountScope.IsLanAgentPaired(item))
            .GroupBy(item => item.Id, StringComparer.Ordinal).Select(group => group.First())
            .Select(item => (Account: item, Executable: BgiPathResolver.GetBoundPath(item.UserName)))
            .Where(item => Path.IsPathFullyQualified(item.Executable) && File.Exists(item.Executable))
            .Select(item => new Target(item.Account.Id, item.Account.Caption == item.Account.UserName
                ? item.Account.Caption : $"{item.Account.Caption}（{item.Account.UserName}）",
                Path.GetDirectoryName(item.Executable)!)).ToArray();
    }

    private static bool IsCurrent(string id, string directory, IReadOnlyDictionary<string, Target> configured)
        => configured.TryGetValue(id, out var target) && SameDirectory(target.Directory, directory);

    private static async Task<BgiJsCatalog> FetchCatalogAsync(BgiJsAccount owner, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await RemoteLink.OpenBgiJsAsync(owner, HttpMethod.Get, "catalog", null, deadline.Token).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(response, MaxCatalogBytes, deadline.Token).ConfigureAwait(false);
        var catalog = JsonSerializer.Deserialize<BgiJsCatalog>(bytes, Json);
        if (catalog?.Scripts is not { Length: <= 4096 } || catalog.Scripts.Any(script => script == null
            || !ValidId(script.Id) || script.Name == null || script.Author == null ||
            script.Versions is not { Length: > 0 } || script.Versions.Any(version => version == null
                || !BgiJsArchive.TryVersion(version.Version, out _) || version.Size is <= 0 or > BgiJsArchive.MaxArchiveBytes ||
                !ValidDigest(version.Sha256))))
            throw new InvalidDataException("BGI JS 仓库目录格式无效。");
        if (catalog.Scripts.Select(script => script.Id).Distinct(StringComparer.Ordinal).Count() != catalog.Scripts.Length)
            throw new InvalidDataException("BGI JS 仓库包含重复条目。");
        foreach (var script in catalog.Scripts)
        {
            BgiJsArchive.ValidateName(script.Name);
            Array.Sort(script.Versions, (left, right) => new Version(right.Version).CompareTo(new Version(left.Version)));
            if (script.Versions.Select(version => version.Version).Distinct(StringComparer.Ordinal).Count() != script.Versions.Length)
                throw new InvalidDataException("BGI JS 仓库包含重复版本。");
        }
        return catalog;
    }

    private static async Task<byte[]> DownloadAsync(BgiJsAccount owner, BgiJsScript script, BgiJsVersion version, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await RemoteLink.OpenBgiJsAsync(owner, HttpMethod.Get,
            $"packages/{EncodeId(script.Id)}/{version.Version}", null, deadline.Token).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(response, (int)version.Size, deadline.Token).ConfigureAwait(false);
        if (bytes.LongLength != version.Size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(version.Sha256)))
            throw new InvalidDataException("脚本 ZIP 与仓库公布的校验值不一致。");
        return bytes;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("BGI JS 仓库响应超过限制。");
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] slice = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(slice.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("BGI JS 仓库响应超过限制。");
            buffer.Write(slice, 0, read);
        }
        return buffer.ToArray();
    }

    private static string StatePath(string key) => Path.Combine(AppIdentity.DataDir, "bgi-js", key + ".json");
    private static Subscription[] ReadState(string key) => States.GetOrAdd(key, static current =>
    {
        string path = StatePath(current);
        if (!File.Exists(path)) return [];
        using var source = File.OpenRead(path);
        if (source.Length > MaxCatalogBytes) throw new InvalidDataException("本地脚本订阅记录超过大小限制。");
        var entries = JsonSerializer.Deserialize<Subscription[]>(source, Json);
        return entries is not null && entries.All(item => item != null && ValidId(item.ScriptId) &&
                item.TargetId is { Length: > 0 } && item.Directory is { Length: > 0 } &&
                BgiJsArchive.TryVersion(item.Version, out _) && (item.BlockedThrough == null || BgiJsArchive.TryVersion(item.BlockedThrough, out _)))
            ? entries : throw new InvalidDataException("本地脚本订阅记录无效。");
    });

    private static void SaveState(string key, Subscription[] state)
    {
        string path = StatePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state, Json);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            States[key] = state;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static BgiJsAccount RequireAccount() => RemoteLink.GetBgiJsAccount()
        ?? throw new InvalidOperationException("请先登录 SoulLink 服务器。");
    private static CancellationTokenSource Link(BgiJsAccount owner, CancellationToken token)
    {
        lock (Gate)
        {
            if (_lifetime == null) throw new OperationCanceledException("BGI JS 仓库已停用。");
            return CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, owner.Lifetime, token);
        }
    }
    private static bool SameDirectory(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 80 }
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    private static string EncodeId(string id) => ValidId(id) ? id : throw new InvalidDataException("脚本标识无效。");
    private static bool ValidDigest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}
