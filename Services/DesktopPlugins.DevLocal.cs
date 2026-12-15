#if SOULLINK_DEV_MODULE_UPDATES
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class DesktopPlugins
{
    private static IDisposable? devModuleUpdates;
    private static bool checkingDevModuleUpdates;

    static partial void StartDevModuleUpdates()
    {
        string installationDirectory = AppIdentity.ExeDir;
        if (App.IsCoopClient || AppIdentity.Name.Contains("stable", StringComparison.OrdinalIgnoreCase) ||
            Environment.ProcessPath?.Contains("stable", StringComparison.OrdinalIgnoreCase) == true ||
            installationDirectory.Contains("stable", StringComparison.OrdinalIgnoreCase)) return;
        devModuleUpdates = TickHub.Register("DEV 本地模块更新", 5, () => _ = CheckDevModuleUpdatesAsync(installationDirectory));
    }

    static partial void StopDevModuleUpdates() => devModuleUpdates?.Dispose();

    private static async Task CheckDevModuleUpdatesAsync(string installationDirectory)
    {
        if (stopping || checkingDevModuleUpdates || RemoteLink.DesktopPluginSession is not { } session) return;
        var lifetime = RemoteLink.DesktopPluginAccountLifetime;
        if (!IsCurrentSession(session)) return;
        checkingDevModuleUpdates = true;
        string? directory = null;
        string? outcome = null;
        string stage = "inbox";
        Offer? offer = null;
        try
        {
            directory = await Task.Run(() => FindDevModuleDelivery(installationDirectory), lifetime);
            if (directory == null) return;

            stage = "release";
            var delivery = await Task.Run(async () =>
            {
                if (!IsBundledEntry(directory, directory: true))
                    throw new InvalidDataException("本地模块投递目录无效。");
                var release = await ReadBundledFileAsync(Path.Combine(directory, "offer.json"), CatalogLimit, lifetime);
                var candidate = JsonSerializer.Deserialize<Offer>(release, Json);
                if (candidate is not { IsOfficial: true, AuthorIdentity: not null })
                    throw new InvalidDataException("本地热更新需要有作者签名的官方发布。");
                VerifyOffer(candidate);
                return candidate;
            }, lifetime);
            offer = delivery;

            stage = "package";
            var bytes = await Task.Run(async () =>
            {
                var package = await ReadBundledFileAsync(Path.Combine(directory, "package.zip"), (int)delivery.Size, lifetime);
                VerifyInstallPackage(delivery, package);
                return package;
            }, lifetime);

            stage = "install";
            await Changes.WaitAsync(lifetime);
            PluginSlot? slot = null;
            try
            {
                if (!IsCurrentSession(session)) return;
                slot = FindSlot(delivery.Id) ??
                    InstalledModules.GetOrAdd(delivery.Id, new PluginSlot(new(delivery.Id, delivery.Name)));
                outcome = await slot.StageDevModuleUpdateAsync(delivery, bytes, session);
            }
            finally
            {
                if (slot is { IsGeneric: true, HasInstalledModule: false }) InstalledModules.TryRemove(delivery.Id, out _);
                ReleaseChange(outcome is not null);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (directory != null && IsCurrentSession(session)) outcome = "rejected";
            ApplicationLog.Write("app", $"[DesktopPlugins.DevLocal] delivery={Path.GetFileName(directory)} id={offer?.Id} " +
                $"version={offer?.Version} stage={stage} error={ex.GetType().Name}");
        }
        finally
        {
            checkingDevModuleUpdates = false;
            if (directory != null && outcome != null)
            {
                string receipt = Path.Combine(Path.GetDirectoryName(directory)!, outcome + "-" + Path.GetFileName(directory));
                try { Directory.Move(directory, receipt); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ApplicationLog.Write("app", $"[DesktopPlugins.DevLocal] delivery={Path.GetFileName(directory)} stage=receipt error={ex.GetType().Name}");
                }
                ApplicationLog.Write("app", $"[DesktopPlugins.DevLocal] delivery={Path.GetFileName(directory)} id={offer?.Id} " +
                    $"version={offer?.Version} outcome={outcome}");
            }
        }
    }

    private static string? FindDevModuleDelivery(string installationDirectory)
    {
        string root = Path.Combine(installationDirectory, "dev-module-updates");
        if (!File.Exists(Path.Combine(installationDirectory, ".soullink-dev")) || !Directory.Exists(root) ||
            !IsBundledEntry(root, directory: true)) return null;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _));
    }

    private sealed partial class PluginSlot
    {
        internal async Task<string?> StageDevModuleUpdateAsync(Offer offer, byte[] bytes, object session)
        {
            var settings = DiscardExpiredLocalUpdate(ReadState());
            if (settings.Installed is { } existing)
            {
                if (!settings.Enabled || !existing.IsOfficial || existing.AuthorIdentity is not { } author)
                    throw new InvalidOperationException("本地热更新仅支持已启用、作者已核实的官方模块。");
                if (settings.Pending != null || Version.Parse(offer.Version) <= Version.Parse(existing.Version))
                    throw new InvalidOperationException("已有待切换版本，或候选版本未递增。");
                CommunityModulePackage.RequireAuthorContinuity(author, offer.AuthorIdentity);
            }
            else if (File.Exists(SettingsPath))
            {
                throw new InvalidOperationException("本地首装需要未配置的模块。");
            }

            ValidateAuthorForInstall(offer, settings);
            if (!IsCurrentSession(session)) return null;

            try
            {
                WriteAtomically(BundlePath(offer), bytes);
                if (!IsCurrentSession(session)) return null;
                await InstallAsync(settings, offer, session, pendingLocalSession: session);
                var result = DiscardExpiredLocalUpdate(ReadState());
                if (result.Installed == offer && CurrentPlugin?.Bundle.Offer == offer) return "installed";
                return result.Pending == offer ? "pending" : "failed";
            }
            finally { RemoveUnusedBundles(); }
        }
    }
}
#endif
