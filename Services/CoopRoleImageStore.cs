using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal sealed class CoopRoleImageStore(string directory)
{
    private readonly string _directory = Path.GetFullPath(directory);
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    internal string EnsureDirectory()
    {
        VerifyDirectoryPath();
        Directory.CreateDirectory(_directory);
        VerifyDirectoryPath();
        return _directory;
    }

    internal string? PathFor(string uid, string name, Guid seat)
    {
        if (seat == Guid.Empty || uid is not { Length: >= 9 and <= 10 } || !uid.All(char.IsAsciiDigit)) return null;
        var nickname = new StringBuilder();
        foreach (Rune character in name.EnumerateRunes())
        {
            if (nickname.Length + character.Utf16SequenceLength > 40) break;
            var category = Rune.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format ||
                character.IsAscii && InvalidNameChars.Contains((char)character.Value)) nickname.Append('_');
            else nickname.Append(character.ToString());
        }
        string readable = nickname.ToString().Trim(' ', '.');
        return Path.Combine(_directory, $"{uid}-{(readable.Length == 0 ? "角色" : readable)}-{seat:N}.png");
    }

    internal bool HasImage(string? path)
    {
        if (path == null) return false;
        try
        {
            using var input = OpenPlain(path);
            if (input.Length is < 33 or > CoopRoleImage.MaxPngBytes) return false;
            Span<byte> header = stackalloc byte[33];
            input.ReadExactly(header);
            return CoopRoleImage.HasPngHeader(header);
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    internal byte[]? Read(string? path)
    {
        if (path == null) return null;
        try
        {
            using var input = OpenPlain(path);
            if (input.Length is < 33 or > CoopRoleImage.MaxPngBytes) return null;
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return CoopRoleImage.NormalizePng(bytes);
        }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException) { return null; }
    }

    internal void Migrate(string path, byte[] image)
    {
        EnsureDirectory();
        if (EntryExists(path))
        {
            // An existing managed file takes precedence, even if it needs a replacement.
            using var existing = OpenPlain(path);
            return;
        }
        Save(path, image, overwrite: false);
    }

    internal void Save(string path, byte[] image, bool overwrite, Action? saveProfile = null)
    {
        EnsureDirectory();
        bool existing = EntryExists(path);
        if (existing)
        {
            if (!overwrite) throw new IOException("该角色的截图文件已存在。");
            using var prior = OpenPlain(path);
        }

        string temp = Path.Combine(_directory, $".{Guid.NewGuid():N}.tmp");
        string? backup = existing && saveProfile != null ? temp + ".bak" : null;
        bool preserveBackup = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(image);
                output.Flush(flushToDisk: true);
            }
            VerifyDirectoryPath();
            if (existing) File.Replace(temp, path, backup);
            else File.Move(temp, path);

            try { saveProfile?.Invoke(); }
            catch
            {
                // The image precedes the profile commit. Leave newer external edits intact on rollback.
                preserveBackup = backup != null;
                using var replacement = OpenPlain(path);
                if (replacement.Length == image.Length)
                {
                    var current = new byte[image.Length];
                    replacement.ReadExactly(current);
                    if (current.AsSpan().SequenceEqual(image))
                    {
                        if (backup != null) File.Replace(backup, path, null);
                        else File.Delete(path);
                        preserveBackup = false;
                    }
                }
                throw;
            }
        }
        finally
        {
            TryDelete(temp);
            if (backup != null && !preserveBackup) TryDelete(backup);
        }
    }

    internal void DeleteIfUnchanged(string? path, byte[]? expectedImage)
    {
        if (path == null || expectedImage == null) return;
        try
        {
            using var input = OpenPlain(path);
            if (input.Length is < 33 or > CoopRoleImage.MaxPngBytes) return;
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (expectedImage.AsSpan().SequenceEqual(CoopRoleImage.NormalizePng(bytes))) File.Delete(path);
        }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException) { }
    }

    private FileStream OpenPlain(string path)
    {
        VerifyDirectoryPath();
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("角色截图路径不是独立的本地文件。");
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var resolved = new StringBuilder(Math.Max(512, path.Length + 8));
            uint chars = GetFinalPathNameByHandleW(input.SafeFileHandle, resolved, (uint)resolved.Capacity, 0);
            if (chars == 0 || chars >= resolved.Capacity ||
                !string.Equals(resolved.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandle(input.SafeFileHandle, out var info) || info.Links != 1 ||
                (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("角色截图路径不是独立的本地文件。");
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private void VerifyDirectoryPath()
    {
        for (var folder = new DirectoryInfo(_directory); folder != null; folder = folder.Parent)
        {
            if (!EntryExists(folder.FullName)) continue;
            var attributes = File.GetAttributes(folder.FullName);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("角色截图目录包含无效路径或重定向。");
        }
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (IsFileError(error)) { }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
