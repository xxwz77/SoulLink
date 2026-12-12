using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static class SoulLinkRdpModule
{
    internal const string Id = "soullink-rdp";
    private const string PayloadDirectory = A3PinnedNativeBundle.DeferredPackageDirectory;
    private static readonly (string Name, string? Sha256)[] Payload =
    [
        ("libc++.dll", A3PinnedNativeBundle.LibCppHash),
        ("libunwind.dll", A3PinnedNativeBundle.LibUnwindHash),
        ("soullink_official_login.dll", A3PinnedNativeBundle.DeferredPackageHash),
        ("soullink_official_login_a3_gpu.dll", A3PinnedNativeBundle.A3GpuHash),
        ("soullink_official_login_a3_wake.dll", A3PinnedNativeBundle.A3InputWakeHash),
        ("LICENSE-IronRDP-APACHE", null),
        ("LICENSE-IronRDP-MIT", null),
        ("LICENSE-LLVM-MinGW.txt", null)
    ];

    internal static ISoulLinkRdpModule? Active =>
        DesktopPlugins.GetActive(Id) as ISoulLinkRdpModule;

    internal static bool IsHostIdentity(string? name) =>
        string.Equals(name, "SoulLink", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "SoulLink-Stable", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHostImage(string? path) => Path.IsPathFullyQualified(path ?? "") &&
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) &&
        IsHostIdentity(Path.GetFileNameWithoutExtension(path));

    internal static bool CanUseHost()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || !Environment.UserInteractive ||
            !IsHostImage(Environment.ProcessPath) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_CONFIG")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_DATA_DIR")) ||
            File.Exists(Path.Combine(AppIdentity.ExeDir, "config.portable.json"))) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool ValidArchive(ZipArchive archive) =>
        archive.Entries.Count == Payload.Length + 2 &&
        Payload.All(file => archive.GetEntry(PayloadDirectory + "/" + file.Name) is { Length: > 0 and <= 32 * 1024 * 1024 });

    internal static bool SupportsConfiguredTargets(string package)
    {
        using var file=File.OpenRead(Path.Combine(package,"soullink_official_login.dll"));
        return Convert.ToHexString(SHA256.HashData(file)) is
            A3PinnedNativeBundle.DeferredPackageHash or A3PinnedNativeBundle.DeferredV4Hash or A3PinnedNativeBundle.ConfiguredTargetsV1Hash;
    }

    internal static bool IsPreviousPayloadHash(string expected, string observed) => expected switch
    {
        A3PinnedNativeBundle.DeferredPackageHash => observed is
            A3PinnedNativeBundle.LegacyDeferredPackageHash or A3PinnedNativeBundle.ConfiguredTargetsV1Hash or A3PinnedNativeBundle.DeferredV4Hash,
        A3PinnedNativeBundle.A3GpuHash => observed is A3PinnedNativeBundle.A3GpuV1Hash or A3PinnedNativeBundle.A3GpuV2Hash or
            A3PinnedNativeBundle.A3GpuV3Hash or A3PinnedNativeBundle.A3GpuV4Hash or A3PinnedNativeBundle.A3GpuV5Hash or A3PinnedNativeBundle.A3GpuV6Hash,
        A3PinnedNativeBundle.A3InputWakeHash => observed is A3PinnedNativeBundle.A3InputWakeV1Hash or A3PinnedNativeBundle.A3InputWakeV4Hash,
        _ => false
    };

    internal static void ExtractPayload(ZipArchive archive, string directory, Version version)
    {
        string payload = Path.Combine(directory, PayloadDirectory);
        Directory.CreateDirectory(payload);
        foreach (var (name, hash) in Payload)
        {
            var entry = archive.GetEntry(PayloadDirectory + "/" + name)!;
            string target = Path.Combine(payload, name);
            entry.ExtractToFile(target);
            if (hash == null) continue;
            using var file = File.OpenRead(target);
            string expected = hash switch
            {
                A3PinnedNativeBundle.DeferredPackageHash when version < new Version(1, 0, 2) => version < new Version(1, 0, 1)
                    ? A3PinnedNativeBundle.LegacyDeferredPackageHash : A3PinnedNativeBundle.ConfiguredTargetsV1Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 2) => A3PinnedNativeBundle.A3GpuV1Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 3) => A3PinnedNativeBundle.A3GpuV2Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 4) => A3PinnedNativeBundle.A3GpuV3Hash,
                A3PinnedNativeBundle.A3InputWakeHash when version < new Version(1, 0, 2) => A3PinnedNativeBundle.A3InputWakeV1Hash,
                A3PinnedNativeBundle.DeferredPackageHash when version < new Version(1, 0, 5) => A3PinnedNativeBundle.DeferredV4Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 5) => A3PinnedNativeBundle.A3GpuV4Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 6) => A3PinnedNativeBundle.A3GpuV5Hash,
                A3PinnedNativeBundle.A3GpuHash when version < new Version(1, 0, 7) => A3PinnedNativeBundle.A3GpuV6Hash,
                A3PinnedNativeBundle.A3InputWakeHash when version < new Version(1, 0, 5) => A3PinnedNativeBundle.A3InputWakeV4Hash,
                _ => hash
            };
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(file)), expected, StringComparison.Ordinal))
                throw new InvalidDataException("SoulLink RDP 原生组件与本版宿主的审核记录不一致。");
        }
    }

    internal static bool IsPackagePath(string? path, string hostDirectory)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(path), PayloadDirectory, StringComparison.Ordinal)) return false;
        string? parent = Path.GetDirectoryName(path);
        return string.Equals(parent, hostDirectory, StringComparison.OrdinalIgnoreCase) ||
            (Path.GetFileName(parent)?.StartsWith("SoulLink-Module-", StringComparison.Ordinal) == true &&
             string.Equals(Path.GetDirectoryName(parent), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                 StringComparison.OrdinalIgnoreCase));
    }
}
