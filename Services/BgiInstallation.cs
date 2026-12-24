using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// Resolve directory aliases at binding or operation start. Never trust the alias as a
// write destination. Individual files and the resulting physical path must be plain.
internal static class BgiInstallation
{
    internal static string Resolve(string selected)
    {
        string exe = selected.Trim().Trim('"');
        RequireLocal(exe);
        if (!string.Equals(Path.GetFileName(exe), "BetterGI.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机的 BetterGI.exe。");
        return ResolveFile(exe);
    }

    internal static string ResolveFile(string file)
    {
        RequireLocal(file);
        if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("支持映射本机目录，请勿单独链接程序或配置文件。");
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        string physical = Final(handle);
        if (!string.Equals(Path.GetFileName(physical), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("映射文件名与实际文件不一致。");
        return physical;
    }

    internal static string ResolveDirectory(string directory)
    {
        RequireLocal(directory);
        using var handle = CreateFileW(directory, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法访问映射目录，请检查本机目录是否存在及当前账号权限。");
        string physical = Final(handle);
        if (!Directory.Exists(physical)) throw new DirectoryNotFoundException("映射目标不是目录。");
        return physical;
    }

    internal static bool SharesWritableData(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string folder in new[] { "User", @"User\ScriptGroup", "log" })
        {
            string a = Path.Combine(Path.GetDirectoryName(left)!, folder);
            string b = Path.Combine(Path.GetDirectoryName(right)!, folder);
            if (Directory.Exists(a) && Directory.Exists(b) &&
                string.Equals(ResolveDirectory(a), ResolveDirectory(b), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Final(SafeFileHandle handle)
    {
        var result = new StringBuilder(512);
        uint count = GetFinalPathNameByHandleW(handle, result, (uint)result.Capacity, 0);
        if (count >= result.Capacity && count < 32768)
        {
            result.EnsureCapacity((int)count + 1);
            count = GetFinalPathNameByHandleW(handle, result, (uint)result.Capacity, 0);
        }
        if (count < 7 || count >= result.Capacity || !result.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("无法确认实际安装位置，请选择本机目录。");
        string physical = result.ToString(4, (int)count - 4);
        RequireLocal(physical);
        for (string? part = physical; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("实际目录仍有链接，请直接选择本机位置。");
        return physical;
    }

    private static void RequireLocal(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("请选择本机磁盘目录，网络映射和共享路径不支持跨会话启动。");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
