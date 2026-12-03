using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

internal static class ScheduledHelperInstaller
{
    private const string SetupFile = "SoulLink.BrokerSetup.exe";
    private const uint ReadData = 0x80000000, ReadAttributes = 0x80;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const int FileAttributeTagInfo = 9;

    internal static int Install(string setupPath, string installRoot, Version expectedMinimum)
    {
        var tools = Directory.GetParent(Path.GetFullPath(setupPath));
        if (tools?.Parent is not { } package || !tools.Name.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(setupPath).Equals(SetupFile, StringComparison.OrdinalIgnoreCase)) return 2;

        using var sourceDirectories = DirectoryPins.Open(tools);
        if (sourceDirectories == null) return 7;
        using var setup = OpenSource(setupPath);
        string mainPath = Path.Combine(package.FullName, "SoulLink.exe");
        if (!File.Exists(mainPath)) mainPath = Path.Combine(package.FullName, "SoulLink-Stable.exe");
        using var main = OpenSource(mainPath);
        string agentPath = Path.Combine(package.FullName, EngineComponentVersions.AgentFile);
        using var agent = OpenSource(agentPath);
        string versionPath = Path.Combine(package.FullName, ProtectedScheduledHelpers.AgentVersionFile);
        string requiredPath = Path.Combine(package.FullName, EngineComponentVersions.AgentRequiredFile);
        using var versionMarker = OpenSource(versionPath);
        using var requiredMarker = OpenSource(requiredPath);
        if (setup == null || main == null || agent == null || versionMarker == null || requiredMarker == null ||
            EngineComponentVersions.Read(setupPath, SetupFile) == null || EngineComponentVersions.Read(mainPath, "SoulLink.exe") == null ||
            EngineComponentVersions.Read(agentPath, EngineComponentVersions.AgentFile) is not { } version ||
            EngineComponentVersions.ReadMarker(versionPath) != version ||
            EngineComponentVersions.ReadMarker(requiredPath) is not { } required ||
            version < ProtectedScheduledHelpers.MinimumVersion || version < required || version < expectedMinimum)
            return 7;

        var installation = new DirectoryInfo(installRoot);
        if (installation.Parent is not { } parent) return 8;
        using var parentDirectories = DirectoryPins.Open(parent);
        const FileSystemRights modifyChildren = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (parentDirectories == null || !ProtectedScheduledHelpers.AdministratorsControl(
            parent.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            allowTrustedInstaller: true, restrictedRights: modifyChildren)) return 8;

        if (!EnsureProtectedDirectory(installation.FullName)) return 8;
        string area = Path.Combine(installation.FullName, ProtectedScheduledHelpers.AreaName);
        if (!EnsureProtectedDirectory(area)) return 8;
        using var gate = new FileStream(Path.Combine(area, ".scheduled-helper-install.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        string target = ProtectedScheduledHelpers.PathFor(installation.FullName, version);
        string directory = Path.GetDirectoryName(target)!;
        if (!EnsureProtectedDirectory(directory)) return 8;
        using var targetDirectories = DirectoryPins.Open(new DirectoryInfo(directory));
        if (targetDirectories == null) return 8;

        if (File.Exists(target) || Directory.Exists(target)) return IsProtectedAgent(target, version) ? 0 : 8;
        string staging = Path.Combine(directory, ".agent-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                agent.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            var security = new FileSecurity();
            Protect(security, InheritanceFlags.None);
            new FileInfo(staging).SetAccessControl(security);
            if (!IsProtectedAgent(staging, version)) return 8;
            File.Move(staging, target);
            return 0;
        }
        finally { File.Delete(staging); }
    }

    private static bool IsProtectedAgent(string path, Version version)
    {
        using var file = OpenSource(path);
        return file != null && ProtectedScheduledHelpers.AdministratorsControl(file.GetAccessControl()) &&
            EngineComponentVersions.Read(path, EngineComponentVersions.AgentFile) == version;
    }

    private static bool EnsureProtectedDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            var acl = new DirectorySecurity();
            Protect(acl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            directory.Create(acl);
        }
        return ProtectedScheduledHelpers.IsProtectedDirectory(path);
    }

    private static void Protect(FileSystemSecurity acl, InheritanceFlags inheritance)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        acl.SetOwner(administrators);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var principal in new[] { system, administrators, users })
            acl.AddAccessRule(new FileSystemAccessRule(principal,
                principal == users ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
    }

    private static FileStream? OpenSource(string path)
    {
        var handle = CreateFile(path, ReadData, FileShare.Read, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (HasExpectedAttributes(handle, directory: false)) return new FileStream(handle, FileAccess.Read);
        handle.Dispose();
        return null;
    }

    private static bool HasExpectedAttributes(SafeFileHandle handle, bool directory) => !handle.IsInvalid &&
        GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, (uint)Marshal.SizeOf<AttributeTag>()) &&
        (info.Attributes & FileAttributes.ReparsePoint) == 0 && ((info.Attributes & FileAttributes.Directory) != 0) == directory;

    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = new();

        internal static DirectoryPins? Open(DirectoryInfo directory)
        {
            string root = directory.Root.FullName;
            if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed) return null;
            var parents = new Stack<string>();
            for (DirectoryInfo? current = directory; current != null; current = current.Parent) parents.Push(current.FullName);
            var pins = new DirectoryPins();
            foreach (string path in parents)
            {
                var handle = CreateFile(path, ReadAttributes, FileShare.Read | FileShare.Write, IntPtr.Zero,
                    OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
                pins._handles.Add(handle);
                if (HasExpectedAttributes(handle, directory: true)) continue;
                pins.Dispose();
                return null;
            }
            return pins;
        }

        public void Dispose()
        {
            for (int i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal FileAttributes Attributes; internal uint ReparseTag; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, uint size);
}
