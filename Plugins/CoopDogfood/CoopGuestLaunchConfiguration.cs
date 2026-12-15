using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed record CoopGuestLaunchConfiguration(string FilePath, string UsingCharacter)
{
    private const int MaxBytes = 1024;
    private static readonly byte[] DefaultJson = "{\"usingCharacter\":\"\"}\n"u8.ToArray();

    internal static CoopGuestLaunchConfiguration ReadOrCreate(string dataDirectory, string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        string root = Path.GetFullPath(dataDirectory);
        EnsureDirectory(root);
        string coop = Path.Combine(root, "轻量执行器");
        EnsureDirectory(coop);
        string module = Path.Combine(coop, "联机狗粮");
        EnsureDirectory(module);
        string directory = Path.Combine(module, "配置文件");
        EnsureDirectory(directory);

        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)));
        string path = Path.Combine(directory, key + ".json");
        try { return Read(path); }
        catch (FileNotFoundException) { }

        var initial = DefaultJson;
        var legacyRoot = Path.Combine(root, "coop-wait-room");
        var legacyFolder = Path.Combine(legacyRoot, "guest-launch");
        var legacy = Path.Combine(legacyFolder, key + ".json");
        if (File.Exists(legacy))
        {
            RequireLocal(legacyRoot);
            RequireLocal(legacyFolder);
            initial = JsonSerializer.SerializeToUtf8Bytes(new { usingCharacter = Read(legacy).UsingCharacter });
        }

        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(initial);
                stream.Flush(flushToDisk: true);
            }
            RequireLocal(directory);
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { } // Another caller created it first.
            return Read(path);
        }
        finally { File.Delete(temporary); }
    }

    private static CoopGuestLaunchConfiguration Read(string path)
    {
        RequireLocal(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxBytes) throw InvalidConfiguration();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        int offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        using var document = JsonDocument.Parse(bytes.AsMemory(offset));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.GetPropertyCount() != 1 ||
            !document.RootElement.TryGetProperty("usingCharacter", out var character) ||
            character.ValueKind != JsonValueKind.String ||
            character.GetString() is not { } selected || selected is not ("" or "1" or "2" or "3" or "4"))
            throw InvalidConfiguration();
        return new(path, selected);
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        RequireLocal(path);
    }

    private static void RequireLocal(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("轻量发车配置路径不能是重解析点。");
    }

    private static InvalidDataException InvalidConfiguration() =>
        new("轻量发车配置只能包含 usingCharacter，值可为空字符串或 1 至 4。");
}
