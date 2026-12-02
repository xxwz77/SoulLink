using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static partial class MobileUpdateService
{
    private static readonly byte[] RevisionKey = RandomNumberGenerator.GetBytes(32);
    private static readonly Dictionary<string, RoutePackageLease> RoutePackages = new(StringComparer.Ordinal);
    internal static event Action<string>? SettingsSaved;

    private sealed record RoutePackageLease(string Id, string Path, BgiLocalPackages.FileIdentity Identity, DateTime ExpiresAt);
    private sealed record SettingsRequest(AppConfig Config, Binding Binding, string Kind, string Revision, bool CanEditOptions);
    private sealed record BgiSettings(bool BackupUser, bool DeleteLocalPackage, bool DeleteDownloadedPackage,
        string PackageDirectory, BgiAfterUpdateAction After);
    private sealed record RouteSettingsSnapshot(bool Enabled, bool Backup, bool Rebuild, string Archive, string Source,
        bool ScheduleEnabled, ScheduleKind ScheduleKind, int Hour, int Minute, int IntervalHours);

    internal static async Task<object> GetSettingsAsync(string kind, string accountId)
    {
        if (kind is not (Bgi or Routes)) return Error("更新类型无效");
        if (kind == Routes && !RouteModuleAvailable) return Error(RouteModuleDisabled);
        var request = ReadSettingsRequest(kind, accountId);
        if (request == null) return Error("该账号未配置可用的更新目标");
        var settings = request.Config.Settings;
        bool canEditTarget = settings.IsRemoteControlEnabledFor(accountId);
        if (kind == Bgi)
        {
            var bgi = ReadBgiSettings(settings, request.Binding);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var token = timeout.Token;
            string[] oneDragons = [], groups = [];
            try
            {
                (oneDragons, groups) = await Task.Run(() => BgiEditorRuntime.ReadUpdateTaskChoices(request.Binding.User,
                    request.Binding.Exe, token), token).WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsSettingsReadError(ex)) { }
            return new { ok = true, settings = new
            {
                revision = request.Revision,
                experimentalEnabled = ExperimentalModule.Enabled,
                canEditOptions = request.CanEditOptions,
                canEditTarget,
                canEditManualSource = request.CanEditOptions,
                manualSourceUrl = request.CanEditOptions ? settings.BgiManualSourceUrl ?? "" : "",
                backupUser = bgi.BackupUser,
                deleteLocalPackage = bgi.DeleteLocalPackage,
                deleteDownloadedPackage = bgi.DeleteDownloadedPackage,
                packageDirectory = bgi.PackageDirectory,
                afterMode = AfterModeId(bgi.After.Mode),
                taskName = bgi.After.TaskName,
                oneDragons,
                groups,
            } };
        }

        var route = ReadRouteSettings(settings.RouteUpdate, request.Binding);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var routeToken = deadline.Token;
        (string SelectedId, CatalogPackage[] Packages) choices = ("", []);
        try
        {
            choices = await Task.Run(() => ListRoutePackages(route.Archive, routeToken), routeToken)
                .WaitAsync(routeToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSettingsReadError(ex)) { }
        return new { ok = true, settings = new
        {
            revision = request.Revision,
            canEditOptions = request.CanEditOptions,
            canEditTarget,
            routeEnabled = route.Enabled,
            backupBeforeReplace = route.Backup,
            rebuildRoutes = route.Rebuild,
            scheduleEnabled = route.ScheduleEnabled,
            scheduleMode = route.ScheduleKind == ScheduleKind.Interval ? "interval" : "daily",
            hour = route.Hour,
            minute = route.Minute,
            intervalHours = route.IntervalHours,
            routePackageId = choices.SelectedId,
            routePackages = choices.Packages.Select(package => new { package.id, package.name }).ToArray(),
            routeSource = route.Source,
            routeDirectory = "BetterGI/User/AutoPathing",
        } };
    }

    internal static object SaveSettings(string kind, string accountId, string revision, JsonElement fields)
    {
        if (kind is not (Bgi or Routes) || fields.ValueKind != JsonValueKind.Object) return Error("设置格式无效");
        if (kind == Routes && !RouteModuleAvailable) return Error(RouteModuleDisabled);
        var request = ReadSettingsRequest(kind, accountId);
        if (request == null || !request.Config.Settings.IsRemoteControlEnabledFor(accountId))
            return Error("该账号的更新目标或控制权限不可用");
        if (request.Revision != revision)
            return new { ok = false, conflict = true, message = "电脑端设置已变更，请刷新后重试", error = "电脑端设置已变更，请刷新后重试" };
        var changes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateObject())
            if (!changes.TryAdd(field.Name, field.Value)) return Error("更新设置中包含重复字段");
        try
        {
            if (changes.Count == 0) return new { ok = true };
            if (!DesktopUpdateGate.Instance.Wait(0)) return Error("电脑端有更新任务正在执行，请等待其结束");
            try
            {
                lock (Sync)
                    if (Jobs.Values.Any(job => job.Success == null)) return Error("电脑端有更新任务正在执行，请等待其结束");
                if (kind == Bgi) SaveBgiSettings(request, changes);
                else SaveRouteSettings(request, changes);
                ConfigStore.Save(request.Config);
            }
            finally { DesktopUpdateGate.Instance.Release(); }
            if (kind == Routes) RouteUpdateSchedulerHost.Wake();
            try { SettingsSaved?.Invoke(kind); }
            catch (Exception ex) { App.AppendErrorLog("MobileUpdateService.SettingsSaved", ex); }
            return new { ok = true };
        }
        catch (UpdateSettingsException ex) { return Error(ex.Message); }
        catch (Exception ex) when (IsSettingsReadError(ex)) { return Error("无法验证所选更新设置，请刷新后重试"); }
    }

    private static SettingsRequest? ReadSettingsRequest(string kind, string accountId)
    {
        var config = App.Config;
        var binding = ResolveBinding(config, accountId, kind, requireEnabledRoute: false);
        if (binding == null || !BindingAvailable(binding) || kind == Routes && config.Settings.RouteUpdate == null) return null;
        var settings = config.Settings;
        var routes = settings.RouteUpdate;
        var targets = kind == Routes ? MatchingRouteTargets(routes, binding.Route!).ToArray() : [];
        if (targets.Length > 1) return null;
        bool canEditOptions = settings.IsRemoteControlEnabledFor(accountId) && CanEditSharedOptions(config, kind);
        var payload = new
        {
            kind, binding, canEditOptions,
            canEditTarget = settings.IsRemoteControlEnabledFor(accountId),
            bgi = kind == Bgi ? new
            {
                experimentalEnabled = ExperimentalModule.Enabled,
                settings.BgiManualSourceUrl,
                settings.BgiPackageDirectory,
                settings.BgiBackupUserBeforeUpdate,
                settings.BgiDeleteLocalPackageAfterSuccess,
                settings.BgiDeleteDownloadedPackageAfterSuccess,
                after = ExperimentalModule.EffectiveAction(settings, binding.User, binding.Exe)
            } : null,
            route = kind == Routes ? new
            {
                state = targets.SingleOrDefault()?.Enabled,
                routes.BackupBeforeReplace,
                routes.RebuildCollectCdRoutes,
                routes.LocalArchive,
                routes.EffectiveCloudUrl,
                schedule = routes.Schedule == null ? null : new
                {
                    routes.Schedule.Enabled, routes.Schedule.Kind, routes.Schedule.Hour, routes.Schedule.Minute,
                    routes.Schedule.Second, routes.Schedule.IntervalSeconds,
                },
                roots = routes.ActiveTargets()
            } : null,
        };
        string revision = Convert.ToHexString(HMACSHA256.HashData(RevisionKey, JsonSerializer.SerializeToUtf8Bytes(payload)));
        return new SettingsRequest(config, binding, kind, revision, canEditOptions);
    }

    private static bool CanEditSharedOptions(AppConfig config, string kind)
    {
        var settings = config.Settings;
        var controlled = AccountScope.Accounts(config).Where(account => settings.IsRemoteControlEnabledFor(account.Id))
            .Select(account => ResolveBinding(config, account.Id, kind, requireEnabledRoute: false)).OfType<Binding>().ToArray();
        return kind == Bgi
            ? settings.BgiPaths.All(path => string.IsNullOrWhiteSpace(path.Value)
                || controlled.Any(binding => BgiEditorRuntime.Equal(binding.User, path.Key)))
            : settings.RouteUpdate.ActiveTargets().All(path => controlled.Any(binding =>
                BgiEditorRuntime.Equal(binding.Route, BgiPathResolver.Normalize(path))));
    }

    private static BgiSettings ReadBgiSettings(AppSettings settings, Binding binding) => new(
        settings.BgiBackupUserBeforeUpdate, settings.BgiDeleteLocalPackageAfterSuccess,
        settings.BgiDeleteDownloadedPackageAfterSuccess,
        string.IsNullOrWhiteSpace(settings.BgiPackageDirectory) ? "电脑默认下载目录" : "电脑自定义安装包目录",
        ExperimentalModule.EffectiveAction(settings, binding.User, binding.Exe));

    private static RouteSettingsSnapshot ReadRouteSettings(RouteUpdateSettings settings, Binding binding)
    {
        var schedule = settings.Schedule ?? new ScheduleSpec();
        string archive = (settings.LocalArchive ?? "").Trim().Trim('"');
        return new(MatchingRouteTargets(settings, binding.Route!).Any(target => target.Enabled), settings.BackupBeforeReplace,
            settings.RebuildCollectCdRoutes, archive, archive.Length == 0 ? "cloud" : "local",
            schedule.Enabled, schedule.Kind, Math.Clamp(schedule.Hour, 0, 23), Math.Clamp(schedule.Minute, 0, 59),
            Math.Clamp(schedule.IntervalSeconds / 3600, 1, 720));
    }

    private static IEnumerable<RouteUpdateTarget> MatchingRouteTargets(RouteUpdateSettings settings, string path)
        => (settings.Targets ?? []).Where(target => target != null && BgiEditorRuntime.Equal(BgiPathResolver.Normalize(target.Path), path));

    private static void SaveBgiSettings(SettingsRequest request, Dictionary<string, JsonElement> changes)
    {
        ValidateChanges(changes, "afterMode", "taskName", "backupUser", "deleteLocalPackage", "deleteDownloadedPackage", "manualSourceUrl");
        if (!request.CanEditOptions && changes.Keys.Any(field => field is not ("afterMode" or "taskName")))
            throw new UpdateSettingsException("修改通用 BGI 设置需要所有更新目标的控制权限");
        var settings = request.Config.Settings;
        var prior = ReadBgiSettings(settings, request.Binding);
        string? manualSource = null;
        if (changes.ContainsKey("manualSourceUrl")
            && !BgiOnlineSources.TryNormalizeManualSource(
                ReadString(changes, "manualSourceUrl", "", BgiOnlineSources.MaxManualSourceLength), requirePublic: true, out manualSource))
            throw new UpdateSettingsException("手机端手动更新源需要有效的公网 HTTPS 地址");
        bool backup = ReadBoolean(changes, "backupUser", prior.BackupUser);
        bool deleteLocal = ReadBoolean(changes, "deleteLocalPackage", prior.DeleteLocalPackage);
        bool deleteDownload = ReadBoolean(changes, "deleteDownloadedPackage", prior.DeleteDownloadedPackage);
        string modeId = ReadString(changes, "afterMode", AfterModeId(prior.After.Mode), 16);
        var mode = modeId switch
        {
            "none" => BgiAfterUpdateMode.None,
            "resume" when ExperimentalModule.Enabled => BgiAfterUpdateMode.ResumeOriginal,
            "resume" => throw new UpdateSettingsException("请先在电脑端启用 Experimental 模块"),
            "oneDragon" => BgiAfterUpdateMode.StartOneDragon,
            "group" => BgiAfterUpdateMode.StartGroup,
            _ => throw new UpdateSettingsException("更新后操作无效"),
        };
        string name = ReadString(changes, "taskName", mode == prior.After.Mode ? prior.After.TaskName : "", 128);
        if (changes.ContainsKey("afterMode") || changes.ContainsKey("taskName"))
        {
            if (mode is BgiAfterUpdateMode.StartOneDragon or BgiAfterUpdateMode.StartGroup)
            {
                var target = BgiEditorRuntime.Resolve(request.Binding.User);
                if (!BgiEditorRuntime.Equal(target.Exe, request.Binding.Exe)) throw BgiEditorRuntime.Unknown();
                using var verified = target.OpenNamedUpdateTask(mode == BgiAfterUpdateMode.StartOneDragon, name);
            }
            else name = "";
            settings.SetBgiUpdateAction(request.Binding.User, new BgiAfterUpdateAction(request.Binding.Exe, mode, name));
        }
        settings.BgiBackupUserBeforeUpdate = backup;
        settings.BgiDeleteLocalPackageAfterSuccess = deleteLocal;
        settings.BgiDeleteDownloadedPackageAfterSuccess = deleteDownload;
        if (manualSource != null) settings.BgiManualSourceUrl = manualSource;
    }

    private static void SaveRouteSettings(SettingsRequest request, Dictionary<string, JsonElement> changes)
    {
        ValidateChanges(changes, "routeEnabled", "backupBeforeReplace", "rebuildRoutes", "scheduleEnabled",
            "scheduleMode", "hour", "minute", "intervalHours", "routePackageId");
        if (!request.CanEditOptions && changes.Keys.Any(field => field != "routeEnabled"))
            throw new UpdateSettingsException("修改通用路线设置需要所有启用目标的控制权限");
        var settings = request.Config.Settings.RouteUpdate;
        var prior = ReadRouteSettings(settings, request.Binding);
        bool active = ReadBoolean(changes, "routeEnabled", prior.Enabled);
        bool backup = ReadBoolean(changes, "backupBeforeReplace", prior.Backup);
        bool rebuild = ReadBoolean(changes, "rebuildRoutes", prior.Rebuild);
        bool scheduleEnabled = ReadBoolean(changes, "scheduleEnabled", prior.ScheduleEnabled);
        var spec = settings.Schedule ?? new ScheduleSpec();
        string scheduleMode = ReadString(changes, "scheduleMode", prior.ScheduleKind == ScheduleKind.Interval ? "interval" : "daily", 12);
        var scheduleKind = scheduleMode switch
        {
            "daily" => ScheduleKind.Daily,
            "interval" => ScheduleKind.Interval,
            _ => throw new UpdateSettingsException("路线定时类型无效"),
        };
        int hour = ReadNumber(changes, "hour", prior.Hour, 0, 23);
        int minute = ReadNumber(changes, "minute", prior.Minute, 0, 59);
        int interval = ReadNumber(changes, "intervalHours", prior.IntervalHours, 1, 720) * 3600;
        string? archive = null;
        if (changes.ContainsKey("routePackageId"))
        {
            string packageId = ReadString(changes, "routePackageId", "", 32);
            archive = packageId.Length == 0 ? "" : ResolveRoutePackage(packageId, prior.Archive)
                ?? throw new UpdateSettingsException("电脑端路线包已失效，请刷新后重新选择");
        }

        if (changes.ContainsKey("routeEnabled"))
        {
            var target = MatchingRouteTargets(settings, request.Binding.Route!).SingleOrDefault();
            if (target != null) target.Enabled = active;
            else if (active) (settings.Targets ??= []).Add(new RouteUpdateTarget { Path = request.Binding.Route! });
        }
        if (changes.Keys.Any(field => field is "scheduleEnabled" or "scheduleMode" or "hour" or "minute" or "intervalHours"))
        {
            if (changes.ContainsKey("scheduleEnabled")) spec.Enabled = scheduleEnabled;
            if (changes.ContainsKey("scheduleMode")) spec.Kind = scheduleKind;
            if (changes.ContainsKey("hour")) { spec.Hour = hour; spec.Second = 0; }
            if (changes.ContainsKey("minute")) { spec.Minute = minute; spec.Second = 0; }
            if (changes.ContainsKey("intervalHours")) spec.IntervalSeconds = interval;
            ScheduleCalculator.ResetProgress(spec);
            settings.Schedule = spec;
        }
        if (archive != null) settings.LocalArchive = archive;
        settings.BackupBeforeReplace = backup;
        settings.RebuildCollectCdRoutes = rebuild;
    }

    private static (string SelectedId, CatalogPackage[] Packages) ListRoutePackages(string selected, CancellationToken token)
    {
        var paths = new List<string>();
        if (selected.Length > 0) paths.Add(selected);
        string cache = RouteUpdater.CacheDirectory;
        if (Directory.Exists(cache) && SafeLocalPath(cache))
            paths.AddRange(Directory.EnumerateFiles(cache).Where(RouteUpdater.LooksLikeArchive)
                .OrderByDescending(File.GetLastWriteTimeUtc).Take(29));
        var packages = new List<CatalogPackage>();
        string selectedId = "";
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (!RouteUpdater.LooksLikeArchive(path) || !SafeLocalPath(path)
                || BgiLocalPackages.GetPackageIdentity(path) is not { Size: > 0 } identity) continue;
            lock (Sync)
            {
                var now = DateTime.UtcNow;
                foreach (var expired in RoutePackages.Values.Where(lease => lease.ExpiresAt <= now).ToArray())
                    RoutePackages.Remove(expired.Id);
                var existing = RoutePackages.Values.FirstOrDefault(candidate => BgiEditorRuntime.Equal(candidate.Path, path)
                    && candidate.Identity == identity);
                if (existing == null && RoutePackages.Count >= MaxOffers)
                    RoutePackages.Remove(RoutePackages.Values.MinBy(candidate => candidate.ExpiresAt)!.Id);
                string id = existing?.Id ?? Guid.NewGuid().ToString("N");
                RoutePackages[id] = new(id, path, identity, now.Add(OfferLifetime));
                packages.Add(new CatalogPackage(id, Path.GetFileName(path), ""));
                if (BgiEditorRuntime.Equal(path, selected)) selectedId = id;
            }
        }
        return (selectedId, packages.ToArray());
    }

    private static string? ResolveRoutePackage(string id, string selected)
    {
        RoutePackageLease? lease;
        lock (Sync) RoutePackages.TryGetValue(id, out lease);
        if (lease == null || lease.ExpiresAt <= DateTime.UtcNow || !SafeLocalPath(lease.Path)
            || !(BgiEditorRuntime.Equal(lease.Path, selected) || BgiEditorRuntime.Equal(Path.GetDirectoryName(lease.Path), RouteUpdater.CacheDirectory))
            || BgiLocalPackages.GetPackageIdentity(lease.Path) != lease.Identity) return null;
        return lease.Path;
    }

    private static string AfterModeId(BgiAfterUpdateMode mode) => mode switch
    {
        BgiAfterUpdateMode.ResumeOriginal => "resume",
        BgiAfterUpdateMode.StartOneDragon => "oneDragon",
        BgiAfterUpdateMode.StartGroup => "group",
        _ => "none",
    };

    private static void ValidateChanges(Dictionary<string, JsonElement> changes, params string[] fields)
    {
        if (changes.Keys.Any(field => !fields.Contains(field, StringComparer.Ordinal)))
            throw new UpdateSettingsException("请求包含无法在手机端修改的设置");
    }

    private static bool ReadBoolean(Dictionary<string, JsonElement> changes, string key, bool fallback)
        => !changes.TryGetValue(key, out var value) ? fallback
            : value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean()
            : throw new UpdateSettingsException("更新设置需使用有效的开关值");

    private static int ReadNumber(Dictionary<string, JsonElement> changes, string key, int fallback, int min, int max)
        => !changes.TryGetValue(key, out var value) ? fallback
            : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number >= min && number <= max
                ? number : throw new UpdateSettingsException("路线定时时间超出范围");

    private static string ReadString(Dictionary<string, JsonElement> changes, string key, string fallback, int max)
        => !changes.TryGetValue(key, out var value) ? fallback
            : value.ValueKind == JsonValueKind.String && value.GetString() is { } result && result.Length <= max
                ? result : throw new UpdateSettingsException("更新设置中包含无效名称");

    private static bool IsSettingsReadError(Exception ex) => ex is EditorFault or IOException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.Principal.IdentityNotMappedException
        or JsonException or OperationCanceledException;

    private sealed class UpdateSettingsException(string message) : Exception(message);
}
