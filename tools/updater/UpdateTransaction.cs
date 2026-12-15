using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.Updater;

internal sealed class UpdateTransaction(string root, string executable)
{
    private const string OwnerFile = "owner";
    private const string OwnerMark = "SoulLink.UpdateTransaction.v1";
    private readonly string _directory = Path.Combine(root, InstallLayout.TransactionDirectory);
    private readonly string[] _protected = ProtectedPaths(root);
    private string JournalPath => InTransaction(InstallLayout.TransactionJournal);
    private string FinishedPath => InTransaction(InstallLayout.TransactionFinished);
    private string Incoming => InTransaction("incoming");
    private string Originals => InTransaction("originals");
    private string Displaced => InTransaction("displaced");

    private sealed record Journal(int Version, string Executable, Entry[] Files, string[] Directories);
    private sealed record Entry(string Path, string? OriginalHash, string UpdatedHash);

    // Only restart unattended if no file was replaced or rollback completed.
    internal bool CanRestartOriginal { get; private set; }

    internal void Apply(string? package, bool recoverOnly)
    {
        CanRestartOriginal = false;
        string lockPath = Path.Combine(root, InstallLayout.LockName);
        RequireUnlinked(lockPath);
        using var installLock = new FileStream(lockPath, FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        if (Directory.Exists(_directory))
        {
            VerifyWorkspace();
            if (File.Exists(JournalPath) && !File.Exists(FinishedPath))
                RollBack(ReadJournal());
            TryClearWorkspace();
        }
        if (recoverOnly) return;
        CanRestartOriginal = true;
        if (package == null || !File.Exists(package))
            throw new IOException("找不到已下载的更新包。");
        if (Directory.Exists(_directory) && !WorkspaceReadyForPreparation())
            throw new IOException("上一轮更新的临时文件仍被占用，请稍后重试。");

        PrepareWorkspace();
        try
        {
            ZipFile.ExtractToDirectory(package, Incoming);
            Journal journal = PrepareJournal();
            WriteAtomic(JournalPath, JsonSerializer.Serialize(journal));
            ApplicationLog.Write("updater", $"更新备份已完成，准备替换 {journal.Files.Length} 个文件。");
            try
            {
                CanRestartOriginal = false;
                ApplyFiles(journal);
                Finish();
            }
            catch (Exception applyError)
            {
                try { RollBack(journal); CanRestartOriginal = true; }
                catch (Exception rollbackError)
                {
                    ApplicationLog.Write("updater", "更新恢复中止，已保留原文件备份和事务。");
                    throw new IOException("文件替换失败，回退尚未完成。备份已保留，请排除占用后重试。",
                        new AggregateException(applyError, rollbackError));
                }
                throw;
            }
            ApplicationLog.Write("updater", "文件更新已提交。");
        }
        finally
        {
            if (!File.Exists(JournalPath) || File.Exists(FinishedPath)) TryClearWorkspace();
        }
    }

    private Journal PrepareJournal()
    {
        var main = new FileInfo(Path.Combine(Incoming, "SoulLink.exe"));
        if (!main.Exists || main.Length == 0) throw new IOException("更新包缺少主程序。");
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(string Relative, string Source)>();
        foreach (string source in Directory.EnumerateFileSystemEntries(Incoming, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(Incoming, source);
            bool directory = Directory.Exists(source);
            if (relative.Equals("SoulLink.exe", StringComparison.OrdinalIgnoreCase)) relative = executable;
            string destination = Destination(relative, directory);
            if (directory) continue;
            if (!paths.Add(relative) || Directory.Exists(destination))
                throw new IOException("更新包包含冲突的目标文件。");
            files.Add((relative, source));
            for (string? parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (!Directory.Exists(Path.Combine(root, parent))) directories.Add(parent);
        }

        // Keep the program entry in place until every other file is ready.
        var ordered = files.OrderBy(file => file.Relative.Equals(executable, StringComparison.OrdinalIgnoreCase))
            .ThenBy(file => file.Relative, StringComparer.OrdinalIgnoreCase).ToArray();
        var entries = new Entry[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            var (relative, source) = ordered[i];
            string destination = Destination(relative, false);
            string? originalHash = null;
            if (File.Exists(destination))
            {
                string backup = Backup(i);
                CopyDurably(destination, backup);
                originalHash = Hash(backup);
            }
            entries[i] = new Entry(relative, originalHash, Hash(source));
        }
        return new Journal(1, executable, entries,
            directories.OrderByDescending(path => path.Count(c => c == Path.DirectorySeparatorChar)).ToArray());
    }

    private void ApplyFiles(Journal journal)
    {
        for (int i = 0; i < journal.Files.Length; i++)
        {
            Entry entry = journal.Files[i];
            string destination = Destination(entry.Path, false);
            string source = Path.Combine(Incoming, entry.Path.Equals(executable, StringComparison.OrdinalIgnoreCase)
                ? "SoulLink.exe" : entry.Path);
            if (ExistingHash(destination) != entry.OriginalHash)
                throw new IOException("准备更新后发现安装文件已变化，已取消替换。");
            if (entry.OriginalHash == entry.UpdatedHash) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (entry.OriginalHash == null) File.Move(source, destination);
            else Replace(source, destination, i);
        }
    }

    private void RollBack(Journal journal)
    {
        ApplicationLog.Write("updater", "发现未提交的更新，开始恢复上一个版本。");
        // Check every destination and required backup before restoring any of them.
        for (int i = 0; i < journal.Files.Length; i++)
        {
            Entry entry = journal.Files[i];
            string? found = ExistingHash(Destination(entry.Path, false));
            if (found == entry.OriginalHash) continue;
            if (found != null && found != entry.UpdatedHash)
                throw new IOException("更新文件已由其他程序修改，已保留备份和事务。");
            if (entry.OriginalHash != null && ExistingHash(Backup(i)) != entry.OriginalHash)
                throw new IOException("旧版本备份无法核验，已保留事务。");
        }
        for (int i = journal.Files.Length - 1; i >= 0; i--)
        {
            Entry entry = journal.Files[i];
            string destination = Destination(entry.Path, false);
            string? found = ExistingHash(destination);
            if (found == entry.OriginalHash) continue;
            if (found != null && found != entry.UpdatedHash)
                throw new IOException("恢复时发现安装文件已变化，已保留备份。");
            if (entry.OriginalHash == null)
            {
                File.Delete(destination);
                continue;
            }
            string staged = InTransaction("restore-" + i);
            File.Delete(staged);
            CopyDurably(Backup(i), staged);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (found == null) File.Move(staged, destination);
            else Replace(staged, destination, i);
        }
        foreach (string relative in journal.Directories)
        {
            string path = Destination(relative, true);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        Finish();
        ApplicationLog.Write("updater", "上一个版本的安装文件已恢复。");
    }

    private Journal ReadJournal()
    {
        RequireUnlinked(JournalPath);
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(JournalPath));
        if (journal == null || journal.Version != 1 || journal.Files is not { Length: > 0 } || journal.Directories == null ||
            !string.Equals(journal.Executable, executable, StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新记录不适用于当前程序，已保留备份。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry entry in journal.Files)
        {
            if (entry == null || !ValidHash(entry.UpdatedHash) ||
                entry.OriginalHash != null && !ValidHash(entry.OriginalHash) ||
                !paths.Add(Destination(entry.Path, false)))
                throw new IOException("更新记录无法核验，已保留备份。");
        }
        if (!paths.Contains(Path.Combine(root, executable)))
            throw new IOException("更新记录中缺少程序入口，已保留备份。");
        foreach (string path in journal.Directories) Destination(path, true);
        return journal;
    }

    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private string Destination(string? relative, bool directory)
    {
        if (string.IsNullOrEmpty(relative)) throw new IOException("更新包包含空的安装路径。");
        string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(segment => string.IsNullOrEmpty(segment) || segment is "." or ".." ||
            segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("更新包包含无效的安装路径。");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!Within(path, root) || _protected.Any(p => Within(path, p) || !directory && Within(p, path)))
            throw new IOException("更新包尝试覆盖用户数据、日志或更新记录，已取消安装。");
        RequireUnlinked(path);
        return path;
    }

    private static string[] ProtectedPaths(string root)
    {
        var paths = new List<string>();
        foreach (string name in new[] { "data", "config.json", "config.portable.json", "LOG",
            InstallLayout.TransactionDirectory, InstallLayout.LockName })
            paths.Add(Path.Combine(root, name));
        paths.AddRange(UpdateRestartContext.ProtectedPaths());
        return paths.ToArray();
    }

    private static bool Within(string path, string directory)
    {
        string relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private string InTransaction(string name) => Path.Combine(_directory, name);
    private string Backup(int index) => Path.Combine(Originals, index.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void Replace(string source, string destination, int index)
    {
        // ReplaceFile supports a running updater when the displaced file is
        // kept by name. A separate complete backup already exists in Originals.
        string displaced = Path.Combine(Displaced, $"{index}-{Guid.NewGuid():N}");
        File.Replace(source, destination, displaced);
    }

    private void Finish() => WriteAtomic(FinishedPath, OwnerMark);

    private void PrepareWorkspace()
    {
        RequireUnlinked(_directory);
        Directory.CreateDirectory(_directory);
        string owner = InTransaction(OwnerFile);
        if (!File.Exists(owner)) WriteAtomic(owner, OwnerMark);
        Directory.CreateDirectory(Incoming);
        Directory.CreateDirectory(Originals);
        Directory.CreateDirectory(Displaced);
    }

    private void VerifyWorkspace()
    {
        RequireUnlinked(_directory);
        string marker = InTransaction(OwnerFile);
        if (!File.Exists(marker))
        {
            // Before the owner marker is in place, the only possible write is its temporary file.
            if (Directory.EnumerateFileSystemEntries(_directory).Any(path => path != marker + ".tmp"))
                throw new IOException("无法确认更新目录归属，已保留其中的文件。");
        }
        else
        {
            RequireUnlinked(marker);
            if (File.ReadAllText(marker) != OwnerMark)
                throw new IOException("更新目录归属不符，已保留其中的文件。");
        }
        if (File.Exists(FinishedPath))
        {
            RequireUnlinked(FinishedPath);
            if (File.ReadAllText(FinishedPath) != OwnerMark)
                throw new IOException("更新完成记录无法核验，已保留备份。");
        }
        foreach (string path in new[] { Incoming, Originals, Displaced, JournalPath }) RequireUnlinked(path);
    }

    private void TryClearWorkspace()
    {
        try
        {
            VerifyWorkspace();
            foreach (string path in Directory.EnumerateFileSystemEntries(_directory))
            {
                if (path == JournalPath || path == FinishedPath || path == InTransaction(OwnerFile) || path == Displaced)
                    continue;
                DeleteTree(path);
            }
            // A committed marker stays until the journal is gone.
            File.Delete(JournalPath);
            File.Delete(FinishedPath);
            if (Directory.Exists(Displaced))
            {
                foreach (string path in Directory.EnumerateFiles(Displaced))
                {
                    try { DeleteTree(path); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                // A resumed updater may still be running from a displaced image.
                // Leave that file for a future run and reuse the active transaction slot.
                if (Directory.EnumerateFileSystemEntries(Displaced).Any()) return;
                Directory.Delete(Displaced);
            }
            File.Delete(InTransaction(OwnerFile));
            Directory.Delete(_directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private bool WorkspaceReadyForPreparation() =>
        Directory.EnumerateFileSystemEntries(_directory).All(path => path == InTransaction(OwnerFile) || path == Displaced);

    private static void DeleteTree(string path)
    {
        RequireUnlinked(path);
        if (!Directory.Exists(path)) { File.Delete(path); return; }
        foreach (string child in Directory.EnumerateFileSystemEntries(path)) DeleteTree(child);
        Directory.Delete(path);
    }

    private static void RequireUnlinked(string path)
    {
        if (!InstallLayout.IsUnlinkedPath(path))
            throw new IOException("更新目标包含链接，已取消安装。");
    }

    private static string? ExistingHash(string path)
    {
        RequireUnlinked(path);
        if (Directory.Exists(path)) throw new IOException("更新目标现在是目录，已保留原文件备份。");
        return File.Exists(path) ? Hash(path) : null;
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void CopyDurably(string source, string destination)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void WriteAtomic(string destination, string text)
    {
        string staged = destination + ".tmp";
        RequireUnlinked(staged);
        using (var file = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }
        File.Move(staged, destination, overwrite: true);
    }
}
