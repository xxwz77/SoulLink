using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// Shared with the ordinary-token helper. No pipe field can supply a directory or file name.
internal static class RdpMaskArtworkCache
{
    internal const int MaximumBytes = 2 * 1024 * 1024;
    private const FileSystemRights ReaderRights = FileSystemRights.Read | FileSystemRights.Synchronize;
    private const FileSystemRights TraverseRights = FileSystemRights.Traverse | FileSystemRights.ReadAttributes |
        FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
    private const FileSystemRights ReplaceRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Access;
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private static string FixedDirectory()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles)) throw new IOException("无法定位本机 Program Files。");
        // Same fixed engine and helper area used by the desktop host and session agent.
        return Path.Combine(programFiles, "SoulLinkDev", "FreeRdp", "mask-artwork-v1");
    }

    internal static bool TryPublish(byte[] jpeg, SecurityIdentifier reader, out string digest)
    {
        digest = "";
        if (!IsJpeg(jpeg)) return false;
        string key = Convert.ToHexString(SHA256.HashData(jpeg));
        try
        {
            string root = FixedDirectory();
            if (!EnsureDirectory(root, create: true) || !EnsureFile(root, key, reader, jpeg)) return false;
            digest = key;
            return true;
        }
        catch (Exception error) when (CacheAccessFailed(error)) { return false; }
    }

    internal static bool TryReuse(string digest, SecurityIdentifier reader)
    {
        if (!ValidDigest(digest)) return false;
        try
        {
            string root = FixedDirectory();
            return EnsureDirectory(root, create: false) && EnsureFile(root, digest, reader, null);
        }
        catch (Exception error) when (CacheAccessFailed(error)) { return false; }
    }

    internal static byte[]? Read(string digest)
    {
        if (!ValidDigest(digest)) return null;
        try
        {
            string root = FixedDirectory();
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return identity.User is { } reader && EnsureDirectory(root, create: false)
                ? ReadVerified(new FileInfo(Path.Combine(root, digest + ".jpg")), digest, reader, out _) : null;
        }
        catch (Exception error) when (CacheAccessFailed(error)) { return null; }
    }

    private static bool EnsureDirectory(string root, bool create)
    {
        var directory = new DirectoryInfo(root);
        for (var parent = directory.Parent; parent != null; parent = parent.Parent)
        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0 || !parent.Exists) return false;
            if (parent.Parent != null && !TrustedAccess(parent.GetAccessControl(Sections), ReplaceRights, allowInstaller: true))
                return false;
        }
        if (!directory.Exists)
        {
            if (!create || !Environment.IsPrivilegedProcess) return false;
            var acl = new DirectorySecurity();
            Protect(acl);
            acl.AddAccessRule(new(Users, TraverseRights, AccessControlType.Allow));
            directory.Create(acl);
            directory.Refresh();
        }
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var security = directory.GetAccessControl(Sections);
        return security.AreAccessRulesProtected && TrustedAccess(security, FileSystemRights.FullControl & ~TraverseRights);
    }

    private static bool EnsureFile(string root, string digest, SecurityIdentifier reader, byte[]? jpeg)
    {
        var file = new FileInfo(Path.Combine(root, digest + ".jpg"));
        if (ReadVerified(file, digest, reader, out _) != null) return true;
        if (!Environment.IsPrivilegedProcess) return false;
        using var writer = OpenWriterLock(root);
        file.Refresh();
        if (!file.Exists)
        {
            if (jpeg == null) return false;
            WriteAtomically(file, jpeg, reader);
            file.Refresh();
        }
        if (ReadVerified(file, digest, null, out var security) == null || security == null) return false;
        if (!CanRead(security, reader))
        {
            security.AddAccessRule(new(reader, ReaderRights, AccessControlType.Allow));
            file.SetAccessControl(security);
        }
        return ReadVerified(file, digest, reader, out _) != null;
    }

    private static byte[]? ReadVerified(FileInfo file, string digest, SecurityIdentifier? reader, out FileSecurity? security)
    {
        security = null;
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
        using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!IsPlainFile(input) || input.Length is < 4 or > MaximumBytes) return null;
        var acl = input.GetAccessControl();
        if (!acl.AreAccessRulesProtected || !TrustedAccess(acl, FileSystemRights.FullControl & ~ReaderRights) ||
            reader != null && !CanRead(acl, reader)) return null;
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!IsJpeg(bytes) || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(digest))) return null;
        security = acl;
        return bytes;
    }

    private static bool CanRead(FileSecurity acl, SecurityIdentifier reader)
    {
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            if (rule.IdentityReference.Equals(reader) && rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & ReaderRights) == ReaderRights) return true;
        return false;
    }

    private static bool TrustedAccess(FileSystemSecurity acl, FileSystemRights restricted, bool allowInstaller = false)
    {
        bool Trusted(SecurityIdentifier id) => id == Administrators || id == SystemAccount || allowInstaller && id == TrustedInstaller;
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner)) return false;
        // Generic write/all must also be rejected if present in an ACE without file-specific expansion.
        const uint genericWriteOrAll = 0x50000000;
        uint prohibited = (uint)restricted | genericWriteOrAll;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                ((uint)rule.FileSystemRights & prohibited) != 0 && !Trusted((SecurityIdentifier)rule.IdentityReference)) return false;
        return true;
    }

    private static void Protect(FileSystemSecurity acl)
    {
        acl.SetOwner(Administrators);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new(Administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(SystemAccount, FileSystemRights.FullControl, AccessControlType.Allow));
    }

    private static FileStream OpenWriterLock(string root)
    {
        var location = new FileInfo(Path.Combine(root, ".writer"));
        var security = new FileSecurity();
        Protect(security);
        long deadline = Environment.TickCount64 + 1000;
        while (true)
        {
            try
            {
                location.Refresh();
                if (location.Exists && (location.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("遮罩缓存写入锁路径异常。");
                var stream = location.Create(FileMode.OpenOrCreate, FileSystemRights.Read | FileSystemRights.Write,
                    FileShare.None, 4096, FileOptions.None, security);
                try
                {
                    if (!IsPlainFile(stream) || !TrustedAccess(stream.GetAccessControl(), FileSystemRights.FullControl))
                        throw new UnauthorizedAccessException("遮罩缓存写入锁权限异常。");
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 && Environment.TickCount64 < deadline)
            { Thread.Sleep(15); }
        }
    }

    private static void WriteAtomically(FileInfo file, byte[] jpeg, SecurityIdentifier reader)
    {
        var temporary = new FileInfo(Path.Combine(file.DirectoryName!, $".{Guid.NewGuid():N}.tmp"));
        var security = new FileSecurity();
        Protect(security);
        security.AddAccessRule(new(reader, ReaderRights, AccessControlType.Allow));
        try
        {
            using (var output = temporary.Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.WriteThrough, security))
            {
                output.Write(jpeg);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary.FullName, file.FullName);
        }
        finally
        {
            try { File.Delete(temporary.FullName); }
            catch (Exception error) when (CacheAccessFailed(error)) { }
        }
    }

    internal static bool ValidDigest(string digest)
    {
        if (digest.Length != SHA256.HashSizeInBytes * 2) return false;
        foreach (char c in digest) if (!char.IsAsciiHexDigitUpper(c)) return false;
        return true;
    }

    private static bool IsJpeg(byte[] data) => data.Length is >= 4 and <= MaximumBytes &&
        data[0] == 0xff && data[1] == 0xd8 && data[^2] == 0xff && data[^1] == 0xd9;

    private static bool CacheAccessFailed(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or CryptographicException;

    private static bool IsPlainFile(FileStream stream) => GetFileInformationByHandle(stream.SafeFileHandle, out var entry) &&
        entry.Links == 1 && (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
