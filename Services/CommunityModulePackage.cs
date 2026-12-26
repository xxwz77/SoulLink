using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.ModuleSdk;

namespace SoulLink.Services;

internal static class CommunityModulePackage
{
    internal const string Format = "community-v1";
    internal const string ManualFormat = "official-manual-v1";
    internal const string ManualPrefix = "manual-";
    internal const string MinimumHostVersion = "5.4.12";
    internal const string AuthoredMinimumHostVersion = "5.5.4";
    internal const string AuthorProofEntry = "author-signature.json";
    internal const int AuthorProofLimit = 2048;
    internal const string RepositoryPath = "/api/remote/desktop/plugins/";
    internal const int PackageLimit = 32 * 1024 * 1024;
    internal const int ExpandedLimit = 64 * 1024 * 1024;
    internal const int WorkerExpandedLimit = 192 * 1024 * 1024;
    internal const int WorkerPackageLimit = 128 * 1024 * 1024;
    internal const string WorkerEntry = "worker/SoulLink.Worker.exe";
    internal static bool ValidWorkerArchive(ZipArchive zip)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = WorkerExpandedLimit;
        if (zip.Entries.Count is < 3 or > 256 || zip.GetEntry(WorkerEntry) == null) return false;
        foreach (var file in zip.Entries)
        {
            string name = file.FullName;
            if (!paths.Add(name) || file.Length <= 0 || (remaining -= file.Length) < 0) return false;
            if (name is "plugin.dll" or CommunityModulePackage.AuthorProofEntry) continue;
            if (!name.StartsWith("worker/", StringComparison.Ordinal) || name.Length > 180 ||
                name.Split('/').Any(part => part.Length == 0 || part[0] == '.' || part.EndsWith('.') ||
                    part.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-' or '(' or ')' or '【' or '】')) ||
                    IsDevice(part.Split('.')[0].ToUpperInvariant()))) return false;
        }
        return paths.Contains("plugin.dll") && paths.Contains(CommunityModulePackage.AuthorProofEntry);
        static bool IsDevice(string s) => s is "NUL" or "PRN" or "AUX" or "CON" ||
            s.Length == 4 && s[..3] is "COM" or "LPT" && char.IsDigit(s[3]);
    }

    internal const int EntryLimit = 256;
    internal const string OfflineExtension = ".soullink-module";
    internal const string OfflineReleaseEntry = "release.json";
    internal const string OfflinePackageEntry = "module.zip";
    internal const int OfflineReleaseLimit = 64 * 1024;

    internal readonly record struct SignedEntry(string Path, long Size, string Sha256);
    internal sealed record AuthorIdentity(string Name, string Fingerprint);

    internal static string RequiredHostVersion(ModulePackageManifest manifest) => manifest.Author != null
        ? AuthoredMinimumHostVersion : manifest.UiPlacement == null ? MinimumHostVersion : ModuleUiPlacement.MinimumHostVersion;

    internal static bool IsReservedId(string id) => id is "mojan" or "route-update" or "route-upload" or "game-automation" or "map-tracking" or "route-studio" or "gathering" or "executor-maps" or "coop-pots"
        or "primary-session-remote" or "miyoushe" or "hoyolab" or "bgi-trusted-update" or "bgi-anomaly" or "bgi-js-repository" or "bgi-task-edit" or "game-archive" or "coop-dogfood" or "nexus-bgi-holder"
        or "experimental" or "freerdp" or "soullink-rdp" or "message-subscriptions" or "qq-bot" or "time-calibration" or "rdp-explorer" or "rdp-file-drop"
        or "notify-bark" or "notify-dingtalk" or "notify-discord-bot" or "notify-discord-webhook" or "notify-email"
        or "notify-feishu" or "notify-gotify" or "notify-meow" or "notify-onebot" or "notify-serverchan"
        or "notify-telegram" or "notify-webhook" or "notify-websocket" or "notify-wechat-clawbot"
        or "notify-windows" or "notify-work-weixin" or "notify-xxtui";

    internal static bool IsReleaseVersion(string? value, out Version version)
    {
        if (value is { Length: > 0 and <= 29 } && Version.TryParse(value, out var parsed) &&
            parsed.Build is >= 0 and <= 999_999_999 && parsed.Major <= 999_999_999 && parsed.Minor <= 999_999_999 &&
            parsed.Revision < 0 && parsed.ToString(3) == value)
        {
            version = parsed;
            return true;
        }
        version = new Version();
        return false;
    }

    internal static string BundleMessage(string legacyFields) => string.Join('\n', Format, legacyFields);

    internal static string ManualBundleMessage(string legacyFields) => string.Join('\n', ManualFormat, legacyFields);

    internal static string AuthorBindingMessage(string signedRelease, string author, string fingerprint)
        => string.Join('\n', "soullink-author-binding-v1", signedRelease, author, fingerprint);

    internal static bool IsFingerprint(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool SameAuthorName(string first, string second) =>
        string.Equals(first.Normalize(NormalizationForm.FormKC), second.Normalize(NormalizationForm.FormKC),
            StringComparison.OrdinalIgnoreCase);

    internal static void RequireAuthorContinuity(AuthorIdentity? known, AuthorIdentity? next)
    {
        if (known != null && (next == null || known.Fingerprint != next.Fingerprint || !SameAuthorName(known.Name, next.Name)))
            throw new InvalidDataException("模块作者或公钥与已核实的版本不一致。");
    }

    internal static void RejectSharedAuthorName(AuthorIdentity known, AuthorIdentity next)
    {
        if (known.Fingerprint != next.Fingerprint && SameAuthorName(known.Name, next.Name))
            throw new InvalidDataException("此模块作者名称已由另一把签名公钥登记。");
    }

    internal static byte[] AuthorMessage(IEnumerable<SignedEntry> entries)
    {
        var data = new StringBuilder("soullink-author-package-v1\n");
        foreach (var entry in entries.OrderBy(entry => entry.Path, StringComparer.Ordinal))
            data.Append(entry.Path).Append('\n').Append(entry.Size.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(entry.Sha256).Append('\n');
        return Encoding.UTF8.GetBytes(data.ToString());
    }

    internal static ModulePackageManifest Inspect(byte[] bytes, string? destination = null)
        => Inspect(bytes, out _, destination);

    internal static ModulePackageManifest Inspect(byte[] bytes, out AuthorIdentity? author, string? destination = null)
    {
        author = null;
        if (bytes.Length is <= 0 or > PackageLimit) throw InvalidPackage();
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 2 or > EntryLimit) throw InvalidPackage();

        var paths = new Dictionary<string, (string Name, bool Directory, bool Explicit)>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            bool directory = entry.FullName.EndsWith('/');
            string name = directory ? entry.FullName[..^1] : entry.FullName;
            int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!ModulePackageManifest.IsSafeRelativePath(name) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType != 0 && unixType != (directory ? 0x4000 : 0x8000) ||
                !directory && (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 ||
                entry.Length < 0 || entry.Length > ExpandedLimit - total || directory && entry.Length != 0)
                throw InvalidPackage();
            total += entry.Length;
            Register(name, directory, explicitEntry: true);
            for (int slash = name.LastIndexOf('/'); slash >= 0; slash = name.LastIndexOf('/'))
            {
                name = name[..slash];
                Register(name, directory: true, explicitEntry: false);
            }
            if (!directory) files.Add(entry.FullName, entry);
        }

        if (!files.TryGetValue(ModulePackageManifest.FileName, out var manifestEntry) ||
            manifestEntry.Length is <= 0 or > ModulePackageManifest.MaximumBytes)
            throw InvalidPackage();
        using var manifestStream = new MemoryStream(ReadEntry(manifestEntry), writable: false);
        var manifest = ModulePackageManifest.Read(manifestStream);
        if (!files.TryGetValue(manifest.EntryAssembly, out var assembly) || assembly.Length == 0 ||
            IsReservedId(manifest.Id) || !IsReleaseVersion(manifest.Version, out _) ||
            manifest.Name.Length > 64 || manifest.Description.Length > 240)
            throw InvalidPackage();
        if (manifest.Experimental)
            throw new InvalidDataException("社区模块 SDK v1 暂不支持标记为实验性的模块。");

        if (paths.ContainsKey(AuthorProofEntry) != (manifest.Author != null))
            throw new InvalidDataException("社区模块的作者与作者签名必须同时存在。");
        if (manifest.Author is { } authorName)
        {
            if (!files.TryGetValue(AuthorProofEntry, out var proof) || proof.Length is <= 0 or > AuthorProofLimit)
                throw new InvalidDataException("社区模块的作者签名文件无效。");
            author = VerifyAuthor(archive: zip, proof, authorName);
            if (destination == null) return manifest;
        }

        foreach (var (name, entry) in files)
        {
            if (destination == null)
            {
                CopyEntry(entry, Stream.Null);
                continue;
            }
            string output = Path.GetFullPath(name, destination);
            if (!output.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw InvalidPackage();
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            CopyEntry(entry, target);
        }
        return manifest;

        void Register(string name, bool directory, bool explicitEntry)
        {
            if (paths.TryGetValue(name, out var existing))
            {
                if (existing.Name != name || !existing.Directory || !directory || existing.Explicit && explicitEntry)
                    throw InvalidPackage();
                explicitEntry |= existing.Explicit;
            }
            paths[name] = (name, directory, explicitEntry);
        }
    }

    internal static AuthorIdentity VerifyAuthor(ZipArchive archive, ZipArchiveEntry proof, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(ReadEntry(proof), new JsonDocumentOptions { MaxDepth = 3 });
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2 ||
                !data.TryGetProperty("publicKey", out var publicKey) || !data.TryGetProperty("signature", out var signature) ||
                publicKey.ValueKind != JsonValueKind.String || signature.ValueKind != JsonValueKind.String ||
                publicKey.GetString() is not { Length: <= 256 } keyValue || signature.GetString() is not { Length: 88 } signatureValue)
                throw InvalidAuthor();
            byte[] keyBytes = Convert.FromBase64String(keyValue);
            byte[] signatureBytes = Convert.FromBase64String(signatureValue);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(keyBytes, out int read);
            if (read != keyBytes.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
                !keyBytes.AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()) || signatureBytes.Length != 64)
                throw InvalidAuthor();

            var entries = new List<SignedEntry>(archive.Entries.Count - 1);
            foreach (var entry in archive.Entries)
            {
                if (ReferenceEquals(entry, proof)) continue;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                CopyEntry(entry, Stream.Null, hash);
                entries.Add(new(entry.FullName, entry.Length, Convert.ToHexStringLower(hash.GetHashAndReset())));
            }
            if (!key.VerifyData(AuthorMessage(entries), signatureBytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw InvalidAuthor();
            return new(name, Convert.ToHexStringLower(SHA256.HashData(keyBytes)));
        }
        catch (Exception error) when (error is JsonException or CryptographicException or FormatException)
        {
            throw new InvalidDataException("社区模块的作者签名无效。", error);
        }
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var buffer = new MemoryStream((int)entry.Length);
        CopyEntry(entry, buffer);
        return buffer.ToArray();
    }

    private static void CopyEntry(ZipArchiveEntry entry, Stream target, IncrementalHash? hash = null)
    {
        using var source = entry.Open();
        Span<byte> buffer = stackalloc byte[16 * 1024];
        long remaining = entry.Length;
        while (remaining > 0)
        {
            var chunk = buffer[..(int)Math.Min(remaining, buffer.Length)];
            source.ReadExactly(chunk);
            target.Write(chunk);
            hash?.AppendData(chunk);
            remaining -= chunk.Length;
        }
        if (source.ReadByte() != -1) throw InvalidPackage();
    }

    private static InvalidDataException InvalidPackage() => new("社区模块包内容无效。");
    private static InvalidDataException InvalidAuthor() => new("社区模块的作者签名无效。");
}
