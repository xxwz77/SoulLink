using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace SoulLink.Services;

// The repository and all installers continue to receive the same validated UTF-8 ZIP.
// Never let the external decoder create files at paths supplied by the archive.
internal static class BgiJsUpload
{
    private const int MaxEntries = 4096;
    private const int MaxExpanded = 128 * 1024 * 1024;
    private const int MaxListing = 4 * 1024 * 1024;
    private sealed record Item(string Path, int Size, uint Crc);

    internal static Stream Open(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileStream? input = null;
        Stream? output = null;
        try
        {
            if (Directory.Exists(path))
            {
                output = TemporaryZip();
                BgiJsArchive.PackDirectory(path, output, token);
            }
            else
            {
                bool seven = Path.GetExtension(path).Equals(".7z", StringComparison.OrdinalIgnoreCase);
                if (!seven && !Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请选择单个 ZIP 或 7z 文件，暂不支持分卷。");
                input = File.OpenRead(path);
                if (input.Length is <= 0 or > BgiJsArchive.MaxArchiveBytes)
                    throw new InvalidDataException("脚本压缩包不能为空或超过 64 MB。");
                if (seven || NeedsLegacyNames(input))
                {
                    output = TemporaryZip();
                    ConvertArchive(input.Name, seven, output, token);
                }
                else
                {
                    output = input;
                    input = null;
                }
            }
            BgiJsArchive.Inspect(output, token);
            if (RootFolder(output) is { } root)
                ValidateFolder(root);
            else
            {
                string folder = Directory.Exists(path) ? new DirectoryInfo(path).Name : Path.GetFileNameWithoutExtension(path);
                Stream wrapped = AddFolder(output, folder, token);
                output.Dispose();
                output = wrapped;
            }
            output.Position = 0;
            return output;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally { input?.Dispose(); }
    }

    // The shared extractor strips a single wrapper directory. Keep it as the install identity.
    internal static string? RootFolder(Stream source)
    {
        source.Position = 0;
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        string? folder = null;
        foreach (var entry in zip.Entries)
        {
            string path = entry.FullName;
            if (path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) return null;
            int slash = path.IndexOf('/');
            if (slash > 0 && path[(slash + 1)..].Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                folder = path[..slash];
        }
        return folder ?? throw new InvalidDataException("未找到脚本的 manifest.json。");
    }

    internal static string ResolveFolder(string? folder, string displayName)
    {
        // Older folder uploads lost their wrapper. BetterGI groups use this original directory key.
        return folder ?? (displayName == "AAA狗粮联机团购" ? "ArtifactsGroupPurchasing" : displayName);
    }

    // Match BgiJsArchive's single path segment rules. The 80-character cap is for manifest names only.
    internal static void ValidateFolder(string folder)
    {
        if (folder.Length is <= 0 or > 100 || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            folder.Any(char.IsControl) || !folder.IsNormalized() || folder.TrimStart() != folder ||
            folder.EndsWith('.') || folder.EndsWith(' ') || folder.Equals(BgiJsArchive.ReceiptFile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("脚本目录名无效。");
        string head = folder.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (head is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (head.Length == 4 && (head.StartsWith("COM") || head.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(head[3])))
            throw new InvalidDataException("脚本目录使用了 Windows 保留的名称。");
    }

    private static Stream AddFolder(Stream source, string folder, CancellationToken token)
    {
        ValidateFolder(folder);
        source.Position = 0;
        using var input = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var output = TemporaryZip();
        try
        {
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                byte[] buffer = new byte[64 * 1024];
                foreach (var item in input.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(folder + "/" + item.FullName, CompressionLevel.Fastest);
                    using var read = item.Open();
                    using var write = entry.Open();
                    int count;
                    while ((count = read.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        write.Write(buffer, 0, count);
                    }
                }
            }
            BgiJsArchive.Inspect(output, token);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    private static FileStream TemporaryZip() =>
        new(Path.Combine(Path.GetTempPath(), $"SoulLink-bgi-js-{Guid.NewGuid():N}.zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);

    private static bool NeedsLegacyNames(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        return zip.Entries.Any(entry => entry.FullName.Contains('\uFFFD'));
    }

    private static void ConvertArchive(string path, bool seven, Stream output, CancellationToken token)
    {
        string tool = BgiUpdater.Find7za();
        if (string.IsNullOrEmpty(tool))
            throw new InvalidOperationException("找不到随程序提供的 7za.exe，请修复安装或改用上传文件夹。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        try
        {
            var items = new List<Item>();
            RunDecoder(tool, path, seven, true, ct, stdout => ReadListing(stdout, items, ct));
            RunDecoder(tool, path, seven, false, ct, stdout => WriteZip(stdout, items, output, ct));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidDataException("脚本压缩包转换超时，请改用上传文件夹。");
        }
    }

    private static void RunDecoder(string tool, string path, bool seven, bool list, CancellationToken token, Action<Stream> read)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(tool)!
        };
        var args = start.ArgumentList;
        args.Add(list ? "l" : "x");
        args.Add(seven ? "-t7z" : "-tzip");
        if (!seven) args.Add("-mcp=936");
        if (list) { args.Add("-slt"); args.Add("-ba"); args.Add("-sccUTF-8"); }
        else args.Add("-so");
        foreach (string arg in new[] { "-bd", "-bse0", "-bsp0", "-p", "-spd", "--", path }) args.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 7za.exe。");
        void StopDecoder()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var registration = token.Register(StopDecoder);
        try
        {
            process.StandardInput.Close();
            read(process.StandardOutput.BaseStream);
            process.WaitForExit();
            if (process.ExitCode != 0) throw InvalidArchive();
        }
        finally
        {
            StopDecoder();
            token.ThrowIfCancellationRequested();
        }
    }

    private static InvalidDataException InvalidArchive() =>
        new("无法读取脚本压缩包。请检查文件是否完整，并使用未加密的单个 ZIP 或 7z 文件。");

    private static void ReadListing(Stream stream, List<Item> items, CancellationToken token)
    {
        using var listing = new MemoryStream();
        byte[] buffer = new byte[16384];
        int n;
        while ((n = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (listing.Length + n > MaxListing) throw InvalidArchive();
            listing.Write(buffer, 0, n);
        }
        string text = new UTF8Encoding(false, true).GetString(listing.GetBuffer(), 0, (int)listing.Length);
        long total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            var fields = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (string line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int sep = line.IndexOf(" = ", StringComparison.Ordinal);
                if (sep <= 0 || !fields.TryAdd(line[..sep], line[(sep + 3)..])) throw InvalidArchive();
            }
            if (!fields.TryGetValue("Path", out string? name) || name.Contains('\uFFFD') ||
                !int.TryParse(fields.GetValueOrDefault("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out int size))
                throw InvalidArchive();
            name = name.Replace('\\','/');
            if (!paths.Add(name)) throw new InvalidDataException("脚本压缩包中有重复路径。");
            if (paths.Count > MaxEntries || (total += size) > MaxExpanded)
                throw new InvalidDataException("脚本解压后不能超过 128 MB 或 4096 个条目。");
            if (fields.GetValueOrDefault("Encrypted") != "-")
                throw new InvalidDataException("不支持加密脚本包，请去掉密码后上传。");
            string attributes = fields.GetValueOrDefault("Attributes") ?? "";
            string[] modes = attributes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.ContainsKey("Symbolic Link") || fields.ContainsKey("Hard Link") ||
                attributes.Contains('L') || modes.Any(m => m.Length >= 10 && m[0] is not ('-' or 'd')))
                throw new InvalidDataException("脚本压缩包不支持链接或特殊文件。");
            bool dir = fields.GetValueOrDefault("Folder") == "+" || attributes.StartsWith('D') ||
                modes.Any(m => m.StartsWith('d'));
            if (dir && size != 0) throw InvalidArchive();
            string? crc = fields.GetValueOrDefault("CRC");
            uint checksum = 0;
            if ((size != 0 || !string.IsNullOrEmpty(crc)) &&
                !uint.TryParse(crc, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out checksum))
                throw InvalidArchive();
            items.Add(new(dir ? name + "/" : name, size, checksum));
        }
        if (items.Count == 0) throw InvalidArchive();
    }

    private static void WriteZip(Stream stream, List<Item> items, Stream output, CancellationToken token)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
        byte[] buffer = new byte[64 * 1024];
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.CreateEntry(item.Path, CompressionLevel.Optimal);
            using (var target = entry.Open())
            {
                for (int remaining = item.Size; remaining > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = stream.Read(buffer, 0, Math.Min(remaining, buffer.Length));
                    if (n == 0) throw InvalidArchive();
                    target.Write(buffer, 0, n);
                    remaining -= n;
                    if (output.Length > BgiJsArchive.MaxArchiveBytes)
                        throw new InvalidDataException("转换后的 ZIP 超过 64 MB，请精简脚本资源。");
                }
            }
            // -so concatenates files. Never associate bytes with the wrong member.
            if (entry.Crc32 != item.Crc) throw InvalidArchive();
        }
        if (stream.ReadByte() != -1) throw InvalidArchive();
    }
}
