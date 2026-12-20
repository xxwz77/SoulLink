using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class DesktopUpdateGate
{
    internal static readonly SemaphoreSlim Instance = new(1, 1);
}

internal static partial class MobileUpdateService
{
    private const string Bgi = "bgi";
    private const string Routes = "routes";
    private static bool RouteModuleAvailable => DesktopPlugins.GetActive(DesktopPlugins.RouteUpdateId) != null;
    private const string RouteModuleDisabled = "请在电脑端登录 SoulLink 并启用「路线更新」模块。";
    private const int MaxOffers = 256;
    private const int MaxJobs = 32;
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan JobLifetime = TimeSpan.FromMinutes(30);
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Lease> Offers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Job> Jobs = new(StringComparer.Ordinal);
    private static readonly Dictionary<BgiOnlineSources.Source, CachedCatalog> OnlineCatalogs = new();
    private static readonly (string Id, BgiOnlineSources.Source Source)[] Sources =
    [
        ("local", BgiOnlineSources.Source.Local),
        ("githubReleases", BgiOnlineSources.Source.GitHubReleases),
        ("githubActions", BgiOnlineSources.Source.GitHubActions),
        ("cnb", BgiOnlineSources.Source.CnbMirror),
        ("coordinator", BgiOnlineSources.Source.Coordinator),
        ("manual", BgiOnlineSources.Source.Manual),
    ];

    private sealed record Binding(string AccountId, string User, string Exe, string? Route);
    private sealed record Offer(BgiOnlineSources.Source Source, string Name, string Version, string? LocalPath = null,
        BgiLocalPackages.FileIdentity? File = null, BgiOnlineSources.Package? OnlinePackage = null,
        string? SourceAddress = null);
    private sealed record Lease(string Id, Offer Offer, DateTime ExpiresAt);
    private sealed record CatalogTarget(string accountId, string name, bool canControl, string afterUpdate, bool canGrantBgiTrust = false);
    private sealed record CatalogSource(string id, string name);
    private sealed record CatalogPackage(string id, string name, string version);
    private sealed record CachedCatalog(string Address, CatalogPackage[] Packages);
    private sealed record Request(Binding Binding, string Kind, Offer? Offer, bool BackupBgi, bool DeletePackage, string PackageDirectory,
        BgiAfterUpdateAction AfterUpdate, RouteUpdateSettings? Routes, string? RouteUrl);

    private sealed class Job(Request request)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly Request Request = request;
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task? CancellationCompletion;
        internal bool CanCancel = true;
        internal bool Cancelled;
        internal string Message = "等待电脑端更新";
        internal bool? Success;
        internal DateTime FinishedAt;
    }

    private sealed class UpdateAccessException : InvalidOperationException { }

    // Configuration snapshots are read on the WPF dispatcher. Disk and network work does not run there.
    internal static async Task<object> CatalogAsync(string kind, string? source)
    {
        if (kind is not (Bgi or Routes)) return Error("更新类型无效");
        if (kind == Routes && !RouteModuleAvailable) return Error(RouteModuleDisabled);
        var config = App.Config;
        source = string.IsNullOrEmpty(source) ? "local" : source;
        int sourceIndex = Array.FindIndex(Sources, entry => entry.Id == source);
        if (kind == Bgi && sourceIndex < 0) return Error("更新源无效");
        var selected = kind == Bgi ? Sources[sourceIndex].Source : BgiOnlineSources.Source.Local;
        string address = OnlineSourceAddress(config.Settings, selected);
        var candidates = AccountScope.Accounts(config)
            .Where(account => !string.IsNullOrWhiteSpace(account.Id) && !string.IsNullOrWhiteSpace(account.UserName))
            .Select(account =>
            {
                var binding = ResolveBinding(config, account.Id, kind);
                var afterUpdate = kind == Bgi && binding != null
                    ? ActionName(config.Settings.GetBgiUpdateAction(binding.User, binding.Exe)) : "";
                return (Target: new CatalogTarget(account.Id, account.Caption,
                    binding != null && config.Settings.IsRemoteControlEnabledFor(account.Id), afterUpdate), Binding: binding);
            }).DistinctBy(candidate => candidate.Target.accountId).ToArray();
        string directory = PackageDirectory(config.Settings);
        string[] pinned = config.Settings.BgiPickedPackagePaths?.ToArray() ?? [];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        CatalogTarget[] targets;
        try
        {
            bool trustEnabled = kind == Bgi && BgiTrust.Enabled;
            targets = await Task.Run(() => candidates.Select(candidate =>
            {
                bool available = candidate.Binding != null && (candidate.Target.canControl || trustEnabled) && BindingAvailable(candidate.Binding);
                return candidate.Target with { canControl = candidate.Target.canControl && available, canGrantBgiTrust = trustEnabled && available };
            }).ToArray(), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Error("电脑端校验更新目标超时，请刷新后重试");
        }
        if (kind == Routes)
            return Catalog(targets, [], [], targets.Any(t => t.canControl) ? ""
                : "请在电脑端为有控制权限的账号启用对应的路线目录");

        var sources = Sources.Select(entry => new CatalogSource(entry.Id, BgiOnlineSources.Label(entry.Source))).ToArray();
        if (selected == BgiOnlineSources.Source.Manual)
        {
            if (!targets.Any(t => t.canControl))
                return Catalog(targets, sources, [], "请为目标账号启用手机控制权限");
            if (address.Length == 0)
                return Catalog(targets, sources, [], "请在更新设置中保存手动更新源地址");
            if (!BgiOnlineSources.TryNormalizeManualSource(address, requirePublic: true, out _))
                return Catalog(targets, sources, [], "手机端手动更新源需要公网 HTTPS 地址");
        }
        try
        {
            var offers = selected == BgiOnlineSources.Source.Local
                ? await Task.Run(() => LocalOffers(directory, pinned, token), token).WaitAsync(token).ConfigureAwait(false)
                : (await BgiOnlineSources.GetCatalogAsync(selected, address, token, requirePublicManualSource: true)
                    .WaitAsync(token).ConfigureAwait(false))
                    .Take(30).Select(package => new Offer(selected, Path.GetFileName(package.Name), package.Version,
                        OnlinePackage: package, SourceAddress: address))
                    .ToArray();
            var packages = offers.Select(Register).ToArray();
            if (selected != BgiOnlineSources.Source.Local)
            {
                lock (Sync) OnlineCatalogs[selected] = new CachedCatalog(address, packages);
            }
            return Catalog(targets, sources, packages, packages.Length == 0 ? "没有可用的更新包" : "");
        }
        catch (Exception ex) when (ex is not StackOverflowException and not OutOfMemoryException)
        {
            CatalogPackage[] cached = selected == BgiOnlineSources.Source.Local ? [] : CachedOffers(selected, address);
            return Catalog(targets, sources, cached, cached.Length > 0 ? "查询暂不可用，显示最近一次获取的版本"
                : selected == BgiOnlineSources.Source.Local
                ? "无法读取电脑端本地安装包" : selected == BgiOnlineSources.Source.Coordinator && address.Length == 0
                    ? "请在电脑端设置协调服务器" : "无法读取该更新源，请刷新后重试");
        }
    }

    internal static object Start(string kind, string accountId, string? packageId)
    {
        if (kind is not (Bgi or Routes)) return Error("更新类型无效");
        if (kind == Routes && !RouteModuleAvailable) return Error(RouteModuleDisabled);
        var config = App.Config;
        var binding = ResolveBinding(config, accountId, kind);
        if (binding == null || !config.Settings.IsRemoteControlEnabledFor(accountId))
            return Error("该账号的更新目标或控制权限不可用");
        if (kind == Routes && !string.IsNullOrEmpty(packageId)) return Error("路线更新使用电脑端的配置");

        Job job;
        object receipt;
        lock (Sync)
        {
            Prune(DateTime.UtcNow);
            if (Jobs.Values.Any(existing => existing.Success == null)) return Error("电脑端已有更新任务正在执行");
            Offer? offer = null;
            if (kind == Bgi)
            {
                if (string.IsNullOrEmpty(packageId) || !Offers.TryGetValue(packageId, out var lease))
                    return Error("更新包已失效，请刷新后重新选择");
                offer = lease.Offer;
                if (offer.SourceAddress != null && offer.SourceAddress != OnlineSourceAddress(config.Settings, offer.Source))
                    return Error("更新源地址已变更，请刷新后重新选择");
            }

            var settings = config.Settings;
            bool deletePackage = offer != null && (offer.Source == BgiOnlineSources.Source.Local
                ? settings.BgiDeleteLocalPackageAfterSuccess : settings.BgiDeleteDownloadedPackageAfterSuccess);
            var request = new Request(binding, kind, offer, settings.BgiBackupUserBeforeUpdate,
                deletePackage, kind == Bgi ? PackageDirectory(settings) : "",
                kind == Bgi ? settings.GetBgiUpdateAction(binding.User, binding.Exe) : new BgiAfterUpdateAction(),
                kind == Routes ? RouteSettings(settings.RouteUpdate, binding.Route!) : null,
                kind == Routes ? settings.RouteUpdate.EffectiveCloudUrl : null);
            if (Jobs.Count >= MaxJobs)
                Jobs.Remove(Jobs.Values.OrderBy(existing => existing.FinishedAt).First().Id);
            job = new Job(request);
            Jobs.Add(job.Id, job);
            receipt = JobStatus(job);
        }
        _ = Task.Run(() => RunAsync(job));
        return receipt;
    }

    internal static object Status(string accountId, string jobId)
    {
        var config = App.Config;
        if (!config.Settings.IsRemoteControlEnabledFor(accountId)
            || FindAccount(config, accountId) == null) return Error("该账号的控制权限不可用");
        lock (Sync)
        {
            Prune(DateTime.UtcNow);
            return Jobs.TryGetValue(jobId, out var job) && job.Request.Binding.AccountId == accountId
                ? JobStatus(job) : Error("更新任务已结束或编号无效");
        }
    }

    internal static object Cancel(string accountId, string jobId)
    {
        var config = App.Config;
        if (!config.Settings.IsRemoteControlEnabledFor(accountId) || FindAccount(config, accountId) == null)
            return Error("该账号的控制权限不可用");
        lock (Sync)
        {
            Prune(DateTime.UtcNow);
            if (!Jobs.TryGetValue(jobId, out var job) || job.Request.Binding.AccountId != accountId)
                return Error("更新任务已结束或编号无效");
            if (job.Success.HasValue || job.Cancellation.IsCancellationRequested) return JobStatus(job);
            if (!job.CanCancel) return Error("电脑端正在写入更新，请等待完成");
            job.CanCancel = false;
            job.Message = "正在停止更新";
            job.CancellationCompletion = job.Cancellation.CancelAsync();
            return JobStatus(job);
        }
    }

    private static object Catalog(CatalogTarget[] targets, CatalogSource[] sources, CatalogPackage[] packages, string message)
        => new { ok = true, targets, sources, packages, message,
            bgiTrustEnabled = BgiTrust.Enabled, bgiTrustDevice = BgiTrust.Enabled ? RemoteLink.BgiTrustDevice : "",
            // Older update forms read experimentalEnabled as BGI resume capability.
            // Android preview downloads require a separate, authenticated grant.
            bgiTrustAccountUrl = BgiTrust.AccountPageUrl(), resumeSupported = true, experimentalEnabled = true };

    private static object Error(string message) => new { ok = false, message, error = message };

    private static object JobStatus(Job job) => new { ok = true, jobId = job.Id, running = job.Success == null,
        success = job.Success, canCancel = job.Success == null && job.CanCancel, cancelled = job.Cancelled, message = job.Message };

    private static CatalogPackage Register(Offer offer)
    {
        lock (Sync)
        {
            var now = DateTime.UtcNow;
            Prune(now);
            var lease = Offers.Values.FirstOrDefault(candidate => candidate.Offer == offer);
            if (lease != null)
                lease = lease with { ExpiresAt = now.Add(OfferLifetime) };
            else
            {
                if (Offers.Count >= MaxOffers)
                    Offers.Remove(Offers.Values.OrderBy(candidate => candidate.ExpiresAt).First().Id);
                lease = new Lease(Guid.NewGuid().ToString("N"), offer, now.Add(OfferLifetime));
            }
            Offers[lease.Id] = lease;
            return new CatalogPackage(lease.Id, offer.Name, offer.Version);
        }
    }

    private static CatalogPackage[] CachedOffers(BgiOnlineSources.Source source, string address)
    {
        lock (Sync)
        {
            Prune(DateTime.UtcNow);
            return OnlineCatalogs.TryGetValue(source, out var catalog) && catalog.Address == address
                ? catalog.Packages.Where(package => Offers.ContainsKey(package.id)).ToArray() : [];
        }
    }

    private static void Prune(DateTime now)
    {
        foreach (var lease in Offers.Values.Where(lease => lease.ExpiresAt <= now).ToArray())
            Offers.Remove(lease.Id);
        foreach (var job in Jobs.Values.Where(job => job.Success.HasValue && now - job.FinishedAt >= JobLifetime).ToArray())
            Jobs.Remove(job.Id);
    }

    private static string PackageDirectory(AppSettings settings) => string.IsNullOrWhiteSpace(settings.BgiPackageDirectory)
        ? BgiLocalPackages.DefaultDirectory : settings.BgiPackageDirectory;

    private static string OnlineSourceAddress(AppSettings settings, BgiOnlineSources.Source source) => source switch
    {
        BgiOnlineSources.Source.Coordinator => settings.BgiCoordinatorUrl?.Trim() ?? "",
        BgiOnlineSources.Source.Manual => settings.BgiManualSourceUrl?.Trim() ?? "",
        _ => "",
    };

    private static Offer[] LocalOffers(string directory, string[] pinned, CancellationToken token)
    {
        var offers = new List<Offer>();
        bool hasDirectory = Directory.Exists(directory);
        var paths = BgiLocalPackages.Scan(directory, pinned, token);
        if (hasDirectory)
            paths = paths.OrderByDescending(path => BgiLocalPackages.IsDirectoryPackage(directory, path)).ToArray();
        foreach (var path in paths.Take(30))
        {
            token.ThrowIfCancellationRequested();
            if (!SafeLocalPath(path) || BgiLocalPackages.GetPackageIdentity(path) is not { } identity) continue;
            offers.Add(new Offer(BgiOnlineSources.Source.Local, Path.GetFileName(path), "", path, identity));
        }
        return offers.ToArray();
    }

    private static Account? FindAccount(AppConfig config, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var accounts = AccountScope.Accounts(config);
        var candidates = accounts.Where(account => account.Id == id && !string.IsNullOrWhiteSpace(account.UserName)).Take(2).ToArray();
        if (candidates.Length != 1) return null;
        var selected = candidates[0];
        return accounts.Count(account => string.Equals(account.UserName, selected.UserName, StringComparison.OrdinalIgnoreCase)) == 1
            ? selected : null;
    }

    private static Binding? ResolveBinding(AppConfig config, string accountId, string kind, bool requireEnabledRoute = true)
    {
        var account = FindAccount(config, accountId);
        if (account == null || config.Settings.BgiPaths == null) return null;
        var bindings = config.Settings.BgiPaths.ToArray();
        var matching = bindings.Where(entry => string.Equals(entry.Key, account.UserName,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching.Length != 1 || string.IsNullOrWhiteSpace(matching[0].Value)
            || !Path.IsPathFullyQualified(matching[0].Value)) return null;
        string path = BgiPathResolver.Normalize(matching[0].Value);
        if (!string.Equals(Path.GetFileName(path), "BetterGI.exe", StringComparison.OrdinalIgnoreCase)) return null;
        string directory = Path.GetDirectoryName(path)!;
        if (bindings.Any(entry => !string.Equals(entry.Key, account.UserName, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(entry.Value)
            && string.Equals(Path.GetDirectoryName(BgiPathResolver.Normalize(entry.Value)), directory,
                StringComparison.OrdinalIgnoreCase))) return null;
        string? routes = null;
        if (kind == Routes)
        {
            routes = Path.Combine(directory, "User", "AutoPathing");
            if (requireEnabledRoute && !(config.Settings.RouteUpdate?.Targets?.Any(target => target is { Enabled: true }
                    && string.Equals(BgiPathResolver.Normalize(target.Path), routes, StringComparison.OrdinalIgnoreCase)) ?? false))
                return null;
        }
        return new Binding(accountId, account.UserName, path, routes);
    }

    private static bool BindingAvailable(Binding binding) => File.Exists(binding.Exe) && SafeLocalPath(binding.Exe)
        && (binding.Route == null || Directory.Exists(binding.Route) && SafeLocalPath(binding.Route));

    private static bool SafeLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try
        {
            BgiEditorRuntime.CheckLocalPath(path);
            return true;
        }
        catch (Exception ex) when (ex is EditorFault or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string ActionName(BgiAfterUpdateAction action) => action.Mode switch
    {
        BgiAfterUpdateMode.ResumeOriginal => "恢复原任务（实验性）",
        BgiAfterUpdateMode.StartOneDragon => "一条龙 · " + action.TaskName,
        BgiAfterUpdateMode.StartGroup => "配置组 · " + action.TaskName,
        _ => "不启动",
    };

    private static RouteUpdateSettings RouteSettings(RouteUpdateSettings source, string target) => new()
    {
        Targets = [new RouteUpdateTarget { Path = target }],
        LocalArchive = source.LocalArchive,
        BackupBeforeReplace = source.BackupBeforeReplace,
        RebuildCollectCdRoutes = source.RebuildCollectCdRoutes,
        KeepArchives = source.KeepArchives,
        // The global last-applied version cannot prove that this particular account was updated.
        LastAppliedVersion = "",
    };

    private static void RequireAccess(Request request)
    {
        bool Allowed()
        {
            var config = App.Config;
            var current = ResolveBinding(config, request.Binding.AccountId, request.Kind);
            if (current == null || !config.Settings.IsRemoteControlEnabledFor(current.AccountId)
                || !string.Equals(current.User, request.Binding.User, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(current.Exe, request.Binding.Exe, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(current.Route, request.Binding.Route, StringComparison.OrdinalIgnoreCase)) return false;

            if (request.Offer is { SourceAddress: { } address } offer
                && OnlineSourceAddress(config.Settings, offer.Source) != address) return false;
            if (request.Kind == Bgi)
            {
                var settings = config.Settings;
                bool deleteCurrent = request.Offer?.Source == BgiOnlineSources.Source.Local
                    ? settings.BgiDeleteLocalPackageAfterSuccess : settings.BgiDeleteDownloadedPackageAfterSuccess;
                if (settings.GetBgiUpdateAction(current.User, current.Exe) != request.AfterUpdate
                    || settings.BgiBackupUserBeforeUpdate != request.BackupBgi || deleteCurrent != request.DeletePackage
                    || PackageDirectory(settings) != request.PackageDirectory) return false;
            }
            if (request.Offer?.LocalPath is { } local)
            {
                var settings = config.Settings;
                bool pinned = settings.BgiPickedPackagePaths?.Any(path => string.Equals(BgiPathResolver.Normalize(path),
                    local, StringComparison.OrdinalIgnoreCase)) == true;
                if (!pinned && !BgiLocalPackages.IsDirectoryPackage(PackageDirectory(settings), local)) return false;
            }
            if (request.Routes is { } routes && (config.Settings.RouteUpdate.LocalArchive != routes.LocalArchive
                || config.Settings.RouteUpdate.EffectiveCloudUrl != request.RouteUrl
                || config.Settings.RouteUpdate.BackupBeforeReplace != routes.BackupBeforeReplace
                || config.Settings.RouteUpdate.RebuildCollectCdRoutes != routes.RebuildCollectCdRoutes)) return false;
            return true;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (!(dispatcher != null && !dispatcher.CheckAccess() ? dispatcher.Invoke(Allowed) : Allowed())
            || !BindingAvailable(request.Binding))
            throw new UpdateAccessException();
    }

    private static void Report(Job job, string message)
    {
        lock (Sync)
            if (!job.Cancellation.IsCancellationRequested) job.Message = message;
    }

    private static void BeginCommit(Job job, CancellationToken token)
    {
        RequireAccess(job.Request);
        lock (Sync)
        {
            job.Cancellation.Token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            job.CanCancel = false;
            job.Message = "电脑端正在写入更新";
        }
    }

    private static async Task RunAsync(Job job)
    {
        bool ok = false;
        string message = "电脑端无法完成更新，请检查安装包和目标配置";
        bool cancelled = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(job.Cancellation.Token, deadline.Token);
        var token = cancellation.Token;
        try
        {
            var request = job.Request;
            RequireAccess(request);
            if (request.Kind == Bgi)
                (ok, message) = await RunBgiAsync(job, token).ConfigureAwait(false);
            else
            {
                Report(job, "正在检查并更新选定账号的路线");
                var route = request.Routes!;
                string local = (route.LocalArchive ?? "").Trim().Trim('"');
                using var heldPackage = local.Length == 0 ? null : OpenRouteArchive(local);
                var result = await RouteUpdater.RunAsync(route, _ => { }, ct: token,
                    requireAccess: () => RequireAccess(request), beginCommit: () => BeginCommit(job, token)).ConfigureAwait(false);
                if (!result.Ok)
                {
                    token.ThrowIfCancellationRequested();
                    RequireAccess(request);
                }
                ok = result.Ok;
                message = ok ? "该账号的路线更新完成" : "路线更新失败，请检查电脑端配置和路线更新源";
            }
        }
        catch (UpdateAccessException) { message = "账号控制权限、更新源或目标配置已变更"; }
        catch (OperationCanceledException)
        {
            cancelled = job.Cancellation.IsCancellationRequested;
            message = cancelled ? "已取消更新" : "电脑端更新操作超时";
        }
        catch (Exception ex) when (ex is not StackOverflowException and not OutOfMemoryException) { }
        finally
        {
            Task? cancellationCompletion;
            lock (Sync)
            {
                job.Success = ok;
                job.Cancelled = cancelled;
                job.Message = message;
                job.FinishedAt = DateTime.UtcNow;
                cancellationCompletion = job.CancellationCompletion;
            }
            try { if (cancellationCompletion != null) await cancellationCompletion.ConfigureAwait(false); }
            finally { job.Cancellation.Dispose(); }
        }
    }

    private static FileStream OpenRouteArchive(string path)
    {
        if (!SafeLocalPath(path) || BgiLocalPackages.GetPackageIdentity(path) is not { Size: > 0 } identity)
            throw new IOException("无法读取选定的路线安装包");
        return BgiLocalPackages.OpenUnchangedPackage(path, identity) ?? throw new IOException("选定的路线安装包已变更");
    }

    private static async Task<(bool Ok, string Message)> RunBgiAsync(Job job, CancellationToken token)
    {
        var request = job.Request;
        var offer = request.Offer!;
        DirectoryInfo? staging = null;
        FileStream? heldPackage = null;
        BgiLocalPackages.PackageFile? cleanup = null;
        try
        {
            var progress = new BgiUpdater.BatchProgress(
                new JobProgress<BgiUpdater.Progress>(p => Report(job, $"总进度约 {p.Percent}% · {p.Text}")),
                online: offer.LocalPath == null);
            string path;
            if (offer.LocalPath is { } local)
            {
                if (!SafeLocalPath(local) || offer.File is not { } identity
                    || (heldPackage = BgiLocalPackages.OpenUnchangedPackage(local, identity)) == null)
                    return (false, "电脑端本地安装包已变更，请刷新后重新选择");
                path = local;
                if (request.DeletePackage) cleanup = new BgiLocalPackages.PackageFile(local, identity);
            }
            else
            {
                staging = Directory.CreateTempSubdirectory("SoulLinkMobileUpdate-");
                Report(job, "正在下载并校验 BGI 更新包");
                path = await BgiOnlineSources.DownloadAsync(offer.OnlinePackage!, staging.FullName, progress, token)
                    .ConfigureAwait(false);
                RequireAccess(request);
                if (!CanUsePackageDirectory(request.PackageDirectory))
                    return (false, "电脑端安装包目录不可用，请在电脑端检查设置");
                var saved = await BgiLocalPackages.SaveDownloadedAsync(path, request.PackageDirectory,
                    offer.OnlinePackage!.Name, token).ConfigureAwait(false);
                path = saved.Path;
                if (!SafeLocalPath(path) || (heldPackage = saved.OpenVerified()) == null)
                    return (false, "下载的安装包已发生变化，请重新下载");
                if (request.DeletePackage) cleanup = saved;
            }

            RequireAccess(request);
            var target = new BgiUpdater.Target
            {
                UserName = request.Binding.User,
                BgiExePath = request.Binding.Exe,
                AfterUpdate = request.AfterUpdate,
                RequireAccess = () => RequireAccess(request),
                BeginCommit = () => BeginCommit(job, token),
            };
            var results = await BgiUpdater.UpdateBatchAsync([target], path, request.BackupBgi,
                _ => { }, requireBetterGiExe: offer.Source != BgiOnlineSources.Source.Local,
                closeProcesses: true, progress, ct: token).ConfigureAwait(false);
            if (results.Count != 1 || !results[0].Ok)
            {
                token.ThrowIfCancellationRequested();
                RequireAccess(request);
                return (false, results.Count == 1 && results[0].PreparationFailed
                    ? "电脑端未能准备目标 BetterGI 实例，请查看电脑端日志"
                    : "BGI 更新失败，请在电脑端检查安装包和目标实例");
            }
            string message = !target.AfterUpdate.StartsTask ? "该账号的 BGI 更新完成"
                : results[0].TaskRestartRequested ? "BGI 更新完成，已请求启动任务" : "BGI 更新完成，未能启动任务";
            if (cleanup != null && !token.IsCancellationRequested)
            {
                heldPackage?.Dispose();
                heldPackage = null;
                try
                {
                    RequireAccess(request);
                    message += SafeLocalPath(cleanup.Path) && cleanup.DeleteIfUnchanged()
                        ? "，已删除本次使用的安装包" : "，未能删除本次使用的安装包";
                }
                catch (Exception ex) when (ex is UpdateAccessException or IOException or UnauthorizedAccessException)
                {
                    message += "，未能删除本次使用的安装包";
                }
            }
            return (true, message);
        }
        finally
        {
            heldPackage?.Dispose();
            if (staging != null)
            {
                try { staging.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool CanUsePackageDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        for (string? parent = path; parent != null; parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(parent)) return false;
            if (Directory.Exists(parent)) return SafeLocalPath(parent);
        }
        return false;
    }

    private sealed class JobProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
