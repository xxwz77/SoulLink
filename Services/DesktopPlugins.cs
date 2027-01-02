using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.ModuleSdk;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal enum DesktopPluginAction { Download, Delete, Enable, Disable, Update, Rollback }

internal sealed record DesktopPluginInfo(string Id, string Name, string? Version, string? InstalledVersion,
    bool Enabled, bool Running, string? RunningVersion, bool UpdatePending, string? StatusDetail, string? Error = null,
    string? MinimumHostVersion = null, bool Compatible = true, bool CanEnable = true,
    string? Category = null, string? Description = null, string? RollbackVersion = null, bool AllowsOffline = false,
    bool IsCommunity = false, string? Author = null, string? AuthorFingerprint = null,
    long? AvailablePackageSize = null, long? InstalledPackageSize = null)
{
    internal bool ManualOnly { get; init; }
}

internal sealed record DesktopPluginImportResult(DesktopPluginInfo Plugin, string Version);

internal sealed record DesktopGroupPage(string Id, string Name, ISoulLinkDesktopPlugin Plugin);
internal sealed record DesktopModuleGroup(string Id, string Name, DesktopGroupPage[] Pages);
internal sealed record DesktopModuleEntrance(string Id, string Name, string Slot, int Order);

internal static partial class DesktopPlugins
{
    internal const string PrimarySessionRemoteId = "primary-session-remote";
    internal const string MojanId = "mojan";
    internal const string CoopDogfoodId = "coop-dogfood";
    internal const string CoopClientSidecarName = CoopDogfoodId + CommunityModulePackage.OfflineExtension;
    internal const string RouteUpdateId = "route-update";
    internal const string RouteUploadId = "route-upload";
    internal const string BgiJsRepositoryId = "bgi-js-repository";
    internal const string GameArchiveId = "game-archive";
    internal const string BgiTaskEditId = "bgi-task-edit";

    private sealed record Definition(string Id, string Name, string? EntryPoint = null);
    private static readonly PluginSlot[] IntegratedSlots =
    [
        new(new(MojanId, "莫酱-联机狗粮", "SoulLink.Plugins.Mojan.MojanPlugin")),
        new(new(CoopDogfoodId, "SoulLink-联机狗粮", "SoulLink.Plugins.CoopDogfood.CoopDogfoodPlugin")),
        new(new(RouteUpdateId, "路线更新", "SoulLink.Plugins.RouteUpdate.RouteUpdatePlugin")),
        new(new(RouteUploadId, "路线上传", "SoulLink.Plugins.RouteUpload.RouteUploadPlugin")),
        new(new(BgiJsRepositoryId, "BGI JS 仓库", "SoulLink.Plugins.BgiJsRepository.BgiJsRepositoryPlugin"))
    ];
    private static readonly ConcurrentDictionary<string, PluginSlot> InstalledModules = new(StringComparer.Ordinal);
    private static IEnumerable<PluginSlot> Slots => IntegratedSlots.Concat(InstalledModules.Values);
    private static IEnumerable<PluginSlot> OrderedInstalledModules => InstalledModules.Values.OrderBy(slot => slot.Id, StringComparer.Ordinal);
    private const string RepositoryPath = CommunityModulePackage.RepositoryPath;
    private const string SigningKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2vchljk8KK+HWVDug18m/WK6ZiNDWFjzbNqG7+sAF26FhjfJFK3rFbos54RPffyJp8xO5zUvtrXAFvb0yOgevQ==";
    private const string CommunitySigningKey = SigningKey;
    internal static readonly string OfficialSigningFingerprint =
        Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(SigningKey)));
    internal static string CommunityPublicKey => CommunitySigningKey;
    internal static string OfficialPublicKey => SigningKey;
    private const int CatalogLimit = 64 * 1024;
    private const int PackageLimit = CommunityModulePackage.WorkerPackageLimit;
    private static readonly SemaphoreSlim Changes = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object OfflineActivation = new();

    private sealed record Offer(string Id, string Name, string Version, string MinimumHostVersion,
        long Size, string Sha256, string DownloadPath, string Signature, string? Category = null,
        string? Description = null, string? PresentationSignature = null, string? Format = null,
        string? Author = null, string? AuthorFingerprint = null, string? AuthorBindingSignature = null)
    {
        internal bool IsCommunity => Format == CommunityModulePackage.Format;
        // Manual releases have a separate signature domain. They never grant privileged worker or session bindings.
        internal bool IsManual => Format == CommunityModulePackage.ManualFormat;
        internal CommunityModulePackage.AuthorIdentity? AuthorIdentity => Author != null && AuthorFingerprint != null
            ? new(Author, AuthorFingerprint) : null;
        internal bool IsOfficial => Format == null && CommunityModulePackage.IsReservedId(Id);
    }
    private sealed record Catalog(Offer[] Plugins);
    private sealed record CatalogSnapshot(object Session, RepositoryOffers Repository, DateTimeOffset CheckedAt,
        string? Error)
    {
        internal IReadOnlyDictionary<string, Offer> Offers => Repository.Visible;
    }
    private sealed record Settings(Offer? Installed, bool Enabled, Offer? Pending = null, Offer? Previous = null,
        bool AllowsOffline = false, Offer? AuthorAnchor = null, string? SkippedAutoVersion = null,
        [property: JsonIgnore] object? PendingLocalSession = null);
    private sealed record Bundle(Offer Offer, PluginLoadContext? Context, ISoulLinkDesktopPlugin Instance,
        Func<bool>? Suspend, Action? Resume, string? PackageDirectory = null, IDisposable? PackageProof = null)
    {
        // 加载时读取一次。声明异常由模块加载流程处理，避免刷新侧栏时执行模块代码。
        internal string[]? PageModuleIds { get; } = Instance is IDesktopSidebarGroup group
            ? group.PageModuleIds.Distinct(StringComparer.Ordinal).ToArray() : null;

        internal void Unload()
        {
            Context?.Unload();
            PackageProof?.Dispose();
            if (PackageDirectory != null) RemoveCommunityDirectory(PackageDirectory);
        }
    }
    private sealed record ActivePlugin(Bundle Bundle, object Session);

    private enum AutoUpdateSource { Poll, RepositoryEvent, Startup }

    private sealed class AutoUpdateSchedule
    {
        private const long PollIntervalMs = 30 * 60 * 1_000;
        private const long MinimumCheckIntervalMs = 10 * 1_000;
        private readonly object gate = new();
        private string? latestRevision;
        private string? checkedRevision;
        private long nextPoll;
        private long nextEventCheck;

        internal bool ReceiveRevision(string? revision)
        {
            if (revision is not { Length: 64 } || revision.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                return false;
            lock (gate)
            {
                bool wasPending = latestRevision != checkedRevision;
                latestRevision = revision;
                return !wasPending && latestRevision != checkedRevision;
            }
        }

        internal bool HasPendingNotice(long? now)
        {
            lock (gate) return latestRevision != checkedRevision && (!now.HasValue || now.Value >= nextEventCheck);
        }

        internal void ResetPoll()
        {
            lock (gate) nextPoll = 0;
        }

        internal AutoUpdateSource? BeginCheck(long now)
        {
            lock (gate)
            {
                bool notified = latestRevision != checkedRevision && now >= nextEventCheck;
                if (!notified && now < nextPoll) return null;
                checkedRevision = latestRevision;
                nextPoll = now + PollIntervalMs;
                nextEventCheck = now + MinimumCheckIntervalMs;
                return notified ? AutoUpdateSource.RepositoryEvent : AutoUpdateSource.Poll;
            }
        }
    }

    private sealed class PluginLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly Assembly Host = typeof(ISoulLinkDesktopPlugin).Assembly;

        protected override Assembly? Load(AssemblyName name)
            => string.Equals(name.Name, Host.GetName().Name, StringComparison.Ordinal) ? Host : null;
    }

    private static IDisposable? retry;
    private static IDisposable? updateRetry;
    private static volatile CatalogSnapshot? catalog;
    private static object? lastReconciledSession;
    private static readonly ConditionalWeakTable<object, AutoUpdateSchedule> autoUpdateSchedules = new();
    private static int reconcileQueued;
    private static int startupUpdateWaiters;
    private static bool started;
    private static volatile bool stopping;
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
    internal static bool OpensInRepository(string id) => id != SoulLinkRdpModule.Id && FindIntegratedSlot(id) == null;
    internal static bool IsModuleRunning(string id) => GetActive(id) != null;
    // Install records can outlive the active session. Observe one slot and reject a switch mid-read.
    internal static bool IsModuleRunning(string id, bool requireManual) =>
        IsPluginId(id) && FindSlot(id) is { } slot && slot.CurrentPlugin is { } running &&
        (!requireManual || running.Bundle.Offer.IsManual) && slot.IsEnabledOffer(running.Bundle.Offer) &&
        ReferenceEquals(running, slot.CurrentPlugin);
    internal static bool IsModuleInstalled(string id, bool requireManual) =>
        IsPluginId(id) && FindSlot(id)?.InstalledOffer is { } installed && (!requireManual || installed.IsManual);
    internal static ISoulLinkDesktopPlugin? Mojan => GetActive(MojanId);
    internal static object? Activation => FindSlot(MojanId)!.CurrentPlugin;
    internal static ISoulLinkDesktopPlugin? GetActive(string id) => id == SoulLinkRdpModule.Id
        ? BuiltInRdp
        : FindSlot(id)?.CurrentPlugin?.Bundle.Instance;
    internal static IEnumerable<IDesktopLobbyTabs> ActiveLobbyTabs() =>
        Slots.Select(slot => slot.CurrentPlugin?.Bundle.Instance).OfType<IDesktopLobbyTabs>();
    internal static IEnumerable<ISoulLinkDesktopPlugin> ActiveServiceModules() =>
        Slots.Select(slot => slot.CurrentPlugin?.Bundle.Instance)
            .OfType<ISoulLinkDesktopPlugin>().Where(module => module is IServiceProvider);
    internal static DesktopPluginInfo? GetModuleInfo(string id) => FindSlot(id)?.Snapshot(CurrentCatalog?.Offers.GetValueOrDefault(id));
    internal static bool HasInstalledCoopClientModule => App.IsCoopClient && FindIntegratedSlot(CoopDogfoodId)!.HasInstalledModule;

    private static IEnumerable<DesktopModuleGroup> SidebarGroups()
    {
        foreach (var slot in OrderedInstalledModules)
        {
            if (slot.CurrentPlugin?.Bundle is not { PageModuleIds: { } ids, Offer: var owner } ||
                owner.AuthorFingerprint == null) continue;
            var pages = new List<DesktopGroupPage>();
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id) || !InstalledModules.TryGetValue(id, out var child) ||
                    child.CurrentPlugin?.Bundle is not { Offer: var offer, Instance: var plugin } ||
                    (plugin is IDesktopSidebarGroup && id != owner.Id) || offer.Category != owner.Category ||
                    offer.AuthorFingerprint != owner.AuthorFingerprint) continue;
                pages.Add(new(id, id == owner.Id ? offer.Name + "设置" : offer.Name, plugin));
            }
            yield return new(owner.Id, owner.Name, pages.ToArray());
        }
    }

    internal static DesktopModuleGroup? GroupFor(string id) =>
        SidebarGroups().FirstOrDefault(group => group.Id == id || group.Pages.Any(page => page.Id == id));

    internal static DesktopModuleEntrance[] ModuleEntrances()
    {
        // 已更新的分组也能承载仍声明旧侧栏入口的子模块。
        var grouped = SidebarGroups().SelectMany(group => group.Pages.Where(page => page.Id != group.Id))
            .Select(page => page.Id).ToHashSet(StringComparer.Ordinal);
        return OrderedInstalledModules.Select(slot => slot.CurrentPlugin?.Bundle)
            .Where(bundle => bundle?.Instance is IDesktopSidebarModule && !grouped.Contains(bundle.Offer.Id))
            .Select(bundle => Entrance(bundle!))
            .OrderBy(entry => entry.Order).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
    }

    internal static (string Id, string Name)[] SidebarModules() => ModuleEntrances()
        .Where(entry => entry.Slot.StartsWith("sidebar.", StringComparison.Ordinal))
        .Select(entry => (entry.Id, entry.Name)).ToArray();

    internal static bool HasExternalEntrance(string id) =>
        FindSlot(id) is { IsGeneric: true, CurrentPlugin.Bundle: { Instance: IDesktopSidebarModule } bundle } &&
        Entrance(bundle).Slot != ModuleUiSlots.Repository;

    internal static string? ConfiguredEntranceSlot(string id)
    {
        var slot = FindSlot(id);
        return slot?.CurrentPlugin?.Bundle is { Instance: IDesktopSidebarModule } running
            ? Entrance(running).Slot
            : slot?.ReadInstalledCommunityEntrance();
    }

    private static DesktopModuleEntrance Entrance(Bundle bundle)
    {
        var placement = (bundle.Instance as CommunityDesktopModule)?.UiPlacement;
        var slot = DesktopModuleEntries.UsesRepositoryCard(bundle.Offer.Id)
            ? ModuleUiSlots.Repository
            : placement?.Slot ?? ModuleUiSlots.SidebarBeforeCommand;
        return new(bundle.Offer.Id, bundle.Offer.Name, slot, placement?.Order ?? 0);
    }

    internal static void Start()
    {
        if (started) return;
        started = true;
        RestoreModuleSlots();
        _ = StartBuiltInRdpAsync();
        RemoteLink.Changed += AccountChanged;
        RemoteLink.DesktopPluginRepositoryChanged += OnRepositoryChanged;
        retry = TickHub.Register("桌面插件账号校验", 60, AccountChanged);
        StartDevModuleUpdates();
        AccountChanged();
    }

    internal static void Shutdown()
    {
        stopping = true;
        RemoteLink.Changed -= AccountChanged;
        RemoteLink.DesktopPluginRepositoryChanged -= OnRepositoryChanged;
        retry?.Dispose();
        updateRetry?.Dispose();
        StopDevModuleUpdates();
        _ = StopBuiltInRdpAsync();
        foreach (var slot in Slots) slot.Shutdown();
    }

    internal static System.Windows.FrameworkElement CreateMojanLobbyView(ISoulLinkDesktopPlugin plugin)
        => CreateModuleView(plugin);

    internal static System.Windows.FrameworkElement CreateModuleView(ISoulLinkDesktopPlugin plugin)
    {
        using var scope = plugin is CommunityDesktopModule
            ? default : AssemblyLoadContext.EnterContextualReflection(plugin.GetType().Assembly);
        var view = plugin.CreateLobbyView();
        if (System.Windows.Application.Current is { } app)
        {
            var defaults = new System.Windows.ResourceDictionary();
            if (app.TryFindResource("ModuleLabel") is System.Windows.Style label)
                defaults[typeof(System.Windows.Controls.Label)] = label;
            if (app.TryFindResource("ModuleListBox") is System.Windows.Style list)
                defaults[typeof(System.Windows.Controls.ListBox)] = list;
            if (defaults.Count > 0 && !view.Resources.MergedDictionaries.Any(existing =>
                existing.Count == defaults.Count && defaults.Keys.Cast<object>()
                    .All(key => existing.Contains(key) && ReferenceEquals(existing[key], defaults[key]))))
                view.Resources.MergedDictionaries.Insert(0, defaults);
        }
        return view;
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
        if (Interlocked.CompareExchange(ref reconcileQueued, 1, 0) != 0) return;
        _ = dispatcher.InvokeAsync(() => _ = ReconcileAccountAsync());
    }

    private static void OnRepositoryChanged(object session, string? revision)
    {
        if (IsCurrentSession(session) && autoUpdateSchedules.GetValue(session, static _ => new()).ReceiveRevision(revision) &&
            App.Config.Settings.AutoUpdateDesktopModules)
            AccountChanged();
    }

    private static bool HasPendingAutoUpdateNotice(long? now = null)
        => App.Config.Settings.AutoUpdateDesktopModules && RemoteLink.DesktopPluginSession is { } session &&
            autoUpdateSchedules.TryGetValue(session, out var schedule) && schedule.HasPendingNotice(now);

    internal static void AutoUpdateSettingChanged()
    {
        if (RemoteLink.DesktopPluginSession is { } session && autoUpdateSchedules.TryGetValue(session, out var schedule))
            schedule.ResetPoll();
        if (App.Config.Settings.AutoUpdateDesktopModules) AccountChanged();
    }

    internal static bool IsAutoUpdateSelected(string id) => App.Config.Settings.AutoUpdateDesktopModules &&
        FindSlot(id)?.InstalledOffer?.IsManual != true &&
        (App.Config.Settings.AutoUpdateDesktopModuleIds?.Contains(id, StringComparer.Ordinal) ?? true);

    internal static async Task UpdateSelectedAtStartupAsync(CancellationToken ct)
    {
        if (!started || stopping || !HasSelectedAutoUpdates()) return;
        ct.ThrowIfCancellationRequested();
        startupUpdateWaiters++;
        try
        {
            // A hand-off that has already started must finish or roll back on the WPF dispatcher.
            await UpdateSelectedAtStartupCoreAsync(ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            if (--startupUpdateWaiters == 0) AccountChanged();
        }
    }

    private static bool HasSelectedAutoUpdates() => App.Config.Settings.AutoUpdateDesktopModules &&
        Slots.Any(slot => IsAutoUpdateSelected(slot.Id) && slot.HasInstalledModule);

    private static async Task UpdateSelectedAtStartupCoreAsync(CancellationToken ct)
    {
        try
        {
            if (RemoteLink.DesktopPluginSession == null)
            {
                // Give an asynchronous saved sign-in a short head start. Later sign-ins use normal reconciliation.
                using var accountWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                accountWait.CancelAfter(TimeSpan.FromSeconds(2));
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnAccountChanged()
                {
                    if (RemoteLink.DesktopPluginSession != null) ready.TrySetResult();
                }
                RemoteLink.Changed += OnAccountChanged;
                try
                {
                    OnAccountChanged();
                    await ready.Task.WaitAsync(accountWait.Token);
                }
                catch (OperationCanceledException) when (accountWait.IsCancellationRequested) { return; }
                finally { RemoteLink.Changed -= OnAccountChanged; }
            }

            await Changes.WaitAsync(ct);
            bool notify = false;
            try
            {
                if (stopping || RemoteLink.DesktopPluginSession is not { } session || !HasSelectedAutoUpdates()) return;
                if (!ReferenceEquals(lastReconciledSession, session) && await ReconcileSlotsAsync(session))
                    NotifyChanged();
                notify = await CheckForAutoUpdatesAsync(session, ct, startup: true);
            }
            finally { ReleaseChange(notify); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { App.AppendErrorLog("DesktopPlugins.StartupUpdate", ex); }
    }

    private static async Task ReconcileAccountAsync()
    {
        if (stopping) return;
        await Changes.WaitAsync();
        Interlocked.Exchange(ref reconcileQueued, 0);
        bool notify = false;
        try
        {
            if (stopping) return;
            var session = RemoteLink.DesktopPluginSession;
            // Make installed modules available while repository I/O is still in progress.
            if (await ReconcileSlotsAsync(session)) NotifyChanged();
            if (session != null && startupUpdateWaiters == 0)
                notify = await CheckForAutoUpdatesAsync(session);
        }
        finally { ReleaseChange(notify); }
    }

    private static async Task<bool> ReconcileSlotsAsync(object? session)
    {
        bool notify = !ReferenceEquals(lastReconciledSession, session);
        lastReconciledSession = session;
        if (session == null) catalog = null;
        foreach (var slot in Slots)
        {
            var before = slot.ObservedState;
            try { await slot.ReconcileAsync(session); }
            catch (Exception ex) { slot.ReportFailure(ex); }
            notify |= before != slot.ObservedState;
        }
        return notify;
    }

    private static async Task<bool> CheckForAutoUpdatesAsync(object session, CancellationToken ct = default,
        bool startup = false)
    {
        if (!App.Config.Settings.AutoUpdateDesktopModules || !IsCurrentSession(session)) return false;
        var installed = Slots.Where(slot => slot.HasInstalledModule && IsAutoUpdateSelected(slot.Id)).ToArray();
        if (installed.Length == 0) return false;
        ct.ThrowIfCancellationRequested();
        var schedule = autoUpdateSchedules.GetValue(session, static _ => new());
        if (schedule.BeginCheck(Environment.TickCount64) is not { } source) return false;
        if (startup) source = AutoUpdateSource.Startup;

        try
        {
            await RefreshCatalogAsync(session, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentSession(session)) return false;
            if (CurrentCatalog is not { Error: null } current)
            {
                ApplicationLog.Write("app", $"[DesktopPlugins.AutoUpdate] source={source} catalog=unavailable selected={installed.Length}");
                return true;
            }

            int failures = 0;
            foreach (var slot in installed)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCurrentSession(session)) break;
                if (!IsAutoUpdateSelected(slot.Id)) continue;
                if (!current.Repository.Published.TryGetValue(slot.Id, out var offer)) continue;
                try { await slot.AutoUpdateAsync(offer, session, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { failures++; slot.ReportFailure(ex); }
            }
            if (IsCurrentSession(session))
                ApplicationLog.Write("app", $"[DesktopPlugins.AutoUpdate] source={source} catalog=checked selected={installed.Length} errors={failures}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Leave the repository eligible for the next regular check.
            schedule.ResetPoll();
        }
        return true;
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
            foreach (var slot in InstalledModules.Values.Where(slot => slot.WantsRestoration))
                try { await slot.ReconcileAsync(session); }
                catch (Exception ex) { slot.ReportFailure(ex); }
            await RefreshCatalogAsync(session, cancellationToken);
            return Snapshot();
        }
        finally { ReleaseChange(); }
    }

    internal static async Task<DesktopModuleChangelog?> GetChangelogAsync(string moduleId,
        CancellationToken cancellationToken, bool repositoryVersion = false)
    {
        Offer? offer;
        CatalogSnapshot? repository;
        bool isInstalled;
        await Changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var installed = FindSlot(moduleId)?.InstalledOffer;
            repository = CurrentCatalog;
            offer = repositoryVersion ? repository?.Offers.GetValueOrDefault(moduleId)
                : installed ?? repository?.Offers.GetValueOrDefault(moduleId);
            isInstalled = offer != null && offer == installed;
        }
        finally { Changes.Release(); }
        if (offer == null) return null;
        var preview = repository?.Repository.PreviewFor(offer);

        var local = await Task.Run(() =>
        {
            if (!isInstalled && !File.Exists(BundlePath(offer))) return null;
            return ReadChangelog(offer, ReadBundle(offer, requireCompatibility: false), isInstalled);
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (local != null)
            return isInstalled || repository != null && IsCurrentSession(repository.Session) &&
                CanReadRepositoryOffer(offer, preview) ? local : null;
        if (offer.IsManual || repository == null || !IsCurrentSession(repository.Session)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, RemoteLink.DesktopPluginAccountLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        VerifyOffer(offer, requireCompatibility: false);
        byte[] bytes = await ReadRepositoryPackageAsync(offer, preview, timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        VerifyBundle(offer, bytes);
        var changelog = ReadChangelog(offer, bytes, isInstalled: false);
        timeout.Token.ThrowIfCancellationRequested();
        return IsCurrentSession(repository.Session) && CanReadRepositoryOffer(offer, preview) ? changelog : null;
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
                catalog = new(session, new(CurrentCatalog?.Repository.Published ?? new Dictionary<string, Offer>()),
                    DateTimeOffset.UtcNow, UserMessage(ex));
        }
    }

    private static void SetCatalog(object session, RepositoryOffers offers)
    {
        catalog = new(session, offers, DateTimeOffset.UtcNow, offers.Published.Count == 0 ? "当前服务器没有提供可用的插件。" : null);
    }

    // Dependency selection stays with the requesting module. Only the active, signed
    // official instance can request another signed module from the same publisher.
    internal static async Task EnsureOfficialDependencyAsync(ISoulLinkDesktopPlugin requester, string id,
        Version minimum, Action check, CancellationToken token)
    {
        check();
        if (!IsPluginId(id) || id == requester.Id || id == SoulLinkRdpModule.Id ||
            FindSlot(requester.Id)?.CurrentPlugin is not { } source ||
            !ReferenceEquals(source.Bundle.Instance, requester) ||
            source.Bundle.Offer is not { IsOfficial: true, Author: "SoulLink", AuthorIdentity: { } publisher })
            throw new UnauthorizedAccessException();
        var session = RemoteLink.DesktopPluginSession ?? throw LoginRequired();
        await Changes.WaitAsync(token);
        PluginSlot? slot = null;
        try
        {
            check();
            if (!IsCurrentSession(session)) throw LoginRequired();
            slot = FindSlot(id);
            if (slot == null || slot.InstalledOffer == null)
            {
                var catalog = await FetchCatalogAsync(token);
                check();
                if (!IsCurrentSession(session)) throw LoginRequired();
                var offered = catalog.Published.GetValueOrDefault(id);
                if (offered is not { IsOfficial: true } || offered.AuthorIdentity != publisher ||
                    !IsCompatible(offered) || Version.Parse(offered.Version) < minimum)
                    throw new InvalidOperationException("模块仓库暂时没有满足要求的正式版本。");
                SetCatalog(session, catalog);
                slot ??= InstalledModules.GetOrAdd(id, new PluginSlot(new(id, offered.Name)));
                await slot.EnsureDependencyAsync(minimum, publisher, session, check, token, offered);
            }
            else await slot.EnsureDependencyAsync(minimum, publisher, session, check, token, null);
            check();
            if (!IsCurrentSession(session)) throw LoginRequired();
        }
        finally
        {
            if (slot is { IsGeneric: true, HasInstalledModule: false }) InstalledModules.TryRemove(id, out _);
            ReleaseChange();
        }
    }

    internal static async Task ApplyAsync(string id, DesktopPluginAction action, CancellationToken cancellationToken)
    {
        if (id == SoulLinkRdpModule.Id)
            throw new InvalidOperationException("SoulLink RDP 已随主程序提供，请在远程控制中选择。");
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

    internal static async Task<DesktopPluginImportResult> ImportAsync(string path, CancellationToken cancellationToken)
    {
        var session = RemoteLink.DesktopPluginSession;
        (Offer Offer, byte[] Bytes) package;
        try
        {
            package = await Task.Run(() => ReadOfflinePackageAsync(path, cancellationToken), cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("离线包的发布信息格式无效。", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法读取离线模块包，请检查文件是否完整、可读。", ex);
        }

        await Changes.WaitAsync(cancellationToken);
        var offer = package.Offer;
        PluginSlot? slot = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopping) throw new InvalidOperationException("SoulLink 正在退出，请重启后再导入模块。");
            slot = InstalledModules.GetOrAdd(offer.Id, _ => new PluginSlot(new(offer.Id, offer.Name)));
            if (offer.IsManual)
            {
                if (session == null || !IsCurrentSession(session)) throw LoginRequired();
                await slot.ImportManualAsync(offer, package.Bytes, session);
            }
            else await slot.ImportAsync(offer, package.Bytes);
            return new(slot.Snapshot(available: null), offer.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.AppendErrorLog("DesktopPlugins.Import", ex);
            throw new InvalidOperationException(UserMessage(ex), ex);
        }
        finally
        {
            if (slot is { HasInstalledModule: false }) InstalledModules.TryRemove(offer.Id, out _);
            ReleaseChange();
        }
    }

    internal static async Task<DesktopPluginImportResult> ImportCoopClientPackageAsync(string path, bool ignoreOlder,
        CancellationToken ct)
    {
        if (!App.IsCoopClient || !App.CoopClientAuthorized || RemoteLink.DesktopPluginSession is not { } session)
            throw LoginRequired();
        if (!string.Equals(Path.GetExtension(path), CommunityModulePackage.OfflineExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择 .soullink-module 文件。");
        (Offer Offer, byte[] Bytes) package;
        try
        {
            package = await Task.Run(() => ReadOfflinePackageAsync(path, ct, officialCoop: true), ct);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException(error.Message, error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("无法读取联机狗粮模块包，请检查文件是否完整、可读。", error);
        }

        await Changes.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!App.CoopClientAuthorized || !IsCurrentSession(session)) throw LoginRequired();
            var slot = FindIntegratedSlot(CoopDogfoodId)!;
            await slot.ImportOfficialCoopAsync(package.Offer, package.Bytes, session, ignoreOlder);
            return new(slot.Snapshot(available: null), package.Offer.Version);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            App.AppendErrorLog("DesktopPlugins.ImportCoopClient", error);
            throw new InvalidOperationException(UserMessage(error), error);
        }
        finally { ReleaseChange(); }
    }

    private static void ReleaseChange(bool notify = true)
    {
        try
        {
            if (!stopping && (Slots.Any(slot => slot.HasPendingHotUpdate) || HasPendingAutoUpdateNotice()))
                updateRetry ??= TickHub.Register("桌面插件热更新", 3, () => _ = RetryUpdateAsync());
            else
            {
                updateRetry?.Dispose();
                updateRetry = null;
            }
        }
        finally { Changes.Release(); }
        if (notify) NotifyChanged();
    }

    private static void NotifyChanged()
    {
        if (Changed is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { App.AppendErrorLog("DesktopPlugins.Notify", ex); }
        }
    }

    internal static void CommunityRuntimeChanged(CommunityDesktopModule module)
    {
        if (stopping || System.Windows.Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher) return;
        _ = dispatcher.InvokeAsync(() =>
        {
            if (FindSlot(module.Id)?.OwnsActivation(module) == true) NotifyChanged();
        });
    }

    private static async Task RetryUpdateAsync()
    {
        if (stopping) return;
        if (HasPendingAutoUpdateNotice(Environment.TickCount64)) AccountChanged();
        if (!await Changes.WaitAsync(0)) return;
        bool notify = false;
        try
        {
            foreach (var slot in Slots.Where(slot => slot.HasPendingHotUpdate))
            {
                var before = slot.ObservedState;
                try { await slot.RetryAsync(); }
                catch (Exception ex) { slot.ReportFailure(ex); }
                notify |= before != slot.ObservedState;
            }
        }
        finally { ReleaseChange(notify); }
    }

    private static bool IsCurrentSession(object session)
        => !stopping && ReferenceEquals(session, RemoteLink.DesktopPluginSession);

    private static bool IsCurrentActivation(object session)
        => ReferenceEquals(session, OfflineActivation) ? !stopping : IsCurrentSession(session);

    static partial void StartDevModuleUpdates();
    static partial void StopDevModuleUpdates();

    private sealed partial class PluginSlot(Definition definition)
    {
        private volatile Settings? state;
        private Bundle? loaded;
        private volatile ActivePlugin? active;
        private string? error;
        private Offer? failedAutoUpdate;
        internal (object? Running, object? Settings, string? Error) ObservedState => (active, state, error);
        internal string Id => definition.Id;
        internal bool IsGeneric => definition.EntryPoint == null;
        internal bool HasInstalledModule => ReadState().Installed != null;
        internal Offer? InstalledOffer => ReadState().Installed;
        internal bool IsEnabledOffer(Offer offer) =>
            state is { Enabled: true, Installed: { } installed } && installed == offer;
        internal Offer? KnownAuthor => GetKnownAuthor(ReadState());
        internal bool WantsRestoration => ReadState() is { Installed: not null, Enabled: true };
        internal bool Replacing { get; private set; }
        private string SettingsPath => Path.Combine(Root, (IsGeneric ? "module-" : "") + Id + ".json");
        internal ActivePlugin? CurrentPlugin => active is { } plugin && IsCurrentActivation(plugin.Session) &&
            plugin.Bundle.Instance is not CommunityDesktopModule { IsRunning: false } ? plugin : null;
        internal bool OwnsActivation(CommunityDesktopModule module) => active is { } plugin &&
            ReferenceEquals(plugin.Bundle.Instance, module) && IsCurrentActivation(plugin.Session);
        internal bool HasPendingHotUpdate => state is { Enabled: true, Pending: not null } && CurrentPlugin != null;

        internal void Shutdown()
        {
            var plugin = active;
            active = null;
            if (plugin?.Bundle is { Offer.IsCommunity: true } community)
                _ = ReleaseCommunityBundleAsync(community);
            else if (loaded?.PackageProof is VerifiedSessionWorker)
            {
                if (plugin != null) _ = plugin.Bundle.Instance.StopAsync();
                loaded.Unload();
                loaded = null;
            }
            else if (plugin != null)
                _ = plugin.Bundle.Instance.StopAsync();
        }

        internal async Task ReconcileAsync(object? session)
        {
            var settings = DiscardExpiredLocalUpdate(ReadState());
            if (settings.AllowsOffline) session = OfflineActivation;
            if (session != null && !IsCurrentActivation(session)) return;
            if (active is { } running && !ReferenceEquals(running.Session, session))
                await StopAndUnloadAsync();
            if (!settings.Enabled || session == null || stopping) return;
            if (active == null)
            {
                if (IsCurrentActivation(session)) await EnsureEnabledAsync(settings, session);
            }
            else if (settings.Pending != null)
                await TrySwitchAsync(settings, session);
        }

        internal Task RetryAsync() => CurrentPlugin is { } plugin && ReadState() is { Enabled: true, Pending: not null } settings
            ? TrySwitchAsync(settings, plugin.Session) : Task.CompletedTask;

        internal DesktopPluginInfo Snapshot(Offer? available, bool catalogOnly = false)
        {
            var settings = catalogOnly ? new Settings(null, false) : ReadState();
            if (settings.Installed?.IsManual == true) available = null;
            var running = CurrentPlugin?.Bundle;
            string? runtimeFailure = active is { Bundle.Instance: CommunityDesktopModule community } plugin &&
                IsCurrentActivation(plugin.Session) ? community.RuntimeFailure : null;
            string? status = settings.Pending == null ? null : !settings.Enabled ? "新版会在启用时生效。"
                : settings.Pending.IsCommunity ? "正在验证新版能否启动。"
                : running?.Suspend == null ? "新版已下载，正在切换。"
                : "当前连接或任务结束后将自动切换新版。";
            if (Id == RouteUploadId && IsSignedIn && available == null && settings.Installed == null && status == null)
                status = "路线上传需由后台管理员单独授权。";
            if (IsGeneric && IsSignedIn && available == null && settings.Installed == null && status == null)
                status = "当前账号的仓库中没有此插件。";
            bool compatible = available == null || IsCompatible(available);
            if (!compatible && available != null)
            {
                string minimum = $"仓库版本需要 SoulLink {available.MinimumHostVersion} 或更高版本。";
                status = status == null ? minimum : status + " " + minimum;
            }
            var installed = settings.Pending ?? settings.Installed;
            var presentation = settings.Installed?.IsCommunity == true ? installed : available ?? installed;
            bool canEnable = settings.Installed is { } existing &&
                (IsCompatible(existing) || settings.Pending is { } candidate && IsCompatible(candidate));
            if (!canEnable && installed != null)
            {
                string minimum = $"已安装模块需要 SoulLink {installed.MinimumHostVersion} 或更高版本。";
                status = status == null ? minimum : status + " " + minimum;
            }
            return new(Id, presentation?.Name ?? definition.Name, available?.Version,
                installed?.Version, settings.Enabled, running != null, running?.Offer.Version,
                settings.Pending != null, status, runtimeFailure ?? error, available?.MinimumHostVersion, compatible, canEnable,
                presentation?.Category, presentation?.Description, settings.Previous?.Version, settings.AllowsOffline,
                (running?.Offer ?? settings.Installed ?? available)?.IsCommunity == true,
                presentation?.Author ?? (presentation?.IsOfficial == true ? "SoulLink" : null),
                presentation?.AuthorFingerprint ?? (presentation?.IsOfficial == true ? OfficialSigningFingerprint : null),
                available?.Size, installed?.Size) { ManualOnly = settings.Installed?.IsManual == true };
        }

        internal string? ReadInstalledCommunityEntrance()
        {
            if (ReadState().Installed is not { IsCommunity: true } offer) return null;
            try
            {
                // The package digest authenticates the manifest. This query reads only its declared placement.
                using var zip = new ZipArchive(new MemoryStream(ReadBundle(offer, requireCompatibility: false)), ZipArchiveMode.Read);
                if (zip.GetEntry(ModulePackageManifest.FileName) is not { Length: > 0 and <= ModulePackageManifest.MaximumBytes } entry)
                    return null;
                using var source = entry.Open();
                var manifest = ModulePackageManifest.Read(source);
                return manifest.Id == offer.Id && manifest.Version == offer.Version
                    ? manifest.UiPlacement?.Slot ?? ModuleUiSlots.SidebarBeforeCommand
                    : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        internal async Task ApplyAsync(DesktopPluginAction action, CancellationToken cancellationToken)
        {
            var settings = ReadState();
            var session = RemoteLink.DesktopPluginSession;
            var activation = settings.AllowsOffline ? OfflineActivation : session;
            switch (action)
            {
                case DesktopPluginAction.Download:
                case DesktopPluginAction.Update:
                    if (settings.Installed?.IsManual == true)
                        throw new InvalidOperationException("此模块只能从文件导入新版本。");
                    if (session == null) throw LoginRequired();
                    if (action == DesktopPluginAction.Download && settings.Installed != null) return;
                    if (action == DesktopPluginAction.Update && settings.Installed == null)
                        throw new InvalidOperationException("请先下载插件。");
                    var available = await FetchCatalogAsync(cancellationToken);
                    if (!IsCurrentSession(session)) throw LoginRequired();
                    SetCatalog(session, available);
                    var offer = available.Visible.GetValueOrDefault(Id)
                        ?? throw new InvalidOperationException("当前账号的仓库中没有此插件。");
                    await DownloadAndInstallAsync(settings, offer, available.PreviewFor(offer), session, cancellationToken);
                    break;
                case DesktopPluginAction.Enable:
                    if (activation == null || !IsCurrentActivation(activation)) throw LoginRequired();
                    if (settings.Installed == null) throw new InvalidOperationException("请先下载插件。");
                    await EnableAsync(settings, activation);
                    break;
                case DesktopPluginAction.Disable:
                    WriteState(settings with { Enabled = false });
                    await StopAndUnloadAsync();
                    error = null;
                    break;
                case DesktopPluginAction.Delete:
                    WriteState(new(null, false));
                    await StopAndUnloadAsync();
                    RemoveUnusedBundles();
                    if (IsGeneric) DeleteModuleState();
                    error = null;
                    break;
                case DesktopPluginAction.Rollback:
                    if (activation == null || !IsCurrentActivation(activation)) throw LoginRequired();
                    if (settings.Previous is not { } previous)
                        throw new InvalidOperationException("本地没有可回退的版本。");
                    if (settings.Enabled)
                    {
                        if (previous.IsCommunity)
                            await TrySwitchCommunityAsync(settings, previous, activation, rollback: true);
                        else
                            await TrySwitchAsync(settings, activation, rollbackOffer: previous);
                    }
                    else
                    {
                        var bytes = ReadBundle(previous);
                        if (previous.IsCommunity) InspectCommunityPackage(previous, bytes);
                        else if (previous.AuthorIdentity != null) using (ExtractPlugin(previous, bytes)) { }
                        WriteState(settings with
                        {
                            Installed = previous, Pending = null, Previous = null,
                            SkippedAutoVersion = settings.Installed?.Version
                        });
                        error = null;
                        RemoveUnusedBundles();
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }

        internal async Task EnsureDependencyAsync(Version minimum, CommunityModulePackage.AuthorIdentity publisher,
            object session, Action check, CancellationToken token, Offer? offered)
        {
            bool Matches(Offer? o) => o is { IsOfficial: true } && o.AuthorIdentity == publisher &&
                IsCompatible(o) && Version.Parse(o.Version) >= minimum;
            var settings = ReadState();
            if (settings.Installed is { } installed && (!installed.IsOfficial || installed.AuthorIdentity != publisher))
                throw new InvalidDataException("已安装的依赖模块作者不匹配。");
            if (settings.Pending is { } pending && !Matches(pending))
                throw new InvalidOperationException("依赖模块有未完成的更新。");
            if (settings.Pending == null && !Matches(settings.Installed))
            {
                if (offered == null)
                {
                    var current = await FetchCatalogAsync(token);
                    check();
                    if (!IsCurrentSession(session)) throw LoginRequired();
                    SetCatalog(session, current);
                    offered = current.Published.GetValueOrDefault(Id);
                }
                if (offered == null || !Matches(offered) || settings.SkippedAutoVersion == offered.Version)
                    throw new InvalidOperationException("模块仓库暂无可自动安装的兼容版本。");
                await DownloadAndInstallAsync(settings, offered, null, session, token);
                check();
                if (!IsCurrentSession(session)) throw LoginRequired();
                settings = ReadState();
            }
            if (!Matches(settings.Pending ?? settings.Installed))
                throw new InvalidOperationException("未能切换到需要的模块版本。");
            if (!settings.Enabled || CurrentPlugin == null)
                await EnableAsync(settings, settings.AllowsOffline ? OfflineActivation : session);
            if (!Matches(CurrentPlugin?.Bundle.Offer))
                throw new InvalidOperationException("依赖模块尚未就绪，正在使用的版本会在空闲时切换。");
        }

        internal async Task AutoUpdateAsync(Offer offer, object session, CancellationToken cancellationToken)
        {
            var settings = ReadState();
            var current = settings.Pending ?? settings.Installed;
            if (current == null || current.IsManual || offer.IsManual || settings.Pending != null || current.IsCommunity != offer.IsCommunity
                || !IsCompatible(offer) || failedAutoUpdate == offer || settings.SkippedAutoVersion == offer.Version
                || Version.Parse(current.Version) >= Version.Parse(offer.Version)) return;

            await DownloadAndInstallAsync(settings, offer, preview: null, session, cancellationToken, automatic: true);
        }

        private async Task DownloadAndInstallAsync(Settings settings, Offer offer, BundledOffer? preview,
            object session, CancellationToken cancellationToken, bool automatic = false)
        {
            if (!IsCompatible(offer))
                throw new InvalidOperationException($"此插件需要 SoulLink {offer.MinimumHostVersion} 或更高版本。");
            var current = settings.Pending ?? settings.Installed;
            if (offer.IsManual || current?.IsManual == true || current != null && current.IsCommunity != offer.IsCommunity)
                throw new InvalidDataException("该发布与已安装模块的包格式不同。");
            if (current != null && Version.Parse(current.Version) >= Version.Parse(offer.Version)) return;
            ValidateAuthorForInstall(offer, settings);
            await DownloadAsync(offer, preview, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !IsCurrentSession(session) || automatic && !IsAutoUpdateSelected(Id))
            {
                try { RemoveUnusedBundles(); }
                catch (Exception ex) { App.AppendErrorLog("DesktopPlugins.UpdateCleanup", ex); }
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentSession(session)) throw LoginRequired();
                return;
            }
            await InstallAsync(settings, offer, settings.AllowsOffline ? OfflineActivation : session);
        }

        internal async Task ImportAsync(Offer offer, byte[] bytes)
        {
            if (!offer.IsCommunity) throw new InvalidDataException("此导入方式仅支持社区模块。");
            var settings = ReadState();
            ValidateAuthorForInstall(offer, settings);
            var current = settings.Pending ?? settings.Installed;
            bool isNew = true;
            if (current != null)
            {
                if (!current.IsCommunity)
                    throw new InvalidDataException("该发布与已安装模块的包格式不同。");
                int comparison = Version.Parse(offer.Version).CompareTo(Version.Parse(current.Version));
                if (comparison < 0)
                    throw new InvalidOperationException($"已安装版本为 {current.Version}，请导入相同或更高版本。");
                if (comparison == 0 && current.Sha256 != offer.Sha256)
                    throw new InvalidDataException("该版本与本机已有的模块包不同，请使用更高版本的发布包。");
                isNew = comparison > 0;
            }

            try
            {
                WriteAtomically(BundlePath(offer), bytes);
                var local = settings with { AllowsOffline = true };
                if (isNew)
                    await InstallAsync(local, offer, OfflineActivation);
                else
                {
                    if (!settings.AllowsOffline) WriteState(local);
                    if (local.Enabled && active == null) await EnsureEnabledAsync(local, OfflineActivation);
                }
            }
            catch
            {
                RemoveUnusedBundles();
                throw;
            }
            finally
            {
                if (ReadState().AllowsOffline && active is { } running && !ReferenceEquals(running.Session, OfflineActivation))
                    active = running with { Session = OfflineActivation };
            }
        }

        internal async Task ImportManualAsync(Offer offer, byte[] bytes, object session)
        {
            var settings = DiscardExpiredLocalUpdate(ReadState());
            if (!offer.IsManual || !IsGeneric || offer.Id != Id || settings.AllowsOffline ||
                settings.Installed is { IsManual: false } ||
                settings.Installed == null && File.Exists(SettingsPath))
                throw new InvalidDataException("已有模块的格式或安装记录与手动发布不符。");
            ValidateAuthorForInstall(offer, settings);
            var current = settings.Pending ?? settings.Installed;
            if (current != null)
            {
                int comparison = Version.Parse(offer.Version).CompareTo(Version.Parse(current.Version));
                if (comparison < 0)
                    throw new InvalidOperationException($"已安装或暂存版本为 {current.Version}，请导入相同或更高版本。");
                if (comparison == 0 && current.Sha256 != offer.Sha256)
                    throw new InvalidDataException("同版本模块内容不一致，已停止导入。");
            }

            if (!IsCurrentSession(session) || active is { } running && !ReferenceEquals(running.Session, session))
                throw LoginRequired();
            try
            {
                WriteAtomically(BundlePath(offer), bytes);
                if (!IsCurrentSession(session)) throw LoginRequired();
                if (current?.Version != offer.Version)
                    await InstallAsync(settings, offer, session, pendingLocalSession: settings.Enabled ? session : null);
                else if (settings.Enabled && active == null)
                    await EnsureEnabledAsync(settings, session);
                if (!IsCurrentSession(session))
                {
                    // First activation writes the enabled state before loading the assembly.
                    // A login change during that await must not enable it for the next login.
                    if (settings.Installed == null && ReadState().Installed == offer)
                    {
                        WriteState(settings);
                        DeleteModuleState();
                        await StopAndUnloadAsync();
                    }
                    else DiscardExpiredLocalUpdate(ReadState());
                    throw LoginRequired();
                }
            }
            finally { RemoveUnusedBundles(); }
        }

        internal async Task ImportOfficialCoopAsync(Offer offer, byte[] bytes, object session, bool ignoreOlder)
        {
            var settings = ReadState();
            // A prior standalone installation can leave an obsolete pending offer.
            // Do not let EnableAsync apply it after the bundled package has been checked.
            if (settings.Installed is { } installedOffer && settings.Pending is { } queued &&
                Version.Parse(queued.Version) <= Version.Parse(installedOffer.Version))
            {
                if (queued.Version == installedOffer.Version && queued.Sha256 != installedOffer.Sha256)
                    throw new InvalidDataException("同版本模块内容不一致，已停止切换。");
                if (!App.CoopClientAuthorized || !IsCurrentSession(session)) throw LoginRequired();
                ValidateAuthorForInstall(offer, settings);
                settings = settings with { Pending = null };
                WriteState(settings);
            }
            var current = settings.Pending ?? settings.Installed;
            int comparison = current == null ? 1 : Version.Parse(offer.Version).CompareTo(Version.Parse(current.Version));
            if (comparison < 0)
            {
                if (ignoreOlder) return;
                throw new InvalidOperationException($"已安装或暂存版本为 {current!.Version}，请导入相同或更高版本。");
            }
            if (comparison == 0 && current!.Sha256 != offer.Sha256)
                throw new InvalidDataException("该版本与本机已有的模块包不同，请使用更高版本的发布包。");
            ValidateAuthorForInstall(offer, settings);
            if (!App.CoopClientAuthorized || !IsCurrentSession(session)) throw LoginRequired();
            WriteAtomically(BundlePath(offer), bytes);
            try
            {
                if (comparison > 0) await InstallAsync(settings, offer, session);
                var installed = ReadState();
                if (!installed.Enabled) await EnableAsync(installed, session);
                else if (active == null) await EnsureEnabledAsync(installed, session);
            }
            catch
            {
                RemoveUnusedBundles();
                throw;
            }
        }

        private async Task InstallAsync(Settings settings, Offer offer, object activation, object? pendingLocalSession = null)
        {
            if (offer.AuthorIdentity != null && settings.AuthorAnchor == null)
                settings = settings with { AuthorAnchor = offer };
            error = null;
            if (settings.Installed == null)
            {
                var installed = settings with { Installed = offer };
                if (Id == BgiJsRepositoryId) WriteState(installed);
                else
                {
                    try { await EnableAsync(installed, activation); }
                    catch (Exception ex) when (ReadState().Installed == offer) { ReportFailure(ex); }
                }
            }
            else
            {
                var staged = settings with { Pending = offer, PendingLocalSession = pendingLocalSession };
                WriteState(staged);
                if (staged.Enabled) await EnsureEnabledAsync(staged, activation);
            }
            RemoveUnusedBundles();
        }

        private async Task EnableAsync(Settings settings, object activation)
        {
            var enabled = settings with { Enabled = true };
            WriteState(enabled);
            try { await EnsureEnabledAsync(enabled, activation); }
            catch
            {
                WriteState(ReadState() with { Enabled = settings.Enabled });
                throw;
            }
        }

        private async Task EnsureEnabledAsync(Settings settings, object session)
        {
            if (settings.Pending != null) await TrySwitchAsync(settings, session);
            string? updateError = settings.Pending?.IsCommunity == true ? error : null;
            if (active == null && ReadState().Installed is { } offer && IsCurrentActivation(session))
            {
                var bundle = await GetBundleAsync(offer);
                try
                {
                    active = await StartPluginAsync(bundle, session);
                    if (active == null) return;
                    loaded = bundle;
                    error = updateError;
                }
                finally
                {
                    if (active == null)
                    {
                        if (ReferenceEquals(loaded, bundle)) loaded = null;
                        bundle.Unload();
                    }
                }
            }
        }

        private async Task TrySwitchAsync(Settings settings, object session, Offer? rollbackOffer = null)
        {
            settings = DiscardExpiredLocalUpdate(settings);
            if (!IsCurrentActivation(session) || (rollbackOffer ?? settings.Pending) is not { } offer) return;
            if (offer.IsCommunity)
            {
                await TrySwitchCommunityAsync(settings, offer, session, rollback: false);
                return;
            }
            var previous = active;
            // StopAsync is the normal hand-off. Only modules that own ongoing
            // work need to defer it until their update guard reports idle.
            if (previous?.Bundle.Suspend is { } suspend && !suspend())
            {
                if (rollbackOffer != null) throw new InvalidOperationException("当前模块暂不能安全切换，请空闲后重试。");
                return;
            }

            Bundle? candidate = null;
            bool leavingOld = false;
            string phase = "读取新版模块包";
            try
            {
                candidate = await GetBundleAsync(offer);
                if (!IsCurrentActivation(session)) return;
                Replacing = previous != null;
                if (previous != null)
                {
                    phase = "停止旧版模块";
                    leavingOld = true;
                    await StopPluginAsync();
                }
                phase = "启动新版模块";
                var replacement = await StartPluginAsync(candidate, session, checkView: true,
                    beforePreview: () => phase = "创建新版模块界面");
                if (replacement == null) return;
                phase = "保存模块版本";
                try
                {
                    WriteState(settings with
                    {
                        Installed = offer, Pending = null, Previous = rollbackOffer == null ? settings.Installed : null,
                        SkippedAutoVersion = rollbackOffer == null ? null : settings.Installed?.Version
                    });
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
                retired?.Unload();
                error = null;
                RemoveUnusedBundles();
            }
            catch (Exception failure)
            {
                var reason = phase + "失败，已保留原版本。";
                ApplicationLog.Write("app", $"[DesktopPlugins.HotUpdate] id={Id} version={offer.Version} phase={phase} error={failure.GetType().Name}");
                if (leavingOld && previous != null && IsCurrentActivation(session))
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
                if (rollbackOffer != null)
                    throw new InvalidOperationException(reason, failure);

                failedAutoUpdate = offer;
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
                if (candidate != null && !ReferenceEquals(candidate, loaded)) candidate.Unload();
                if (!leavingOld) previous?.Bundle.Resume?.Invoke();
                Replacing = false;
            }
        }

        private async Task TrySwitchCommunityAsync(Settings settings, Offer offer, object session, bool rollback)
        {
            Bundle? candidate = null;
            bool candidateStarted = false;
            Replacing = active != null;
            try
            {
                candidate = await GetBundleAsync(offer);
                var replacement = await StartPluginAsync(candidate, session, checkView: true);
                if (replacement == null)
                {
                    if (rollback) throw LoginRequired();
                    return;
                }
                candidateStarted = true;
                WriteState(settings with
                {
                    Installed = offer,
                    Pending = null,
                    Previous = rollback ? null : settings.Installed,
                    SkippedAutoVersion = rollback ? settings.Installed?.Version : null
                });
                var retired = loaded;
                loaded = candidate;
                active = replacement;
                candidate = null;
                error = null;
                if (retired != null) await ReleaseCommunityBundleAsync(retired);
                RemoveUnusedBundles();
            }
            catch (Exception failure)
            {
                App.AppendErrorLog("DesktopPlugins.CommunitySwitch", failure);
                if (rollback) throw new InvalidOperationException("回退版本无法启用，已保留当前版本。", failure);
                failedAutoUpdate = offer;
                try
                {
                    WriteState(settings with { Pending = null });
                    RemoveUnusedBundles();
                }
                catch (Exception cleanupError) { App.AppendErrorLog("DesktopPlugins.UpdateCleanup", cleanupError); }
                error = "新版插件无法启用，已保留原版本。";
            }
            finally
            {
                if (candidate != null)
                {
                    if (candidateStarted) await ReleaseCommunityBundleAsync(candidate);
                    else candidate.Unload();
                }
                Replacing = false;
            }
        }

        private static async Task ReleaseCommunityBundleAsync(Bundle bundle)
        {
            try { await bundle.Instance.StopAsync(); }
            catch (Exception ex) { App.AppendErrorLog("DesktopPlugins.CommunityStop", ex); }
            finally { bundle.Unload(); }
        }

        private async Task<Bundle> GetBundleAsync(Offer offer)
        {
            if (offer.Id == SoulLinkRdpModule.Id)
                throw new InvalidOperationException("不再加载下载的 SoulLink RDP 模块。");
            if (loaded != null && loaded.Offer == offer) return loaded;
            var bytes = await Task.Run(() => ReadBundle(offer));
            if (offer.IsCommunity)
            {
                string directory = Directory.CreateTempSubdirectory("SoulLink-Module-").FullName;
                try
                {
                    InspectCommunityPackage(offer, bytes, directory);
                    return new(offer, null, CommunityDesktopModule.Load(directory, Id), null, null, directory);
                }
                catch
                {
                    RemoveCommunityDirectory(directory);
                    throw;
                }
            }
            var context = new PluginLoadContext();
            IDisposable? packageProof = null;
            try
            {
                // Verify and decompress away from the dispatcher. Instantiate and bind modules on the caller's context.
                using var stream = await Task.Run(() => ExtractPlugin(offer, bytes));
                var assembly = context.LoadFromStream(stream);
                using var scope = context.EnterContextualReflection();
                var type = definition.EntryPoint is { } entry
                    ? assembly.GetType(entry, throwOnError: true)!
                    : FindModuleType(assembly);
                if (Activator.CreateInstance(type) is not ISoulLinkDesktopPlugin plugin || plugin.Id != Id)
                    throw new InvalidDataException("插件与当前 SoulLink 版本不兼容。");
                if (plugin is IDesktopWorkerModule worker)
                {
                    if (offer.AuthorIdentity == null || !offer.IsOfficial)
                        throw new InvalidDataException("工作进程需要双重签名的官方模块。");
                    var binding = await Task.Run(() => new VerifiedSessionWorker(worker, bytes));
                    packageProof = binding;
                    worker.BindWorker(binding);
                }
                if (plugin is IDesktopLocalSessionModule sessions)
                {
                    if (!offer.IsOfficial || offer.AuthorIdentity == null || offer.Id != DesktopLocalSessions.HolderModuleId)
                        throw new InvalidDataException("该模块未获本机会话操作授权。");
                    sessions.BindLocalSessions(new DesktopLocalSessions(() =>
                        !Replacing && ReferenceEquals(CurrentPlugin?.Bundle.Instance, plugin)));
                }
                if (plugin is IDesktopModuleUpdateGuard guard)
                    return new(offer, context, plugin, guard.TrySuspendForUpdate, guard.ResumeAfterFailedUpdate, PackageProof: packageProof);
                // Older published modules expose the same pair without an interface.
                var suspend = type.GetMethod("TrySuspendForUpdate", Type.EmptyTypes);
                var resume = type.GetMethod("ResumeAfterFailedUpdate", Type.EmptyTypes);
                if (suspend?.ReturnType == typeof(bool) && resume?.ReturnType == typeof(void))
                    return new(offer, context, plugin, suspend.CreateDelegate<Func<bool>>(plugin), resume.CreateDelegate<Action>(plugin), PackageProof: packageProof);
                return new(offer, context, plugin, null, null, PackageProof: packageProof);
            }
            catch
            {
                context.Unload();
                packageProof?.Dispose();
                throw;
            }
        }

        private async Task<ActivePlugin?> StartPluginAsync(Bundle bundle, object session, bool checkView = false, Action? beforePreview = null)
        {
            if (!IsCurrentActivation(session)) return null;
            try
            {
                using var scope = bundle.Context?.EnterContextualReflection();
                if (bundle.Instance is CommunityDesktopModule community)
                    await community.StartAsync();
                else
                    bundle.Instance.Start();
                if (checkView)
                {
                    beforePreview?.Invoke();
                    var preview = bundle.Instance.CreateLobbyView();
                    bundle.Instance.SetLobbyViewActive(preview, false);
                }
                if (IsCurrentActivation(session)) return new(bundle, session);
            }
            catch
            {
                try { await bundle.Instance.StopAsync(); }
                catch (Exception ex) { App.AppendErrorLog("DesktopPlugins.StartCleanup", ex); }
                throw;
            }
            await bundle.Instance.StopAsync();
            return null;
        }

        private async Task StopPluginAsync()
        {
            var plugin = active;
            active = null;
            NotifyChanged();
            if (plugin != null) await plugin.Bundle.Instance.StopAsync();
        }

        private async Task StopAndUnloadAsync()
        {
            try { await StopPluginAsync(); }
            finally
            {
                loaded?.Unload();
                loaded = null;
            }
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
                    if (result.AuthorAnchor is { } anchor)
                    {
                        ValidateStateOffer(anchor);
                        if (installed.Format != anchor.Format || anchor.AuthorIdentity == null)
                            throw new InvalidDataException("本地插件设置包含无效的作者登记。");
                    }
                    if (result.AllowsOffline && !installed.IsCommunity)
                        throw new InvalidDataException("本地插件设置包含无效的离线模块。");
                    if (result.Pending is { } pending)
                    {
                        ValidateStateOffer(pending);
                        if (pending.Format != installed.Format || (pending.IsCommunity || pending.IsManual) &&
                            Version.Parse(pending.Version) <= Version.Parse(installed.Version))
                            throw new InvalidDataException("本地插件设置包含无效的待更新版本。");
                    }
                    if (result.Previous is { } previous)
                    {
                        ValidateStateOffer(previous);
                        if (installed.Format != previous.Format || Version.Parse(previous.Version) >= Version.Parse(installed.Version))
                            throw new InvalidDataException("本地插件设置包含无效的回退版本。");
                    }
                    if (GetKnownAuthor(result)?.AuthorIdentity is { } author)
                        foreach (var item in new[] { result.Installed, result.Pending, result.Previous })
                            if (item?.AuthorIdentity is { } existingAuthor)
                                CommunityModulePackage.RequireAuthorContinuity(author, existingAuthor);
                }
                else if (result.Pending != null || result.Previous != null || result.AuthorAnchor != null || result.Enabled || result.AllowsOffline)
                    throw new InvalidDataException("本地插件设置缺少已安装版本。");
                return state = result;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                ReportFailure(ex);
                return state = new(null, false);
            }
        }

        private static Offer? GetKnownAuthor(Settings settings) => settings.AuthorAnchor ??
            (settings.Installed?.AuthorIdentity != null ? settings.Installed :
             settings.Pending?.AuthorIdentity != null ? settings.Pending :
             settings.Previous?.AuthorIdentity != null ? settings.Previous : null);

        private static void ValidateAuthorForInstall(Offer offer, Settings settings)
        {
            CommunityModulePackage.RequireAuthorContinuity(GetKnownAuthor(settings)?.AuthorIdentity, offer.AuthorIdentity);
            if (offer.AuthorIdentity == null) return;
            foreach (var slot in Slots)
                if (slot.KnownAuthor is { } known) VerifyAuthorsAgree(known, offer);
            if (CurrentCatalog is { } current)
                foreach (var known in current.Offers.Values) VerifyAuthorsAgree(known, offer);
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
            if (next.Pending == null) next = next with { PendingLocalSession = null };
            // A queued local switch is authorized only by the current login. Keep its pending pointer in memory.
            var persisted = next.PendingLocalSession == null ? next : next with { Pending = null };
            WriteAtomically(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(persisted, Json));
            state = next;
        }

        private Settings DiscardExpiredLocalUpdate(Settings settings)
        {
            if (settings.PendingLocalSession is not { } session || IsCurrentSession(session)) return settings;
            var cleared = settings with { Pending = null, PendingLocalSession = null };
            WriteState(cleared);
            RemoveUnusedBundles();
            return cleared;
        }

        private void RemoveUnusedBundles()
        {
            var settings = ReadState();
            try { RemoveOutdatedBundles(settings.Installed, settings.Pending, settings.Previous); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.AppendErrorLog("DesktopPlugins.BundleCleanup", ex);
            }
        }

        private void RemoveOutdatedBundles(params Offer?[] keep)
        {
            if (!Directory.Exists(Root)) return;
            var paths = keep.OfType<Offer>().Select(BundlePath).ToHashSet(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(Root, Id + "-*.zip"))
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                if (stem.Length != Id.Length + 65 || !stem[(Id.Length + 1)..].All(Uri.IsHexDigit)) continue;
                if (paths.Contains(path)) continue;
                File.Delete(path);
            }
        }

        internal void ReportFailure(Exception ex)
        {
            error = UserMessage(ex);
            App.AppendErrorLog("DesktopPlugins", ex);
        }
    }

    private static async Task<RepositoryOffers> FetchCatalogAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn) throw LoginRequired();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, RemoteLink.DesktopPluginAccountLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await RemoteLink.OpenDesktopPluginAsync(RepositoryPath + "catalog", timeout.Token).ConfigureAwait(false);
        byte[] bytes = await ReadBoundedAsync(response, CatalogLimit, timeout.Token).ConfigureAwait(false);
        var published = ParseCatalog(bytes);
        var preview = await ReadExperimentalOfferAsync(AppIdentity.ExeDir, published,
            ExperimentalModule.Enabled, Version.Parse(RemoteLink.ClientVersion), timeout.Token).ConfigureAwait(false);
        var freeRdpPreview = await ReadDevFreeRdpOfferAsync(AppIdentity.ExeDir, published, timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        return new(published, preview) { FreeRdpPreview = freeRdpPreview };
    }

    private static IReadOnlyDictionary<string, Offer> ParseCatalog(byte[] bytes)
    {
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, Json);
        if (catalog?.Plugins is not { Length: <= 48 }) throw new InvalidDataException("插件目录格式无效。");
        var offers = new Dictionary<string, Offer>(StringComparer.Ordinal);
        foreach (var offer in catalog.Plugins)
        {
            if (offer == null) throw new InvalidDataException("插件目录包含空条目。");
            if (offer.Id == SoulLinkRdpModule.Id) continue;
            if (offer.IsManual) throw new InvalidDataException("手动发布的模块不能通过在线仓库提供。");
            VerifyOffer(offer, requireCompatibility: false);
            if (!offers.TryAdd(offer.Id, offer))
                throw new InvalidDataException("插件目录包含重复条目。");
        }
        // Keep the locally signed FreeRDP preview on its own author chain.
        if (AllowsDevFreeRdpPreview(AppIdentity.ExeDir)
            && FindSlot(ExperimentalModule.FreeRdpId)?.KnownAuthor is { Author: DevFreeRdpAuthor })
            offers.Remove(ExperimentalModule.FreeRdpId);
        var authors = offers.Values.Where(item => item.AuthorIdentity != null).ToArray();
        for (int index = 0; index < authors.Length; index++)
        {
            for (int previous = 0; previous < index; previous++) VerifyAuthorsAgree(authors[previous], authors[index]);
            foreach (var slot in Slots)
                if (slot.KnownAuthor is { } known) VerifyAuthorsAgree(known, authors[index]);
        }
        return offers;
    }

    private static void VerifyAuthorsAgree(Offer known, Offer next)
    {
        if (known.AuthorIdentity is not { } prior || next.AuthorIdentity is not { } candidate) return;
        if (known.Id == next.Id) CommunityModulePackage.RequireAuthorContinuity(prior, candidate);
        else CommunityModulePackage.RejectSharedAuthorName(prior, candidate);
    }

    private static Type FindModuleType(Assembly assembly)
    {
        var candidates = assembly.GetExportedTypes().Where(type => type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
            && typeof(ISoulLinkDesktopPlugin).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : throw new InvalidDataException("插件包必须提供一个可加载的模块入口。");
    }

    private static async Task DownloadAsync(Offer offer, BundledOffer? preview, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, RemoteLink.DesktopPluginAccountLifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        byte[] bytes = await ReadRepositoryPackageAsync(offer, preview, timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        VerifyInstallPackage(offer, bytes);
        timeout.Token.ThrowIfCancellationRequested();
        if (!CanReadRepositoryOffer(offer, preview))
            throw new InvalidOperationException("请启用 Experimental 后重新检查模块仓库。");
        WriteAtomically(BundlePath(offer), bytes);
    }

    private static async Task<(Offer Offer, byte[] Bytes)> ReadOfflinePackageAsync(string path, CancellationToken ct,
        bool officialCoop = false)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 16 * 1024, useAsync: true);
        if (source.Length is <= 0 or > PackageLimit + CommunityModulePackage.OfflineReleaseLimit + 64 * 1024)
            throw new InvalidDataException("离线模块包为空或超出大小限制。");

        using var zip = new ZipArchive(source, ZipArchiveMode.Read);
        var release = zip.GetEntry(CommunityModulePackage.OfflineReleaseEntry);
        var module = zip.GetEntry(CommunityModulePackage.OfflinePackageEntry);
        if (zip.Entries.Count != 2 || release == null || module == null)
            throw new InvalidDataException("离线模块包格式无效，请选择经审核的 .soullink-module 文件。");
        byte[] releaseBytes = await ReadOfflineEntryAsync(release, CommunityModulePackage.OfflineReleaseLimit, ct)
            .ConfigureAwait(false);
        var offer = JsonSerializer.Deserialize<Offer>(releaseBytes, Json);
        if (offer == null || (officialCoop ? offer is not { Id: CoopDogfoodId, IsOfficial: true } : !offer.IsCommunity && !offer.IsManual))
            throw new InvalidDataException(officialCoop ? "独立客户端只支持导入官方签名的联机狗粮模块。" : "请选择经审核的社区模块或官方手动发布包。");
        VerifyOffer(offer);
        if (module.Length != offer.Size) throw new InvalidDataException("插件包校验失败。");
        byte[] bytes = await ReadOfflineEntryAsync(module, PackageLimit, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        VerifyInstallPackage(offer, bytes);
        return (offer, bytes);
    }

    private static bool IsRegularPackageFile(ZipArchiveEntry entry) =>
        ((entry.ExternalAttributes >> 16) & 0xf000) is (0 or 0x8000) &&
        (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static async Task<byte[]> ReadOfflineEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length <= 0 || entry.Length > limit || !IsRegularPackageFile(entry))
            throw new InvalidDataException("离线模块包包含无效内容。");
        using var stream = entry.Open();
        byte[] bytes = new byte[(int)entry.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (stream.ReadByte() != -1) throw new InvalidDataException("离线模块包中的文件超出声明大小。");
        return bytes;
    }

    private static void VerifyInstallPackage(Offer offer, byte[] bytes)
    {
        VerifyBundle(offer, bytes);
        if (offer.IsCommunity)
            InspectCommunityPackage(offer, bytes);
        else
            using (ExtractPlugin(offer, bytes)) { }
    }

    private static DesktopModuleChangelog ReadChangelog(Offer offer, byte[] verifiedBundle, bool isInstalled)
    {
        if (offer.IsCommunity)
        {
            InspectCommunityPackage(offer, verifiedBundle);
            return new(offer.Version, DesktopModuleChangelogReader.ReadCommunity(verifiedBundle, offer.Version), isInstalled);
        }
        using var assembly = ExtractPlugin(offer, verifiedBundle);
        return new(offer.Version, DesktopModuleChangelogReader.ReadOfficial(assembly, offer.Version), isInstalled);
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken ct)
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
        if (item.Size > CommunityModulePackage.PackageLimit && (item.IsCommunity || !item.IsOfficial || item.AuthorIdentity == null))
            throw new InvalidDataException("插件包超过大小限制。");
        if (item.IsManual)
        {
            if (!item.Id.StartsWith(CommunityModulePackage.ManualPrefix, StringComparison.Ordinal) ||
                item.Id.Length == CommunityModulePackage.ManualPrefix.Length || CommunityModulePackage.IsReservedId(item.Id) ||
                !CommunityModulePackage.IsReleaseVersion(item.Version, out _) ||
                !CommunityModulePackage.IsReleaseVersion(item.MinimumHostVersion, out _) ||
                item.Author != "SoulLink" || string.IsNullOrWhiteSpace(item.Description))
                throw new InvalidDataException("官方手动发布信息无效。");
        }
        else if (item.Format == null && item.Id.StartsWith(CommunityModulePackage.ManualPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("手动发布编号不能用于普通桌面模块。");
        else if (item.Format != null && (!item.IsCommunity || CommunityModulePackage.IsReservedId(item.Id) ||
            !CommunityModulePackage.IsReleaseVersion(item.Version, out _) ||
            !CommunityModulePackage.IsReleaseVersion(item.MinimumHostVersion, out _) ||
            minimum < Version.Parse(CommunityModulePackage.MinimumHostVersion)))
            throw new InvalidDataException("插件目录包含无效的社区模块发布信息。");
        var message = string.Join('\n', item.Id, item.Name, item.Version, item.MinimumHostVersion,
            item.Size.ToString(CultureInfo.InvariantCulture), item.Sha256, item.DownloadPath);
        if (item.IsCommunity) message = CommunityModulePackage.BundleMessage(message);
        if (item.IsManual) message = CommunityModulePackage.ManualBundleMessage(message);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(item.IsCommunity ? CommunitySigningKey : SigningKey), out _);
        Span<byte> signature = stackalloc byte[64];
        if (!Convert.TryFromBase64String(item.Signature, signature, out int written) || written != signature.Length ||
            !key.VerifyData(Encoding.UTF8.GetBytes(message), signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("插件发布签名验证失败。");
        if (item.IsCommunity || item.IsManual || item.Category != null || item.Description != null || item.PresentationSignature != null)
        {
            if (item.Category is not ("soullink" or "official-data" or "bgi" or "executor" or "communications") ||
                item.Description is not { Length: > 0 and <= 240 } || item.Description.Any(char.IsControl) ||
                item.PresentationSignature is not { Length: 88 } ||
                !Convert.TryFromBase64String(item.PresentationSignature, signature, out written) || written != signature.Length ||
                !key.VerifyData(Encoding.UTF8.GetBytes(string.Join('\n', "presentation-v1", message, item.Category, item.Description)),
                    signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new InvalidDataException("模块展示信息或签名无效。");
        }
        bool declaresAuthor = item.Author != null || item.AuthorFingerprint != null || item.AuthorBindingSignature != null;
        bool requiresOfficialAuthor = item.IsOfficial && item.Id is ExperimentalModule.FreeRdpId or SoulLinkRdpModule.Id
            or "bgi-anomaly" or BgiJsRepositoryId or BgiTaskEditId or GameArchiveId or CoopDogfoodId or "game-automation" or "gathering" or "executor-maps" or "coop-pots"
            or "map-tracking" or "route-studio" or DesktopLocalSessions.HolderModuleId;
        if ((item.Id == "map-tracking" && (!item.IsOfficial || item.Category != "executor")) ||
            (item.Id == "route-studio" && (!item.IsOfficial || item.Category != "soullink")))
            throw new InvalidDataException("地图追踪和迹线需要相应类别的官方签名模块。");
        if (item.Id == DesktopLocalSessions.HolderModuleId && (!item.IsOfficial || item.Category != "bgi"))
            throw new InvalidDataException("本机启动器需要带展示签名的官方 BGI 功能拓展。");
        if (item.Id == GameArchiveId && (!item.IsOfficial || item.Category != "soullink"))
            throw new InvalidDataException("游戏档案需要带展示签名的官方 SoulLink 拓展。");
        if (item.Id == BgiTaskEditId && (!item.IsOfficial || item.Category != "bgi"))
            throw new InvalidDataException("BGI 任务编辑需要带展示签名的官方 BGI 功能拓展。");
        if (item.Id == SoulLinkRdpModule.Id && (!item.IsOfficial || item.Category != "soullink"))
            throw new InvalidDataException("SoulLink RDP 模块需要带展示签名的官方发布。");
        bool officialAuthor = item.IsManual || item.IsOfficial && (requiresOfficialAuthor || declaresAuthor);
        bool devFreeRdp = item.Id == ExperimentalModule.FreeRdpId && item.Author == DevFreeRdpAuthor
            && AllowsDevFreeRdpPreview(AppIdentity.ExeDir);
        if (officialAuthor && item.Author != "SoulLink" && !devFreeRdp)
            throw new InvalidDataException("官方模块发布缺少符合当前安装类型的作者身份。");
        bool requiresAuthor = officialAuthor
            || item.IsCommunity && minimum >= Version.Parse(CommunityModulePackage.AuthoredMinimumHostVersion);
        if (requiresAuthor || declaresAuthor)
        {
            if (!requiresAuthor || (!officialAuthor && !ModulePackageManifest.IsValidAuthor(item.Author)) ||
                (officialAuthor && item.AuthorFingerprint == OfficialSigningFingerprint) ||
                !CommunityModulePackage.IsFingerprint(item.AuthorFingerprint) || item.AuthorBindingSignature is not { Length: 88 } ||
                !Convert.TryFromBase64String(item.AuthorBindingSignature, signature, out written) || written != signature.Length ||
                !key.VerifyData(Encoding.UTF8.GetBytes(CommunityModulePackage.AuthorBindingMessage(message,
                    item.Author!, item.AuthorFingerprint!)), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new InvalidDataException("模块作者身份与仓库签名无法核实。");
        }
        if (requireCompatibility && minimum > Version.Parse(RemoteLink.ClientVersion))
            throw new InvalidOperationException($"此插件需要 SoulLink {minimum.ToString(3)} 或更高版本。");
    }

    private static void VerifyBundle(Offer offer, byte[] bytes)
    {
        if (bytes.Length != offer.Size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(offer.Sha256)))
            throw new InvalidDataException("插件包校验失败。");
    }

    private static void InspectCommunityPackage(Offer offer, byte[] bytes, string? directory = null)
    {
        var manifest = CommunityModulePackage.Inspect(bytes, out var author, directory);
        if (manifest.Id != offer.Id || manifest.Version != offer.Version || manifest.Name != offer.Name ||
            manifest.Category != offer.Category || manifest.Description != offer.Description)
            throw new InvalidDataException("社区模块清单与签名发布信息不一致。");
        if (offer.AuthorIdentity != author)
            throw new InvalidDataException("社区模块的作者签名与仓库登记不一致。");
        string minimum = CommunityModulePackage.RequiredHostVersion(manifest);
        if (Version.Parse(offer.MinimumHostVersion) < Version.Parse(minimum))
            throw new InvalidDataException($"该社区模块的签名发布信息必须要求 SoulLink {minimum} 或更高版本。");
    }

    private static void RemoveCommunityDirectory(string directory)
    {
        string path = Path.GetFullPath(directory);
        string? parent = Path.GetDirectoryName(path);
        if (!string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(path).StartsWith("SoulLink-Module-", StringComparison.Ordinal)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.AppendErrorLog("DesktopPlugins.CommunityCleanup", ex);
        }
    }

    private static byte[] ReadBundle(Offer offer, bool requireCompatibility = true)
    {
        VerifyOffer(offer, requireCompatibility);
        using var source = File.OpenRead(BundlePath(offer));
        if (source.Length != offer.Size) throw new InvalidDataException("已安装的插件包大小不正确。");
        var bytes = new byte[(int)offer.Size];
        source.ReadExactly(bytes);
        VerifyBundle(offer, bytes);
        return bytes;
    }

    private static MemoryStream ExtractPlugin(Offer offer, byte[] bytes)
    {
        if (offer.Id == SoulLinkRdpModule.Id)
            throw new InvalidOperationException("不再加载下载的 SoulLink RDP 模块。");
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (offer.IsManual && (offer.AuthorIdentity == null || zip.Entries.Count != 2 ||
            zip.Entries.Any(entry => !IsRegularPackageFile(entry))))
            throw new InvalidDataException("官方手动发布包只允许模块程序集和作者签名。");
        if (bytes.Length > CommunityModulePackage.PackageLimit && !CommunityModulePackage.ValidWorkerArchive(zip) ||
            zip.GetEntry("plugin.dll") is not { Length: > 0 and <= CommunityModulePackage.PackageLimit } plugin)
            throw new InvalidDataException("插件包内容无效。");
        if (offer.AuthorIdentity is { } author)
        {
            if ((zip.Entries.Count != 2 && (!offer.IsOfficial || !CommunityModulePackage.ValidWorkerArchive(zip))) || zip.GetEntry(CommunityModulePackage.AuthorProofEntry) is not
                { Length: > 0 and <= CommunityModulePackage.AuthorProofLimit } proof
                || CommunityModulePackage.VerifyAuthor(zip, proof, author.Name) != author)
                throw new InvalidDataException("官方模块的作者签名与仓库登记不一致。");
        }
        else if (zip.Entries.Count != 1)
        {
            throw new InvalidDataException("插件包内容无效。");
        }
        using var source = plugin.Open();
        var dll = new byte[(int)plugin.Length];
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
