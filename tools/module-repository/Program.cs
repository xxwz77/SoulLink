using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SoulLink.ModuleSdk;
using SoulLink.Services;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["pack", var directory, var package]:
                    Pack(directory, package);
                    break;
                case ["inspect", var package]:
                    Inspect(package);
                    break;
                default:
                    Console.Error.WriteLine("""
                        pack <module-output-directory> <package.zip>
                        inspect <package.zip>
                        """);
                    return 2;
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or InvalidOperationException or CryptographicException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void Pack(string directory, string package)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string output = Path.GetFullPath(package);
        string relative = Path.GetRelativePath(source, output);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Place the package outside the module output directory.");
        EnsureDirectory(source, create: false);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            int count = 0;
            long expandedSize = 0;
            foreach (var file in EnumerateModuleFiles(new(source)))
            {
                string name = Path.GetRelativePath(source, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (name is "SoulLink.ModuleSdk.dll" or "SoulLink.ModuleSdk.pdb") continue;
                if (!ModulePackageManifest.IsSafeRelativePath(name) || ++count > CommunityModulePackage.EntryLimit)
                    throw new InvalidDataException("The package contains too many files or an invalid file name.");
                using var input = file.OpenRead();
                long length = input.Length;
                expandedSize += length;
                if (expandedSize > CommunityModulePackage.ExpandedLimit)
                    throw new InvalidDataException("The expanded package exceeds the size limit.");
                using var entry = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                CopyExactly(input, entry, length);
            }
        }
        byte[] bytes = buffer.ToArray();
        var manifest = CommunityModulePackage.Inspect(bytes);
        WriteAtomically(output, bytes);
        Console.WriteLine($"{manifest.Id} {manifest.Version}\n{output}");
    }

    private static IEnumerable<FileInfo> EnumerateModuleFiles(DirectoryInfo directory)
    {
        foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            EnsureOrdinaryPath(item);
            if (item is FileInfo file) yield return file;
            else if (item is DirectoryInfo child)
            {
                foreach (var descendant in EnumerateModuleFiles(child)) yield return descendant;
            }
        }
    }

    private static void Inspect(string path)
    {
        byte[] package = ReadBounded(path, CommunityModulePackage.PackageLimit);
        var manifest = CommunityModulePackage.Inspect(package);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(package));
        Console.WriteLine(JsonSerializer.Serialize(new { manifest, size = package.Length, sha256 }, Json));
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        EnsureOrdinaryPath(new FileInfo(path));
        using var source = File.OpenRead(path);
        if (source.Length is <= 0 || source.Length > maximum)
            throw new InvalidDataException("A file exceeds the size limit or is empty.");
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("The file changed during reading.");
        return bytes;
    }

    private static void CopyExactly(Stream source, Stream target, long remaining)
    {
        Span<byte> buffer = stackalloc byte[16 * 1024];
        while (remaining > 0)
        {
            Span<byte> chunk = buffer[..(int)Math.Min(remaining, buffer.Length)];
            source.ReadExactly(chunk);
            target.Write(chunk);
            remaining -= chunk.Length;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("A module file changed during packaging.");
    }

    private static void EnsureDirectory(string path, bool create)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is { } parent) EnsureDirectory(parent.FullName, create);
        if (create && !directory.Exists) directory.Create();
        EnsureOrdinaryPath(directory);
    }

    private static void EnsureOrdinaryPath(FileSystemInfo item)
    {
        if (!item.Exists || item.LinkTarget != null || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Expected a regular file or directory: {item.FullName}");
    }

    private static void WriteNewFile(string target, byte[] bytes)
    {
        using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteAtomically(string target, byte[] bytes)
    {
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteNewFile(temporary, bytes);
            File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }
}
