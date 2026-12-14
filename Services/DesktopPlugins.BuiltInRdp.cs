using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static partial class DesktopPlugins
{
    internal const string BuiltInRdpCachePrefix = "SoulLink-Module-RdpBuiltIn-";
    private const string RdpResource = "SoulLink.BuiltinRdp.";
    private static volatile BuiltInRdpActivation? builtInRdp;
    private static volatile string? builtInRdpError;

    private static ISoulLinkRdpModule? BuiltInRdp => builtInRdp?.Instance;
    internal static string? BuiltInRdpError => builtInRdpError;

    private sealed record BuiltInRdpActivation(SoulLinkRdpPlugin Instance, string Directory, IDisposable PackageProof)
    {
        internal async Task StopAsync()
        {
            try { await Instance.StopAsync(); }
            finally
            {
                PackageProof.Dispose();
                RemoveCommunityDirectory(Directory);
            }
        }
    }

    private static async Task StartBuiltInRdpAsync()
    {
        if (App.IsCoopClient || !SoulLinkRdpModule.CanUseHost()) return;
        try
        {
            var activation = await Task.Run(LoadBuiltInRdp);
            if (activation == null)
            {
                builtInRdpError = "当前安装缺少随附的 SoulLink RDP 原生组件，请更新完整桌面程序。";
                return;
            }
            if (stopping)
            {
                await activation.StopAsync();
                return;
            }
            builtInRdp = activation;
            _ = Task.Run(CleanLegacyRdpCache);
        }
        catch (Exception error)
        {
            builtInRdpError = "随附的 SoulLink RDP 组件未能通过核验或初始化，请检查日志并更新完整桌面程序。";
            App.AppendErrorLog("SoulLinkRdp.BuiltIn", error);
        }
        finally
        {
            if (!stopping) NotifyChanged();
        }
    }

    private static async Task StopBuiltInRdpAsync()
    {
        var activation = builtInRdp;
        builtInRdp = null;
        if (activation == null) return;
        try { await activation.StopAsync(); }
        catch (Exception error) { App.AppendErrorLog("SoulLinkRdp.BuiltInStop", error); }
    }

    private static BuiltInRdpActivation? LoadBuiltInRdp()
    {
        var assembly = typeof(DesktopPlugins).Assembly;
        string? directory = null;
        IDisposable? registration = null;
        using var release = assembly.GetManifestResourceStream(RdpResource + "offer.json");
        using var bundle = assembly.GetManifestResourceStream(RdpResource + "package.zip");
        if (release == null && bundle == null) return null;
        if (release == null || bundle == null)
            throw new InvalidDataException("随附的 SoulLink RDP 组件不完整。");
        using var zip = ReadVerifiedBuiltInRdp(release, bundle, out string nativeVersion);

        try
        {
            directory = Directory.CreateTempSubdirectory(BuiltInRdpCachePrefix).FullName;
            var verified = SoulLinkRdpModule.VerifiedPayload.Read(zip);
            SoulLinkRdpModule.ExtractPayload(zip, directory, verified);
            string payload = Path.Combine(directory, A3PinnedNativeBundle.DeferredPackageDirectory);
            registration = SoulLinkRdpModule.RegisterVerifiedPayload(payload, verified);
            if (!SoulLinkRdpModule.SupportsConfiguredTargets(payload))
                throw new InvalidDataException("随附的 SoulLink RDP 原生组件不可用。");
            // The signed ZIP supplies the native files. The trusted managed entry
            // point is compiled into the host and always comes from this assembly.
            var instance = new SoulLinkRdpPlugin();
            instance.BindVerifiedPackage(payload);
            instance.Start();
            ApplicationLog.Write("rdp-native-startup", $"stage=builtin-ready native_release={nativeVersion}");
            return new(instance, directory, registration);
        }
        catch
        {
            registration?.Dispose();
            if (directory != null) RemoveCommunityDirectory(directory);
            throw;
        }
    }

    private static ZipArchive ReadVerifiedBuiltInRdp(Stream release, Stream bundle, out string version)
    {
        if (release.Length is < 1 or > CatalogLimit || bundle.Length is < 1 or > PackageLimit)
            throw new InvalidDataException("随附的 SoulLink RDP 组件不完整。");
        var offer = JsonSerializer.Deserialize<Offer>(release, Json);
        if (offer is not { Id: SoulLinkRdpModule.Id, IsOfficial: true, AuthorIdentity: { } author })
            throw new InvalidDataException("随附的 SoulLink RDP 发布身份无效。");
        VerifyOffer(offer);
        var bytes = new byte[(int)bundle.Length];
        bundle.ReadExactly(bytes);
        VerifyBundle(offer, bytes);
        var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        try
        {
            if (!SoulLinkRdpModule.ValidArchive(zip) ||
                zip.GetEntry(CommunityModulePackage.AuthorProofEntry) is not
                    { Length: > 0 and <= CommunityModulePackage.AuthorProofLimit } proof ||
                CommunityModulePackage.VerifyAuthor(zip, proof, author.Name) != author)
                throw new InvalidDataException("随附的 SoulLink RDP 作者签名无法核实。");
            version = offer.Version;
            return zip;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private static void CleanLegacyRdpCache()
    {
        try
        {
            // A fallback or overridden directory may be shared with another copy
            // of SoulLink. A rollback in progress must keep the older cache.
            string installation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppIdentity.ExeDir));
            string data = Path.Combine(installation, "data");
            string config = Path.Combine(data, "config.json");
            string? executable = Environment.ProcessPath;
            if (executable == null || !SoulLinkRdpModule.CanUseHost() || stopping ||
                App.IsMainUiQaFixture || App.IsNativeStartupQaFixture ||
                !SamePath(Path.GetFullPath(AppIdentity.DataDir), data) ||
                !SamePath(Path.GetFullPath(ConfigStore.ConfigPath), config) ||
                !InstallLayout.IsUnlinkedPath(Root) ||
                Directory.Exists(Path.Combine(installation, InstallLayout.TransactionDirectory)) ||
                new[] { "SoulLink.exe", "SoulLink-Stable.exe" }.Select(name => Path.Combine(installation, name))
                    .Any(path => !SamePath(path, executable) && File.Exists(path)) ||
                !Directory.Exists(Root)) return;

            string state = Path.Combine(Root, "module-" + SoulLinkRdpModule.Id + ".json");
            string[] archives = Directory.EnumerateFiles(Root, SoulLinkRdpModule.Id + "-*.zip")
                .Where(IsLegacyRdpArchive).ToArray();
            if (!File.Exists(state) && archives.Length == 0) return;
            if (!InstallLayout.IsUnlinkedPath(state) || archives.Any(path => !InstallLayout.IsUnlinkedPath(path))) return;
            foreach (var name in new[] { "SoulLink", "SoulLink-Stable" })
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Any(process => process.Id != Environment.ProcessId)) return; }
                finally { foreach (var process in processes) process.Dispose(); }
            }

            string update = Path.Combine(installation, InstallLayout.LockName);
            if (!InstallLayout.IsUnlinkedPath(update)) return;
            using var installLock = new FileStream(update, FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (Directory.Exists(Path.Combine(installation, InstallLayout.TransactionDirectory)) || stopping) return;
            if (File.Exists(state))
            {
                using (var source = File.OpenRead(state))
                {
                    if (source.Length > CatalogLimit) return;
                    var settings = JsonSerializer.Deserialize<Settings>(source, Json);
                    if (settings == null) return;
                    foreach (var offer in new[] { settings.Installed, settings.Pending, settings.Previous, settings.AuthorAnchor }
                        .OfType<Offer>())
                    {
                        if (offer.Id != SoulLinkRdpModule.Id) return;
                        VerifyOffer(offer, requireCompatibility: false);
                    }
                }
                File.Delete(state);
            }
            foreach (string archive in archives)
            {
                using (var source = File.OpenRead(archive))
                {
                    if (source.Length is < 1 or > PackageLimit ||
                        !Convert.ToHexString(SHA256.HashData(source)).Equals(
                            Path.GetFileNameWithoutExtension(archive)[(SoulLinkRdpModule.Id.Length + 1)..],
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                File.Delete(archive);
            }
            ApplicationLog.Write("rdp-native-startup", "stage=legacy-rdp-cache-cleaned");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or CryptographicException or ArgumentException)
        {
            // The built-in client stays available if an old cache is locked or
            // cannot be recognized. A later safe startup can try again.
            ApplicationLog.Write("rdp-native-startup", $"stage=legacy-rdp-cache-deferred error={error.GetType().Name}");
        }
    }

    private static bool IsLegacyRdpArchive(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        return stem.StartsWith(SoulLinkRdpModule.Id + "-", StringComparison.Ordinal) &&
            stem.Length == SoulLinkRdpModule.Id.Length + 65 &&
            stem.AsSpan(SoulLinkRdpModule.Id.Length + 1).IndexOfAnyExcept("0123456789abcdef") < 0;
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second),
            StringComparison.OrdinalIgnoreCase);
}
