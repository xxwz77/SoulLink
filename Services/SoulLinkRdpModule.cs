using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static class SoulLinkRdpModule
{
    internal enum HostBlock { None, Architecture, InteractiveDesktop, Executable, ConfigOverride, DataOverride, PortableConfig, Elevation }

    internal const string Id = "soullink-rdp";
    private const string PayloadDirectory = A3PinnedNativeBundle.DeferredPackageDirectory;
    private static readonly string[] NativeFiles =
    [
        "libc++.dll", "libunwind.dll", "soullink_official_login.dll",
        "soullink_official_login_a3_gpu.dll", "soullink_official_login_a3_wake.dll"
    ];
    private static readonly string[] LicenseFiles =
        ["LICENSE-IronRDP-APACHE", "LICENSE-IronRDP-MIT", "LICENSE-LLVM-MinGW.txt"];
    private static readonly ConcurrentDictionary<string, VerifiedPayload> VerifiedPackages =
        new(StringComparer.OrdinalIgnoreCase);

    internal sealed class VerifiedPayload
    {
        private readonly string[] _hashes;

        private VerifiedPayload(string[] hashes) => _hashes = hashes;

        // The input archive has already passed the signed release, ZIP digest and author checks.
        internal static VerifiedPayload Read(ZipArchive archive) => new(NativeFiles.Select(name =>
        {
            using var source = archive.GetEntry(PayloadDirectory + "/" + name)!.Open();
            return Convert.ToHexString(SHA256.HashData(source));
        }).ToArray());

        internal string[] ForWorker() => (string[])_hashes.Clone();

        // Only called after the worker has authenticated the parent and its bootstrap.
        internal static VerifiedPayload? FromWorker(string[]? hashes) =>
            hashes != null && hashes.Length == NativeFiles.Length &&
            hashes.All(hash => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
                ? new((string[])hashes.Clone()) : null;

        internal string? HashOf(string name)
        {
            int index = Array.IndexOf(NativeFiles, name);
            return index < 0 ? null : _hashes[index];
        }

        internal IEnumerable<(string Name, string Hash)> Files =>
            NativeFiles.Zip(_hashes);
    }

    internal static bool IsExtractedPackage(string path) =>
        string.Equals(Path.GetFileName(path), PayloadDirectory, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(Path.GetDirectoryName(path))?.StartsWith("SoulLink-Module-", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsBuiltInPackage(string path) =>
        IsExtractedPackage(path) &&
        Path.GetFileName(Path.GetDirectoryName(path))?.StartsWith(DesktopPlugins.BuiltInRdpCachePrefix,
            StringComparison.Ordinal) == true;

    internal static VerifiedPayload? ReadVerifiedPayload(string path) =>
        VerifiedPackages.TryGetValue(path, out var payload) ? payload : null;

    internal static IDisposable RegisterVerifiedPayload(string path, VerifiedPayload payload)
    {
        if (!IsExtractedPackage(path) || !VerifiedPackages.TryAdd(path, payload))
            throw new InvalidDataException("SoulLink RDP 原生组件的审核记录与安装目录不匹配。");
        return new PackageRegistration(path, payload);
    }

    private sealed class PackageRegistration(string path, VerifiedPayload payload) : IDisposable
    {
        public void Dispose() =>
            VerifiedPackages.TryRemove(new KeyValuePair<string, VerifiedPayload>(path, payload));
    }

    internal static ISoulLinkRdpModule? Active =>
        DesktopPlugins.GetActive(Id) as ISoulLinkRdpModule;

    internal static bool IsHostIdentity(string? name) =>
        string.Equals(name, "SoulLink", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "SoulLink-Stable", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHostImage(string? path) => Path.IsPathFullyQualified(path ?? "") &&
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) &&
        IsHostIdentity(Path.GetFileNameWithoutExtension(path));

    internal static bool CanUseHost() => ReadHostBlock() == HostBlock.None;

    internal static HostBlock ReadHostBlock() => EvaluateHost(
        OperatingSystem.IsWindows() && Environment.Is64BitProcess,
        Environment.UserInteractive, IsHostImage(Environment.ProcessPath),
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_CONFIG")),
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_DATA_DIR")),
        File.Exists(Path.Combine(AppIdentity.ExeDir, "config.portable.json")), IsAdministrator);

    internal static HostBlock EvaluateHost(bool windows64Bit, bool interactive, bool hostImage,
        bool configOverride, bool dataOverride, bool portableConfig, Func<bool> isAdministrator)
    {
        if (!windows64Bit) return HostBlock.Architecture;
        if (!interactive) return HostBlock.InteractiveDesktop;
        if (!hostImage) return HostBlock.Executable;
        if (configOverride) return HostBlock.ConfigOverride;
        if (dataOverride) return HostBlock.DataOverride;
        if (portableConfig) return HostBlock.PortableConfig;
        return isAdministrator() ? HostBlock.None : HostBlock.Elevation;
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static string? DescribeHostBlock(HostBlock block) => block switch
    {
        HostBlock.Architecture => "当前进程不支持 64 位 Windows RDP 组件。请运行 64 位 SoulLink 桌面版。",
        HostBlock.InteractiveDesktop => "当前进程未在可交互的 Windows 桌面运行。请在桌面打开 SoulLink。",
        HostBlock.Executable => "当前程序文件名不受 RDP 工作进程支持。请打开原文件名为 SoulLink.exe 或 SoulLink-Stable.exe 的桌面程序。",
        HostBlock.ConfigOverride => "本次运行通过 SOULLINK_CONFIG 使用了独立配置。请从常用桌面入口重新打开。",
        HostBlock.DataOverride => "本次运行通过 SOULLINK_DATA_DIR 使用了独立数据目录。请从常用桌面入口重新打开。",
        HostBlock.PortableConfig => "此程序目录存在 config.portable.json，当前配置模式无法启动 RDP 工作进程。请从常用桌面入口打开。",
        HostBlock.Elevation => "当前 SoulLink 进程未取得管理员权限。请退出当前实例，再选择「以管理员身份运行」。",
        _ => null
    };

    internal static bool ValidArchive(ZipArchive archive) =>
        archive.Entries.Count == NativeFiles.Length + LicenseFiles.Length + 2 &&
        NativeFiles.Concat(LicenseFiles).All(name =>
            archive.GetEntry(PayloadDirectory + "/" + name) is { Length: > 0 and <= 32 * 1024 * 1024 });

    internal static bool SupportsConfiguredTargets(string package)
    {
        using var baseline = A3PinnedNativeBundle.OpenDeferred(package, EnduranceSlot.A2);
        return baseline?.VerifyDeferredAbiWithoutSocket() == true && baseline.SupportsConfiguredTargets();
    }

    internal static void ExtractPayload(ZipArchive archive, string directory, VerifiedPayload verified)
    {
        string payload = Path.Combine(directory, PayloadDirectory);
        Directory.CreateDirectory(payload);
        foreach (string name in NativeFiles.Concat(LicenseFiles))
        {
            var entry = archive.GetEntry(PayloadDirectory + "/" + name)!;
            string target = Path.Combine(payload, name);
            entry.ExtractToFile(target);
            if (verified.HashOf(name) is not { } expected) continue;
            using var file = File.OpenRead(target);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(file)), expected, StringComparison.Ordinal))
                throw new InvalidDataException("SoulLink RDP 原生组件与已验证模块包不一致。");
        }
    }

    internal static bool IsPackagePath(string? path, string hostDirectory)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(path), PayloadDirectory, StringComparison.Ordinal)) return false;
        string? parent = Path.GetDirectoryName(path);
        return string.Equals(parent, hostDirectory, StringComparison.OrdinalIgnoreCase) ||
            (IsBuiltInPackage(path) &&
             string.Equals(Path.GetDirectoryName(parent), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                 StringComparison.OrdinalIgnoreCase));
    }
}
