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

    private sealed record BundledOffer(Offer Offer, byte[] Package);

    private sealed record RepositoryOffers(IReadOnlyDictionary<string, Offer> Published, BundledOffer? Preview = null)
    {
        internal IReadOnlyDictionary<string, Offer> Visible => SelectVisible(ExperimentalModule.Enabled);

        internal IReadOnlyDictionary<string, Offer> SelectVisible(bool experimentalEnabled) =>
            experimentalEnabled && Preview is { } preview
                ? new Dictionary<string, Offer>(Published, StringComparer.Ordinal) { [preview.Offer.Id] = preview.Offer }
                : Published;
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

    private static async Task<byte[]> ReadRepositoryPackageAsync(Offer offer, BundledOffer? preview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (preview?.Offer == offer)
        {
            if (!ExperimentalModule.Enabled) throw new InvalidOperationException("请启用 Experimental 后重新检查模块仓库。");
            return preview.Package;
        }
        using var response = await RemoteLink.OpenDesktopPluginAsync(offer.DownloadPath, ct).ConfigureAwait(false);
        return await ReadBoundedAsync(response, (int)offer.Size, ct).ConfigureAwait(false);
    }
}
