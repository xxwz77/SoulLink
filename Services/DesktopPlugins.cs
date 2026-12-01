using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal enum DesktopPluginAction { Download, Delete, Enable, Disable, Update }

internal sealed record DesktopPluginInfo(string Id, string Name, string? Version, string? InstalledVersion,
    bool Enabled, bool Running, string? RunningVersion, bool UpdatePending, string? StatusDetail, string? Error = null,
    string? MinimumHostVersion = null, bool Compatible = true, bool CanEnable = true);

internal static class DesktopPlugins
{
    internal const string MojanId = "mojan";
    internal const string RouteUpdateId = "route-update";
    internal const string RouteUploadId = "route-upload";

    private sealed record Definition(string Id, string Name, string? EntryPoint = null);
    private static readonly PluginSlot[] IntegratedSlots =
    [
        new(new(MojanId, "莫酱-联机狗粮", "SoulLink.Plugins.Mojan.MojanPlugin")),
        new(new(RouteUpdateId, "路线更新", "SoulLink.Plugins.RouteUpdate.RouteUpdatePlugin")),
        new(new(RouteUploadId, "路线上传", "SoulLink.Plugins.RouteUpload.RouteUploadPlugin"))
    ];
    private static readonly ConcurrentDictionary<string, PluginSlot> InstalledModules = new(StringComparer.Ordinal);
    private static IEnumerable<PluginSlot> Slots => IntegratedSlots.Concat(InstalledModules.Values);
    private static IEnumerable<PluginSlot> OrderedInstalledModules => InstalledModules.Values.OrderBy(slot => slot.Id, StringComparer.Ordinal);
    private const string RepositoryPath = "/api/remote/desktop/plugins/";
    private const string SigningKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2vchljk8KK+HWVDug18m/WK6ZiNDWFjzbNqG7+sAF26FhjfJFK3rFbos54RPffyJp8xO5zUvtrXAFvb0yOgevQ==";
    private const int CatalogLimit = 64 * 1024;
    private const int PackageLimit = 32 * 1024 * 1024;
    private static readonly SemaphoreSlim Changes = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Offer(string Id, string Name, string Version, string MinimumHostVersion,
        long Size, string Sha256, string DownloadPath, string Signature);
    private sealed record Catalog(Offer[] Plugins);
    private sealed record CatalogSnapshot(object Session, IReadOnlyDictionary<string, Offer> Offers, DateTimeOffset CheckedAt,
        string? Error);
    private sealed record Settings(Offer? Installed, bool Enabled, Offer? Pending = null);
    private sealed record Bundle(Offer Offer, PluginLoadContext Context, ISoulLinkDesktopPlugin Instance,
        Func<bool>? Suspend, Action? Resume);
    private sealed record ActivePlugin(Bundle Bundle, object Session);

    private sealed class PluginLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly Assembly Host = typeof(ISoulLinkDesktopPlugin).Assembly;

        protected override Assembly? Load(AssemblyName name)
            => string.Equals(name.Name, Host.GetName().Name, StringComparison.Ordinal) ? Host : null;
    }

    private static IDisposable? retry;
    private static IDisposable? updateRetry;
    private static volatile CatalogSnapshot? catalog;
    private static bool started;
    private static bool stopping;
    internal static bool IsReplacing => FindSlot(MojanId)!.Replacing;
    internal static bool IsReplacingModule(string id) => FindSlot(id)?.Replacing == true;
    private static string Root => Path.Combine(AppIdentity.DataDir, "desktop-plugins");
    private static string BundlePath(Offer offer) => Path.Combine(Root, offer.Id + "-" + offer.Sha256 + ".zip");

    internal static event Action? Changed;
    internal static string? CatalogError => CurrentCatalog?.Error;
    internal static bool IsSignedIn => RemoteLink.DesktopPluginSession != null;
    private static CatalogSnapshot? CurrentCatalog => catalog is { } current && IsCurrentSession(current.Session) ? current : null;
    private static PluginSlot? FindIntegratedSlot(string id) => Array.Find(IntegratedSlots, slot => slot.Id == id);
    private static PluginSlot? FindSlot(string id) => FindIntegratedSlot(id) ?? InstalledModules.GetValueOrDefault(id);
    internal static bool OpensInRepository(string id) => FindIntegratedSlot(id) == null;
    internal static ISoulLinkDesktopPlugin? Mojan => GetActive(MojanId);
    internal static object? Activation => FindSlot(MojanId)!.CurrentPlugin;
    internal static ISoulLinkDesktopPlugin? GetActive(string id) => FindSlot(id)?.CurrentPlugin?.Bundle.Instance;

    internal static void Start()
    {
        if (started) return;
        started = true;
        RestoreModuleSlots();
        RemoteLink.Changed += AccountChanged;
        retry = TickHub.Register("桌面插件账号校验", 60, AccountChanged);
        AccountChanged();
    }

    internal static void Shutdown()
    {
        stopping = true;
        RemoteLink.Changed -= AccountChanged;
        retry?.Dispose();
        updateRetry?.Dispose();
        foreach (var slot in Slots) slot.Shutdown();
    }

    internal static System.Windows.FrameworkElement CreateMojanLobbyView(ISoulLinkDesktopPlugin plugin)
        => CreateModuleView(plugin);

    internal static System.Windows.FrameworkElement CreateModuleView(ISoulLinkDesktopPlugin plugin)
    {
        using var scope = AssemblyLoadContext.EnterContextualReflection(plugin.GetType().Assembly);
        return plugin.CreateLobbyView();
    }

    private static void RestoreModuleSlots()
    {
        if (!Directory.Exists(Root)) return;
        try
        {
            foreach (string path in Directory.EnumerateFiles(Root, "module-*.json"))
            {
                string id = Path.GetFileNameWithoutExtension(path)["module-".Length..];
                if (!IsPluginId(id) || !OpensInRepository(id)) continue;
                var slot = new PluginSlot(new(id, id));
                if (slot.HasInstalledModule) InstalledModules.TryAdd(id, slot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.AppendErrorLog("DesktopPlugins.RestoreModules", ex);
        }
    }

    private static void AccountChanged()
    {
        if (stopping || System.Windows.Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher) return;
        _ = dispatcher.InvokeAsync(() => _ = ReconcileAccountAsync());
    }

    private static async Task ReconcileAccountAsync()
    {
        if (stopping) return;
        await Changes.WaitAsync();
        try
        {
            if (stopping) return;
            var session = RemoteLink.DesktopPluginSession;
            if (session == null) catalog = null;
            else if (InstalledModules.Values.Any(slot => slot.WantsRestoration) &&
                (CurrentCatalog?.CheckedAt ?? DateTimeOffset.MinValue) < DateTimeOffset.UtcNow.AddSeconds(-50))
                await RefreshCatalogAsync(session, CancellationToken.None);
            foreach (var slot in Slots)
            {
                try { await slot.ReconcileAsync(session); }
                catch (Exception ex) { slot.ReportFailure(ex); }
            }
        }
        finally { ReleaseChange(); }
    }

    internal static IReadOnlyList<DesktopPluginInfo> Snapshot()
    {
        var offers = CurrentCatalog?.Offers;
        var modules = OrderedInstalledModules.Where(slot => slot.HasInstalledModule).ToArray();
        var rows = IntegratedSlots.Concat(modules)
            .Select(slot => slot.Snapshot(offers?.GetValueOrDefault(slot.Id))).ToList();
        if (offers == null) return rows;
        var displayed = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var offer in offers.Values.Where(offer => !displayed.Contains(offer.Id)))
            rows.Add(new PluginSlot(new(offer.Id, offer.Name)).Snapshot(offer, catalogOnly: true));
        return rows;
    }

    internal static async Task<IReadOnlyList<DesktopPluginInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var session = RemoteLink.DesktopPluginSession;
        if (session == null) return Snapshot();
        await Changes.WaitAsync(cancellationToken);
        try
        {
            await RefreshCatalogAsync(session, cancellationToken);
            if (!IsCurrentSession(session)) return Snapshot();
            foreach (var slot in InstalledModules.Values.Where(slot => slot.WantsRestoration))
                try { await slot.ReconcileAsync(session); }
                catch (Exception ex) { slot.ReportFailure(ex); }
            return Snapshot();
        }
        finally { ReleaseChange(); }
    }

    private static async Task RefreshCatalogAsync(object session, CancellationToken cancellationToken)
    {
        if (!IsCurrentSession(session)) return;
        try
        {
            var offers = await FetchCatalogAsync(cancellationToken);
            if (IsCurrentSession(session)) SetCatalog(session, offers);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (IsCurrentSession(session))
                catalog = new(session, CurrentCatalog?.Offers ?? new Dictionary<string, Offer>(), DateTimeOffset.UtcNow, UserMessage(ex));
        }
    }

    private static void SetCatalog(object session, IReadOnlyDictionary<string, Offer> offers)
    {
        catalog = new(session, offers, DateTimeOffset.UtcNow, offers.Count == 0 ? "当前服务器没有提供可用的插件。" : null);
    }

    internal static async Task ApplyAsync(string id, DesktopPluginAction action, CancellationToken cancellationToken)
    {
        await Changes.WaitAsync(cancellationToken);
        PluginSlot? slot = null;
        try
        {
            slot = FindSlot(id);
            if (slot == null && action == DesktopPluginAction.Download && CurrentCatalog?.Offers.GetValueOrDefault(id) is { } offer)
                slot = InstalledModules.GetOrAdd(id, new PluginSlot(new(id, offer.Name)));
            if (slot == null) throw new InvalidOperationException("当前仓库中没有此插件。");
            await slot.ApplyAsync(action, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            slot?.ReportFailure(ex);
            throw new InvalidOperationException(UserMessage(ex), ex);
        }
        finally
        {
            if (slot is { IsGeneric: true, HasInstalledModule: false }) InstalledModules.TryRemove(id, out _);
            ReleaseChange();
        }
    }

    private static void ReleaseChange()
    {
        try
        {
            if (!stopping && Slots.Any(slot => slot.HasPendingHotUpdate))
                updateRetry ??= TickHub.Register("桌面插件热更新", 3, () => _ = RetryUpdateAsync());
            else
            {
                updateRetry?.Dispose();
                updateRetry = null;
            }
        }
        finally { Changes.Release(); }
        Changed?.Invoke();
    }

    private static async Task RetryUpdateAsync()
    {
        if (stopping || !await Changes.WaitAsync(0)) return;
        try
        {
            foreach (var slot in Slots.Where(slot => slot.HasPendingHotUpdate))
            {
                try { await slot.RetryAsync(); }
                catch (Exception ex) { slot.ReportFailure(ex); }
            }
        }
        finally { ReleaseChange(); }
    }

    private static bool IsCurrentSession(object session)
        => !stopping && ReferenceEquals(session, RemoteLink.DesktopPluginSession);

    private sealed class PluginSlot(Definition definition)
    {
        private Settings? state;
        private Bundle? loaded;
        private volatile ActivePlugin? active;
        private string? error;
        internal string Id => definition.Id;
        internal bool IsGeneric => definition.EntryPoint == null;
        internal bool HasInstalledModule => ReadState().Installed != null;
        internal bool WantsRestoration => ReadState() is { Installed: not null, Enabled: true };
        internal bool Replacing { get; private set; }
        private string SettingsPath => Path.Combine(Root, (IsGeneric ? "module-" : "") + Id + ".json");
        internal ActivePlugin? CurrentPlugin => active is { } plugin && IsCurrentSession(plugin.Session) ? plugin : null;
        internal bool HasPendingHotUpdate => state is { Enabled: true, Pending: not null } && CurrentPlugin?.Bundle.Suspend != null;

        internal void Shutdown()
        {
            var plugin = active;
            active = null;
            if (plugin != null) _ = plugin.Bundle.Instance.StopAsync();
        }

        internal async Task ReconcileAsync(object? session)
        {
            if (session != null && !IsCurrentSession(session)) return;
            if (active is { } running && !ReferenceEquals(running.Session, session))
                await StopPluginAsync();
            var settings = ReadState();
            if (!settings.Enabled || session == null || stopping) return;
            if (IsGeneric && CurrentCatalog?.Offers.ContainsKey(Id) != true)
            {
                if (active != null) await StopPluginAsync();
                return;
            }
            if (active == null)
            {
                await RemoteLink.RefreshAccountAsync();
                if (Id == RouteUploadId && !await RouteModuleTransport.CanUploadAsync(CancellationToken.None))
                {
                    error = "此 SoulLink 账号尚未获得路线上传权限。";
                    return;
                }
                if (IsCurrentSession(session)) await EnsureEnabledAsync(settings, session);
            }
            else if (settings.Pending != null)
                await TrySwitchAsync(settings, session);
        }

        internal Task RetryAsync() => CurrentPlugin is { } plugin && ReadState() is { Enabled: true, Pending: not null } settings
            ? TrySwitchAsync(settings, plugin.Session) : Task.CompletedTask;

        internal DesktopPluginInfo Snapshot(Offer? available, bool catalogOnly = false)
        {
            var settings = catalogOnly ? new Settings(null, false) : ReadState();
            var running = CurrentPlugin?.Bundle;
            string? status = settings.Pending == null ? null : !settings.Enabled ? "新版会在启用时生效。"
                : running is { Suspend: null } ? "新版已下载。停用后重新启用插件即可切换。"
                : "正在等当前任务结束，空闲后会自动切换。";
            if (Id == RouteUploadId && IsSignedIn && available == null && status == null)
                status = "路线上传需由后台管理员单独授权。";
            if (IsGeneric && IsSignedIn && available == null && status == null)
                status = "当前账号的仓库中没有此插件。";
            bool compatible = available == null || IsCompatible(available);
            if (!compatible && available != null)
            {
                string minimum = $"仓库版本需要 SoulLink {available.MinimumHostVersion} 或更高版本。";
                status = status == null ? minimum : status + " " + minimum;
            }
            return new(Id, available?.Name ?? settings.Installed?.Name ?? definition.Name, available?.Version,
                (settings.Pending ?? settings.Installed)?.Version, settings.Enabled, running != null, running?.Offer.Version,
                settings.Pending != null, status, error, available?.MinimumHostVersion, compatible, !IsGeneric || available != null);
        }

        internal async Task ApplyAsync(DesktopPluginAction action, CancellationToken cancellationToken)
        {
            var settings = ReadState();
            var session = RemoteLink.DesktopPluginSession;
            switch (action)
            {
                case DesktopPluginAction.Download:
                case DesktopPluginAction.Update:
                    if (session == null) throw LoginRequired();
                    if (action == DesktopPluginAction.Download && settings.Installed != null) return;
                    if (action == DesktopPluginAction.Update && settings.Installed == null)
                        throw new InvalidOperationException("请先下载插件。");
                    var available = await FetchCatalogAsync(cancellationToken);
                    if (!IsCurrentSession(session)) throw LoginRequired();
                    SetCatalog(session, available);
                    var offer = available.GetValueOrDefault(Id)
                        ?? throw new InvalidOperationException("当前账号的仓库中没有此插件。");
                    if (!IsCompatible(offer))
                        throw new InvalidOperationException($"此插件需要 SoulLink {offer.MinimumHostVersion} 或更高版本。");
                    var current = settings.Pending ?? settings.Installed;
                    if (current != null && Version.Parse(current.Version) >= Version.Parse(offer.Version)) return;
                    await DownloadAsync(offer, cancellationToken);
                    if (!IsCurrentSession(session)) throw LoginRequired();
                    error = null;
                    if (settings.Installed == null)
                        WriteState(settings with { Installed = offer });
                    else
                    {
                        var staged = settings with { Pending = offer };
                        WriteState(staged);
                        if (staged.Enabled) await EnsureEnabledAsync(staged, session);
                    }
                    RemoveUnusedBundles();
                    break;
                case DesktopPluginAction.Enable:
                    if (session == null) throw LoginRequired();
                    if (settings.Installed == null) throw new InvalidOperationException("请先下载插件。");
                    await RemoteLink.RefreshAccountAsync(cancellationToken);
                    if (IsGeneric)
                    {
                        var currentOffers = await FetchCatalogAsync(cancellationToken);
                        if (!IsCurrentSession(session)) throw LoginRequired();
                        SetCatalog(session, currentOffers);
                        if (!currentOffers.ContainsKey(Id)) throw new InvalidOperationException("当前账号的仓库中没有此插件。");
                    }
                    if (Id == RouteUploadId && !await RouteModuleTransport.CanUploadAsync(cancellationToken))
                        throw new InvalidOperationException("此 SoulLink 账号尚未获得路线上传权限。");
                    if (!IsCurrentSession(session)) throw LoginRequired();
                    var enabled = settings with { Enabled = true };
                    WriteState(enabled);
                    await EnsureEnabledAsync(enabled, session);
                    break;
                case DesktopPluginAction.Disable:
                    WriteState(settings with { Enabled = false });
                    await StopPluginAsync();
                    error = null;
                    break;
                case DesktopPluginAction.Delete:
                    WriteState(new(null, false));
                    await StopPluginAsync();
                    loaded?.Context.Unload();
                    loaded = null;
                    RemoveUnusedBundles();
                    if (IsGeneric) DeleteModuleState();
                    error = null;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }

        private async Task EnsureEnabledAsync(Settings settings, object session)
        {
            if (settings.Pending != null) await TrySwitchAsync(settings, session);
            if (active == null && ReadState().Installed is { } offer && IsCurrentSession(session))
            {
                loaded = GetBundle(offer);
                active = await StartPluginAsync(loaded, session, checkView: IsGeneric);
                if (active != null) error = null;
            }
        }

        private async Task TrySwitchAsync(Settings settings, object session)
        {
            if (!IsCurrentSession(session) || settings.Pending is not { } offer) return;
            var previous = active;
            if (previous != null && previous.Bundle.Suspend?.Invoke() != true) return;

            Bundle? candidate = null;
            bool leavingOld = false;
            try
            {
                candidate = GetBundle(offer);
                if (!IsCurrentSession(session)) return;
                Replacing = previous != null;
                if (previous != null)
                {
                    leavingOld = true;
                    await StopPluginAsync();
                }
                var replacement = await StartPluginAsync(candidate, session, checkView: true);
                if (replacement == null) return;
                try
                {
                    WriteState(settings with { Installed = offer, Pending = null });
                }
                catch
                {
                    await candidate.Instance.StopAsync();
                    throw;
                }
                var retired = loaded;
                loaded = candidate;
                active = replacement;
                candidate = null;
                retired?.Context.Unload();
                error = null;
                RemoveUnusedBundles();
            }
            catch (Exception failure)
            {
                var reason = "新版插件无法启用，已保留原版本。";
                if (leavingOld && previous != null && IsCurrentSession(session))
                {
                    try
                    {
                        previous.Bundle.Resume?.Invoke();
                        active = await StartPluginAsync(previous.Bundle, session);
                    }
                    catch (Exception rollbackError)
                    {
                        App.AppendErrorLog("DesktopPlugins.Rollback", rollbackError);
                        reason = "新版启用失败，旧版已保留，但暂未恢复运行。";
                    }
                }
                try
                {
                    WriteState(settings with { Pending = null });
                    RemoveUnusedBundles();
                }
                catch (Exception cleanupError) { App.AppendErrorLog("DesktopPlugins.UpdateCleanup", cleanupError); }
                App.AppendErrorLog("DesktopPlugins.HotUpdate", failure);
                error = reason;
            }
            finally
            {
                if (candidate != null && !ReferenceEquals(candidate, loaded)) candidate.Context.Unload();
                if (!leavingOld) previous?.Bundle.Resume?.Invoke();
                Replacing = false;
            }
        }

        private Bundle GetBundle(Offer offer)
        {
            if (loaded != null && loaded.Offer == offer) return loaded;
            using var stream = ExtractPlugin(ReadBundle(offer));
            var context = new PluginLoadContext();
            try
            {
                var assembly = context.LoadFromStream(stream);
                using var scope = context.EnterContextualReflection();
                var type = definition.EntryPoint is { } entry
                    ? assembly.GetType(entry, throwOnError: true)!
                    : FindModuleType(assembly);
                if (Activator.CreateInstance(type) is not ISoulLinkDesktopPlugin plugin || plugin.Id != Id)
                    throw new InvalidDataException("插件与当前 SoulLink 版本不兼容。");
                var suspend = type.GetMethod("TrySuspendForUpdate", Type.EmptyTypes);
                var resume = type.GetMethod("ResumeAfterFailedUpdate", Type.EmptyTypes);
                if (suspend?.ReturnType == typeof(bool) && resume?.ReturnType == typeof(void))
                    return new(offer, context, plugin, suspend.CreateDelegate<Func<bool>>(plugin), resume.CreateDelegate<Action>(plugin));
                return new(offer, context, plugin, null, null);
            }
            catch
            {
                context.Unload();
                throw;
            }
        }

        private async Task<ActivePlugin?> StartPluginAsync(Bundle bundle, object session, bool checkView = false)
        {
            if (!IsCurrentSession(session)) return null;
            try
            {
                using var scope = bundle.Context.EnterContextualReflection();
                bundle.Instance.Start();
                if (checkView) _ = bundle.Instance.CreateLobbyView();
                if (IsCurrentSession(session)) return new(bundle, session);
            }
            catch
            {
                await bundle.Instance.StopAsync();
                throw;
            }
            await bundle.Instance.StopAsync();
            return null;
        }

        private async Task StopPluginAsync()
        {
            var plugin = active;
            active = null;
            Changed?.Invoke();
            if (plugin != null) await plugin.Bundle.Instance.StopAsync();
        }

        private Settings ReadState()
        {
            if (state != null) return state;
            try
            {
                if (!File.Exists(SettingsPath)) return state = new(null, false);
                using var source = File.OpenRead(SettingsPath);
                if (source.Length > CatalogLimit) throw new InvalidDataException("本地插件设置文件格式无效。");
                var result = JsonSerializer.Deserialize<Settings>(source, Json) ?? new(null, false);
                if (result.Installed is { } installed)
                {
                    ValidateStateOffer(installed);
                    if (result.Pending is { } pending) ValidateStateOffer(pending);
                }
                else if (result.Pending != null || result.Enabled)
                    throw new InvalidDataException("本地插件设置缺少已安装版本。");
                return state = result;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                ReportFailure(ex);
                return state = new(null, false);
            }
        }

        private void ValidateStateOffer(Offer offer)
        {
            if (offer.Id != Id) throw new InvalidDataException("本地插件设置与模块编号不匹配。");
            VerifyOffer(offer, requireCompatibility: false);
        }

        private void DeleteModuleState()
        {
            try { File.Delete(SettingsPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.AppendErrorLog("DesktopPlugins.StateCleanup", ex);
            }
        }

        private void WriteState(Settings next)
        {
            WriteAtomically(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(next, Json));
            state = next;
        }

        private void RemoveUnusedBundles()
        {
            var settings = ReadState();
            try { RemoveOutdatedBundles(settings.Installed, settings.Pending); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.AppendErrorLog("DesktopPlugins.BundleCleanup", ex);
            }
        }

        private void RemoveOutdatedBundles(Offer? keep, Offer? running)
        {
            if (!Directory.Exists(Root)) return;
            foreach (var path in Directory.EnumerateFiles(Root, Id + "-*.zip"))
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                if (stem.Length != Id.Length + 65 || !stem[(Id.Length + 1)..].All(Uri.IsHexDigit)) continue;
                if ((keep != null && path == BundlePath(keep)) || (running != null && path == BundlePath(running))) continue;
                File.Delete(path);
            }
        }

        internal void ReportFailure(Exception ex)
        {
            error = UserMessage(ex);
            App.AppendErrorLog("DesktopPlugins", ex);
        }
    }

    private static async Task<IReadOnlyDictionary<string, Offer>> FetchCatalogAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn) throw LoginRequired();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, RemoteLink.DesktopPluginAccountLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await RemoteLink.OpenDesktopPluginAsync(RepositoryPath + "catalog", timeout.Token).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(response, CatalogLimit, timeout.Token).ConfigureAwait(false);
        return ParseCatalog(bytes);
    }

    private static IReadOnlyDictionary<string, Offer> ParseCatalog(byte[] bytes)
    {
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, Json);
        if (catalog?.Plugins is not { Length: <= 32 }) throw new InvalidDataException("插件目录格式无效。");
        var offers = new Dictionary<string, Offer>(StringComparer.Ordinal);
        foreach (var offer in catalog.Plugins)
        {
            if (offer == null) throw new InvalidDataException("插件目录包含空条目。");
            VerifyOffer(offer, requireCompatibility: false);
            if (!offers.TryAdd(offer.Id, offer))
                throw new InvalidDataException("插件目录包含重复条目。");
        }
        return offers;
    }

    private static Type FindModuleType(Assembly assembly)
    {
        var candidates = assembly.GetExportedTypes().Where(type => type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
            && typeof(ISoulLinkDesktopPlugin).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : throw new InvalidDataException("插件包必须提供一个可加载的模块入口。");
    }

    private static async Task DownloadAsync(Offer offer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, RemoteLink.DesktopPluginAccountLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var response = await RemoteLink.OpenDesktopPluginAsync(offer.DownloadPath, timeout.Token).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(response, (int)offer.Size, timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        VerifyBundle(offer, bytes);
        using (ExtractPlugin(bytes)) { }
        WriteAtomically(BundlePath(offer), bytes);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("插件仓库返回的数据超出大小限制。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > maximum) throw new InvalidDataException("插件仓库返回的数据超出大小限制。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static bool IsValidVersion(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0 && parsed.ToString(3) == value)
        {
            version = parsed;
            return true;
        }
        version = new Version();
        return false;
    }

    private static bool IsPluginId(string? id)
        => id is { Length: > 0 and <= 64 } && id[0] is >= 'a' and <= 'z' &&
            id.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsCompatible(Offer offer)
        => Version.Parse(offer.MinimumHostVersion) <= Version.Parse(RemoteLink.ClientVersion);

    private static void VerifyOffer(Offer item, bool requireCompatibility = true)
    {
        if (!IsPluginId(item.Id) || item.Name is not { Length: > 0 and <= 64 } ||
            string.IsNullOrWhiteSpace(item.Name) || item.Name.Any(char.IsControl) ||
            !IsValidVersion(item.Version, out _) ||
            !IsValidVersion(item.MinimumHostVersion, out var minimum) ||
            item.DownloadPath != RepositoryPath + "packages/" + item.Id + "/" + item.Version ||
            item.Size is <= 0 or > PackageLimit || item.Sha256 is not { Length: 64 } ||
            !item.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || item.Signature is not { Length: 88 })
            throw new InvalidDataException("插件目录包含无效的发布信息。");
        var message = string.Join('\n', item.Id, item.Name, item.Version, item.MinimumHostVersion,
            item.Size.ToString(CultureInfo.InvariantCulture), item.Sha256, item.DownloadPath);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(SigningKey), out _);
        Span<byte> signature = stackalloc byte[64];
        if (!Convert.TryFromBase64String(item.Signature, signature, out int written) || written != signature.Length ||
            !key.VerifyData(Encoding.UTF8.GetBytes(message), signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("插件发布签名验证失败。");
        if (requireCompatibility && minimum > Version.Parse(RemoteLink.ClientVersion))
            throw new InvalidOperationException($"此插件需要 SoulLink {minimum.ToString(3)} 或更高版本。");
    }

    private static void VerifyBundle(Offer offer, byte[] bytes)
    {
        if (bytes.Length != offer.Size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(offer.Sha256)))
            throw new InvalidDataException("插件包校验失败。");
    }

    private static byte[] ReadBundle(Offer offer)
    {
        VerifyOffer(offer);
        using var source = File.OpenRead(BundlePath(offer));
        if (source.Length != offer.Size) throw new InvalidDataException("已安装的插件包大小不正确。");
        var bytes = new byte[(int)offer.Size];
        source.ReadExactly(bytes);
        VerifyBundle(offer, bytes);
        return bytes;
    }

    private static MemoryStream ExtractPlugin(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (zip.Entries.Count != 1 || zip.Entries[0].FullName != "plugin.dll" ||
            zip.Entries[0].Length is <= 0 or > PackageLimit)
            throw new InvalidDataException("插件包内容无效。");
        using var source = zip.Entries[0].Open();
        var dll = new byte[(int)zip.Entries[0].Length];
        source.ReadExactly(dll);
        if (source.ReadByte() != -1) throw new InvalidDataException("插件包内容超出声明大小。");
        return new MemoryStream(dll, writable: false);
    }

    private static void WriteAtomically(string target, byte[] bytes)
    {
        Directory.CreateDirectory(Root);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static InvalidOperationException LoginRequired() => new("请先登录 SoulLink 服务器。");
    private static string UserMessage(Exception ex) => ex switch
    {
        InvalidOperationException or InvalidDataException => ex.Message,
        HttpRequestException or OperationCanceledException => "无法连接 SoulLink 插件仓库，请检查服务器连接后重试。",
        _ => "插件操作未完成，请查看电脑端日志。"
    };

}
