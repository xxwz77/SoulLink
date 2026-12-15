using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Compiled into each module. Never search a neighbouring profile or the
// working directory. Only seed missing data, never overwrite a user's copy.
internal static class ExecutorFiles
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, AllowDuplicateProperties = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Folder(string root, string module, string kind)
    {
        var path = Path.GetFullPath(root);
        foreach (var component in new[] { "轻量执行器", module, kind })
        {
            path = Path.Combine(path, Leaf(component));
            Directory.CreateDirectory(path);
            Local(path);
        }
        return path;
    }

    private static string Leaf(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == name.Trim() && !name.EndsWith('.')
            ? name : throw new InvalidDataException("文件名无效。");

    internal static string Session(string profile, string account, string? user = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile + "\n" + account)));
        string label = string.IsNullOrWhiteSpace(user) || user.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "会话" : user.Trim();
        return Leaf(label + "-" + hash[..24]);
    }

    internal static void Local(string file)
    {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("轻量执行器数据不能使用重解析点。");
    }

    internal static byte[] Read(string path, int limit = 4 * 1024 * 1024)
    {
        Local(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException($"文件大小无效 · {Path.GetFileName(path)}");
        var data = new byte[input.Length];
        input.ReadExactly(data);
        return data;
    }

    internal static T Load<T>(string path) where T : class
    {
        var bytes = Read(path);
        int skip = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        return JsonSerializer.Deserialize<T>(bytes.AsSpan(skip), Json) ?? throw new InvalidDataException("配置内容无效。");
    }

    internal static void Write(string path, byte[] bytes, bool replace = false)
    {
        if (File.Exists(path))
        {
            Local(path);
            if (!replace) return;
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            try { File.Move(temp, path, replace); }
            catch (IOException) when (!replace && File.Exists(path)) { Local(path); }
        }
        finally { File.Delete(temp); }
    }

    internal static string Route(string folder, string name, byte[] original)
    {
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        var path = Path.Combine(folder, Leaf(name));
        Write(path, original);
        return path;
    }

    internal static byte[] RouteSnapshot(System.Reflection.Assembly assembly, string folder)
    {
        var names = assembly.GetManifestResourceNames().Where(k => k.StartsWith("Route/", StringComparison.Ordinal))
            .Select(k => Leaf(k[6..])).ToArray();
        if (names.Length == 0) throw new InvalidDataException("未提供默认路线。");
        var routes = new System.Collections.Generic.Dictionary<string,byte[]>();
        int total = 0;
        foreach (string name in names)
        {
            var bytes = Read(Path.Combine(folder,name));
            if ((total += bytes.Length) > 4 * 1024 * 1024) throw new InvalidDataException("路线组超过 4 MB。");
            routes.Add(name,bytes);
        }
        return JsonSerializer.SerializeToUtf8Bytes(routes);
    }

    internal static void SeedRoutes(System.Reflection.Assembly assembly, string folder)
    {
        foreach (var key in assembly.GetManifestResourceNames().Where(k => k.StartsWith("Route/", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(key)!;
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            Route(folder, key[6..], bytes);
        }
    }
}
