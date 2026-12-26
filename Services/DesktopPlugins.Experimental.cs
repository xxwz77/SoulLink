using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class DesktopPlugins
{
    private const string BundledExperimentalModule = "qq-bot";
    private const string DevFreeRdpAuthor = "SoulLink DEV";

    private sealed record BundledOffer(Offer Offer, byte[]? Package, string? PackagePath = null);

    private sealed record RepositoryOffers(IReadOnlyDictionary<string, Offer> Published, BundledOffer? Preview = null)
    {
        internal BundledOffer? FreeRdpPreview { get; init; }
        internal IReadOnlyDictionary<string, Offer> Visible => SelectVisible(ExperimentalModule.Enabled);

        internal IReadOnlyDictionary<string, Offer> SelectVisible(bool experimentalEnabled)
        {
            var qqPreview = experimentalEnabled ? Preview : null;
            if (qqPreview == null && FreeRdpPreview == null) return Published;
            var visible = new Dictionary<string, Offer>(Published, StringComparer.Ordinal);
            if (qqPreview != null) visible[qqPreview.Offer.Id] = qqPreview.Offer;
            if (FreeRdpPreview is { } freeRdp) visible[freeRdp.Offer.Id] = freeRdp.Offer;
            return visible;
        }

        internal BundledOffer? PreviewFor(Offer? offer)
            => offer != null && Preview?.Offer == offer ? Preview : offer != null && FreeRdpPreview?.Offer == offer ? FreeRdpPreview : null;
    }

    private static bool AllowsDevFreeRdpPreview(string installationDirectory)
        => !AppIdentity.Name.Contains("stable", StringComparison.OrdinalIgnoreCase)
            && !installationDirectory.Contains("stable", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(installationDirectory, ".soullink-dev"));

    private static async Task<BundledOffer?> ReadDevFreeRdpOfferAsync(string installationDirectory,
        IReadOnlyDictionary<string, Offer> published, CancellationToken ct)
    {
        if (!AllowsDevFreeRdpPreview(installationDirectory)
            || FindSlot(ExperimentalModule.FreeRdpId)?.KnownAuthor is { Author: not DevFreeRdpAuthor }) return null;
        try
        {
            var root = Path.Combine(installationDirectory, "experimental-modules");
            var directory = Path.Combine(root, ExperimentalModule.FreeRdpId);
            if (!IsBundledEntry(root, directory: true) || !IsBundledEntry(directory, directory: true)) return null;
            var release = await ReadBundledFileAsync(Path.Combine(directory, "offer.json"), CatalogLimit, ct).ConfigureAwait(false);
            var offer = JsonSerializer.Deserialize<Offer>(release, Json);
            if (offer is not { Id: ExperimentalModule.FreeRdpId, IsOfficial: true, PresentationSignature: not null }) return null;
            VerifyOffer(offer);
            if (published.TryGetValue(offer.Id, out var current) && Version.Parse(offer.Version) <= Version.Parse(current.Version))
                return null;
            string packagePath = Path.Combine(directory, "package.zip");
            if (!IsBundledEntry(packagePath, directory: false) || new FileInfo(packagePath).Length != offer.Size) return null;
            ct.ThrowIfCancellationRequested();
            return new(offer, null, packagePath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static async Task<BundledOffer?> ReadExperimentalOfferAsync(string installationDirectory,
        IReadOnlyDictionary<string, Offer> published, bool experimentalEnabled, Version hostVersion, CancellationToken ct)
    {
        if (!experimentalEnabled || hostVersion.Build <= 0 ||
            !published.TryGetValue(BundledExperimentalModule, out var current) || !current.IsOfficial)
            return null;

        try
        {
            var root = Path.Combine(installationDirectory, "experimental-modules");
            var directory = Path.Combine(root, BundledExperimentalModule);
            if (!IsBundledEntry(root, directory: true) || !IsBundledEntry(directory, directory: true)) return null;
            var release = await ReadBundledFileAsync(Path.Combine(directory, "offer.json"), CatalogLimit, ct).ConfigureAwait(false);
            var offer = JsonSerializer.Deserialize<Offer>(release, Json);
            if (offer is not { Id: BundledExperimentalModule, IsOfficial: true, PresentationSignature: not null }) return null;
            VerifyOffer(offer);
            if (Version.Parse(offer.Version) <= Version.Parse(current.Version)) return null;
            var package = await ReadBundledFileAsync(Path.Combine(directory, "package.zip"), (int)offer.Size, ct).ConfigureAwait(false);
            VerifyInstallPackage(offer, package);
            ct.ThrowIfCancellationRequested();
            return new(offer, package);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool IsBundledEntry(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        return !attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory) == directory;
    }

    private static async Task<byte[]> ReadBundledFileAsync(string path, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsBundledEntry(path, directory: false)) throw new InvalidDataException("随包模块文件无效。");
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, useAsync: true);
        if (source.Length <= 0 || source.Length > limit) throw new InvalidDataException("随包模块文件大小无效。");
        byte[] bytes = new byte[(int)source.Length];
        await source.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (source.ReadByte() != -1) throw new InvalidDataException("随包模块文件已变更。");
        return bytes;
    }

    private static bool CanReadRepositoryOffer(Offer? offer, BundledOffer? preview)
        => preview?.Offer is not { Id: BundledExperimentalModule } qqOffer || qqOffer != offer || ExperimentalModule.Enabled;

    private static async Task<byte[]> ReadRepositoryPackageAsync(Offer offer, BundledOffer? preview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (offer.IsManual) throw new InvalidOperationException("此模块只能从文件导入。");
        if (preview?.Offer == offer)
        {
            if (!CanReadRepositoryOffer(offer, preview))
                throw new InvalidOperationException("请启用 Experimental 后重新检查模块仓库。");
            if (preview.Package is { } bundled) return bundled;
            if (offer.Id != ExperimentalModule.FreeRdpId || !AllowsDevFreeRdpPreview(AppIdentity.ExeDir)
                || preview.PackagePath is not { } packagePath)
                throw new InvalidOperationException("FreeRDP 本地预览仅在开发版可用。");
            string root = Path.Combine(AppIdentity.ExeDir, "experimental-modules");
            string directory = Path.Combine(root, ExperimentalModule.FreeRdpId);
            if (packagePath != Path.Combine(directory, "package.zip")
                || !IsBundledEntry(root, directory: true) || !IsBundledEntry(directory, directory: true))
                throw new InvalidDataException("FreeRDP 本地预览目录无效。");
            return await ReadBundledFileAsync(packagePath, (int)offer.Size, ct).ConfigureAwait(false);
        }
        using var response = await RemoteLink.OpenDesktopPluginAsync(offer.DownloadPath, ct).ConfigureAwait(false);
        return await ReadBoundedAsync(response, (int)offer.Size, ct).ConfigureAwait(false);
    }
}
