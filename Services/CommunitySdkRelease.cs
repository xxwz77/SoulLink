using System;
using System.Globalization;
using System.Linq;

namespace SoulLink.Services;

internal sealed record CommunitySdkRelease(string Version, long Size, string Sha256, string DownloadPath, string Signature)
{
    internal const string CatalogPath = CommunityModulePackage.RepositoryPath + "sdk/catalog";
    internal const int MaxCatalogBytes = 4 * 1024;
    internal const int MaxZipBytes = 8 * 1024 * 1024;
    internal const int MaxExpandedBytes = 32 * 1024 * 1024;
    internal const string FileNamePrefix = "SoulLink-Module-SDK-";

    internal static string PackagePath(string version) => CommunityModulePackage.RepositoryPath + "sdk/packages/" + version;
    internal static string FileName(string version) => FileNamePrefix + version + ".zip";

    internal static string[] PackageEntries(string version) =>
    [
        "README.md",
        "README.en.md",
        "global.json",
        $"packages/SoulLink.ModuleSdk.{version}.nupkg",
        $"packages/SoulLink.ModuleTemplates.{version}.nupkg",
        "samples/StatusExample/global.json",
        "samples/StatusExample/module.json",
        "samples/StatusExample/Program.cs",
        "samples/StatusExample/SoulLink.StatusExample.csproj",
        "samples/StatusExample/StatusExampleModule.cs",
        "tools/SoulLink.ModuleRepository.dll",
        "tools/SoulLink.ModuleRepository.deps.json",
        "tools/SoulLink.ModuleRepository.runtimeconfig.json",
        "tools/SoulLink.ModuleSdk.dll",
    ];

    internal string SignaturePayload() =>
        string.Join('\n', "module-sdk-v1", Version, Size.ToString(CultureInfo.InvariantCulture), Sha256, DownloadPath);

    internal bool IsValid()
    {
        if (!CommunityModulePackage.IsReleaseVersion(Version, out _) || Size is <= 0 or > MaxZipBytes ||
            Sha256 is not { Length: 64 } || !Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            DownloadPath != PackagePath(Version) || Signature is not { Length: 88 })
            return false;
        Span<byte> signature = stackalloc byte[64];
        return Convert.TryFromBase64String(Signature, signature, out int size) && size == signature.Length &&
            Signature == Convert.ToBase64String(signature);
    }
}
