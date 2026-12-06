using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using SoulLink.Relay;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal static class FreeRdpMaskHelper
{
    private const string Resource = "SoulLink.FreeRdp.RemoteMask.exe";
    private const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Access;
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemUser = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    internal static bool IsEmbedded => typeof(FreeRdpMaskHelper).Assembly.GetManifestResourceInfo(Resource) != null;

    internal static FileStream Open()
    {
        using var payload = typeof(FreeRdpMaskHelper).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("模块缺少内置遮罩助手。");
        byte[] hash = SHA256.HashData(payload);
        string root = BrokerInstall.Root;
        VerifyRoot(root);
        var area = EnsureProtectedDirectory(Path.Combine(root, SessionExplorer.RemoteMaskDirectory));
        var version = EnsureProtectedDirectory(Path.Combine(area, Convert.ToHexString(hash)));
        var path = Path.Combine(version, SessionExplorer.RemoteMaskImage);

        if (!File.Exists(path))
        {
            if (!Environment.IsPrivilegedProcess) throw new UnauthorizedAccessException("需要写入受保护的遮罩助手目录。");
            payload.Position = 0;
            Extract(path, payload);
        }

        var file = new FileInfo(path);
        if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new UnauthorizedAccessException("遮罩助手文件路径未通过核验。");

        var image = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!ProtectedScheduledHelpers.AdministratorsControl(image.GetAccessControl())
                || !CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(image)))
                throw new UnauthorizedAccessException("遮罩助手权限或内容未通过核验。");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void VerifyRoot(string root)
    {
        if (!ProtectedScheduledHelpers.IsProtectedDirectory(root))
            throw new UnauthorizedAccessException("SoulLink 引擎目录未受保护。");

        const FileSystemRights replace = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        for (var parent = Directory.GetParent(root); parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0 ||
                parent.Parent != null && !ProtectedScheduledHelpers.AdministratorsControl(
                    parent.GetAccessControl(Sections), allowTrustedInstaller: true, restrictedRights: replace))
                throw new UnauthorizedAccessException("遮罩助手的上级目录未受保护。");
    }

    private static string EnsureProtectedDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            if (!Environment.IsPrivilegedProcess) throw new UnauthorizedAccessException("缺少受保护的遮罩助手目录。");
            var security = new DirectorySecurity();
            SetProtection(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            new DirectoryInfo(path).Create(security);
        }
        if (!ProtectedScheduledHelpers.IsProtectedDirectory(path))
            throw new UnauthorizedAccessException("遮罩助手目录未受保护。");
        return path;
    }

    private static void Extract(string path, Stream payload)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        var security = new FileSecurity();
        SetProtection(security, InheritanceFlags.None);
        try
        {
            using (var output = new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, bufferSize: 4096, FileOptions.WriteThrough, security))
            {
                payload.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { } // Another verified module instance won the atomic move.
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void SetProtection(FileSystemSecurity security, InheritanceFlags inherit)
    {
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(SystemUser, FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
            inherit, PropagationFlags.None, AccessControlType.Allow));
    }
}
