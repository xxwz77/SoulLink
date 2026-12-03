using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SoulLink.Services;

internal static class ProtectedScheduledHelpers
{
    internal static readonly Version MinimumVersion = new(1, 0, 24);
    internal const string AgentVersionFile = "SoulLink.Agent.version";
    internal const string AreaName = "development-helpers";

    internal static string VersionDirectoryName(Version version) => "bgi-" + version.ToString(3);

    internal static string PathFor(string root, Version version) => Path.Combine(root, AreaName,
        VersionDirectoryName(version), EngineComponentVersions.AgentFile);

    internal static string[] InstalledCandidates(string root)
    {
        try
        {
            string area = Path.Combine(root, AreaName);
            if (!IsProtectedDirectory(root) || !IsProtectedDirectory(area)) return [];
            return Directory.EnumerateDirectories(area, "bgi-*")
                .Select(path => (path, name: Path.GetFileName(path)))
                .Where(entry => entry.name.StartsWith("bgi-", StringComparison.Ordinal))
                .Select(entry => (entry.path, version: Version.TryParse(entry.name[4..], out var version) &&
                    version.Build >= 0 && entry.name == VersionDirectoryName(version) ? version : null))
                .Where(entry => entry.version != null && IsProtectedDirectory(entry.path))
                .OrderByDescending(entry => entry.version)
                .Select(entry => Path.Combine(entry.path, EngineComponentVersions.AgentFile)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    internal static bool IsProtectedDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0 &&
            AdministratorsControl(directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
    }

    internal static bool AdministratorsControl(FileSystemSecurity security, bool allowTrustedInstaller = false,
        FileSystemRights? restrictedRights = null)
    {
        bool Trusted(SecurityIdentifier sid) => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || allowTrustedInstaller &&
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner)) return false;
        const FileSystemRights updates = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        const uint genericWriteOrAll = 0x50000000;
        uint writable = (uint)(restrictedRights ?? updates) | genericWriteOrAll;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                ((uint)rule.FileSystemRights & writable) != 0 && !Trusted((SecurityIdentifier)rule.IdentityReference)) return false;
        return true;
    }
}
