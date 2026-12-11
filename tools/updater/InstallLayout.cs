using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace SoulLink;

internal static class InstallLayout
{
    private const string Marker = "SoulLink.InstallLayout.version";
    internal const string LockName = ".soullink-update.lock";
    internal const string TransactionDirectory = ".soullink-update-transaction-v1";
    internal const string TransactionJournal = "journal.json";
    internal const string TransactionFinished = "finished";
    private const string Updater = "SoulLink.Updater.exe";
    private const string UpdaterBackupPrefix = Updater + ".old-";

    private static readonly (string Name, string Directory)[] RelocatedFiles =
    [
        ("7za.exe", "tools"),
        ("sl-rescue.exe", "tools"),
        ("sl-watchdog.exe", "tools"),
        ("check-runtime.ps1", "tools"),
        ("README.md", "docs"),
        ("THIRD-PARTY-NOTICES.txt", "docs")
    ];

    // Older updaters only overlay the ZIP. The new app also calls this after the first upgrade.
    internal static void TryOrganize(string root)
    {
        try
        {
            string marker = Path.Combine(root, "tools", Marker);
            string lockPath = Path.Combine(root, LockName);
            if (File.Exists(Path.Combine(root, ".soullink-dev")) || !IsUnlinkedPath(marker)
                || !File.Exists(marker) || File.ReadAllText(marker).Trim() != "1"
                || !IsUnlinkedPath(lockPath) || HasUnfinishedTransaction(root)) return;

            using var installLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            foreach (var (name, directory) in RelocatedFiles)
                OrganizeFile(Path.Combine(root, name), Path.Combine(root, directory, name), Path.Combine(root, directory, "legacy"));

            string updater = Path.Combine(root, Updater);
            string archiveDir = Path.Combine(root, "tools", "legacy");
            foreach (string backup in Directory.EnumerateFiles(root, UpdaterBackupPrefix + "*"))
            {
                string fileName = Path.GetFileName(backup);
                if (fileName.StartsWith(UpdaterBackupPrefix, StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParseExact(fileName[UpdaterBackupPrefix.Length..], "N", out _))
                    OrganizeFile(backup, updater, archiveDir);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool HasUnfinishedTransaction(string root)
    {
        string directory = Path.Combine(root, TransactionDirectory);
        return Directory.Exists(directory) && (!IsUnlinkedPath(directory)
            || File.Exists(Path.Combine(directory, TransactionJournal))
                && !File.Exists(Path.Combine(directory, TransactionFinished)));
    }

    internal static bool IsUnlinkedPath(string path)
    {
        for (string? candidate = path; candidate != null; candidate = Path.GetDirectoryName(candidate))
        {
            try
            {
                if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) return false;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    private static void OrganizeFile(string source, string destination, string archiveDir)
    {
        try
        {
            if (!File.Exists(source) || !File.Exists(destination) || !IsUnlinkedPath(source)
                || !IsUnlinkedPath(destination)) return;

            string hash = FileHash(source);
            if (hash == FileHash(destination))
            {
                File.Delete(source);
                return;
            }

            string fileName = Path.GetFileName(destination);
            if (!IsKnownLegacyFile(fileName, hash, source, destination)) return;
            string archive = Path.Combine(archiveDir,
                $"{Path.GetFileNameWithoutExtension(fileName)}-{hash[..12]}{Path.GetExtension(fileName)}");
            if (!IsUnlinkedPath(archive)) return;
            Directory.CreateDirectory(archiveDir);
            if (!File.Exists(archive)) File.Move(source, archive);
            else if (FileHash(archive) == hash) File.Delete(source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsKnownLegacyFile(string name, string hash, string source, string destination)
    {
        // Exact bytes from the verified v3.3.86 and v4.0.0 GitHub update packages.
        if (name == "README.md") return hash == "B4A07E402E9190BFFA3D877194FAF3CBC3A415268DA909AFC5D172D6D5DE3605";
        if (name == "THIRD-PARTY-NOTICES.txt") return hash == "71013B1E25318DA022F056AEC4B25631BBFFB2FE6397AAB9D8BA33D62989BA06";
        if (name == "check-runtime.ps1") return hash == "A7B728A929DDD9FE3EE56B37F9B4421B1FE7465E8639AF8DE16AB245E1E69B74";
        if (!name.EndsWith(".exe", StringComparison.Ordinal)) return false;

        var oldFile = FileVersionInfo.GetVersionInfo(source);
        var newFile = FileVersionInfo.GetVersionInfo(destination);
        return !string.IsNullOrEmpty(newFile.OriginalFilename)
            && string.Equals(oldFile.OriginalFilename, newFile.OriginalFilename, StringComparison.OrdinalIgnoreCase)
            && string.Equals(oldFile.ProductName, newFile.ProductName, StringComparison.Ordinal)
            && string.Equals(oldFile.CompanyName, newFile.CompanyName, StringComparison.Ordinal);
    }

    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
