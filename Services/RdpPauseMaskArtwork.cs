using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Principal;
using SoulLink.Models;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Services;

internal static class RdpPauseMaskArtwork
{
    internal const int MaximumBytes = RdpMaskArtworkCache.MaximumBytes;
    private static readonly ConcurrentDictionary<Guid, string> SharedRevisions = new();

    private static string PathFor(Guid revision) =>
        Path.Combine(ConfigStore.ConfigDir, "rdp-mask-artwork", $"{revision:N}.jpg");

    internal static byte[] Encode(string source)
    {
        var image = CustomArtworkStore.LoadImage(source);
        double scale = Math.Min(1920d / image.PixelWidth, 1080d / image.PixelHeight);
        if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        var pixels = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        var frame = BitmapFrame.Create(pixels, null, null, null);
        foreach (int quality in new[] { 88, 80, 70, 60 })
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(frame);
            using var output = new MemoryStream();
            encoder.Save(output);
            if (output.Length <= MaximumBytes) return output.ToArray();
        }
        throw new InvalidDataException("图片压缩后仍超过 2 MiB，请选择较小的图片。");
    }

    internal static bool HasImage(Guid revision) => revision != Guid.Empty && File.Exists(PathFor(revision));

    internal static Guid Save(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes) throw new InvalidDataException("遮罩图片大小无效。");
        var revision = Guid.NewGuid();
        string path = PathFor(revision);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
        }
        catch
        {
            Delete(revision);
            throw;
        }
        return revision;
    }

    internal static byte[]? Read(Guid revision)
    {
        if (revision == Guid.Empty) return null;
        try
        {
            using var file = new FileStream(PathFor(revision), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaximumBytes) return null;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool TryPublishShared(Guid revision, SecurityIdentifier reader, out string digest)
    {
        digest = "";
        if (revision == Guid.Empty) return false;
        if (SharedRevisions.TryGetValue(revision, out var known) && RdpMaskArtworkCache.TryReuse(known, reader))
        {
            digest = known;
            return true;
        }
        if (Read(revision) is not { } jpeg || !RdpMaskArtworkCache.TryPublish(jpeg, reader, out digest)) return false;
        SharedRevisions[revision] = digest;
        return true;
    }

    internal static void Delete(Guid revision)
    {
        if (revision == Guid.Empty) return;
        SharedRevisions.TryRemove(revision, out _);
        try { File.Delete(PathFor(revision)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void DeleteIfUnused(AppConfig config, Guid revision)
    {
        if (revision == Guid.Empty || config.Settings.RdpTransportPauseMask?.ImageRevision == revision ||
            config.Settings.RdpFrontendPauseMask?.ImageRevision == revision ||
            config.Accounts.Any(account => account.RdpTransportPauseMask?.ImageRevision == revision ||
                account.RdpFrontendPauseMask?.ImageRevision == revision)) return;
        Delete(revision);
    }
}
