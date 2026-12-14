using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.CoopSeat;

// Linked into both modules. Only UI actions write, and always merge the current snapshot.
// Ignore any legacy UID. The linked co-op role is the only identity source.
internal sealed record GameConfig(string Avatar = "", string GamePath = "", string TeamName = "",
    string[]? Routes = null, string Room = "", bool SkipImport = false);
internal static class GameSettings
{
    // Resolve at use time. Do not turn an inferred path into a permanent override.
    internal static string ResolveGamePath(string accountId, string? manual)
    {
        if (!string.IsNullOrWhiteSpace(manual)) return manual;
        try
        {
            var accounts = AccountScope.Accounts().Where(a => a.Id == accountId).Take(2).ToArray();
            if (accounts is not [var account]) return "";
            string exe = BgiPathResolver.GetBoundPath(account.UserName);
            if (string.IsNullOrEmpty(exe)) return "";
            return ReadBgiGamePath(exe);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or JsonException or InvalidOperationException or NotSupportedException)
        {
            // A running game can still be attached without a valid launch path.
            return "";
        }
    }

    internal static string ReadBgiGamePath(string exe)
    {
        if (!Path.IsPathFullyQualified(exe) || !char.IsAsciiLetter(exe[0]) || exe[1] != ':' ||
            Path.GetDirectoryName(exe) is not { } root)
            throw new InvalidDataException("当前会话未绑定 BGI，请手动选择原神程序。");
        var folder = Path.Combine(root, "User");
        var file = Path.Combine(folder, "config.json");
        if (!File.Exists(file) || new FileInfo(file).Length > 8 * 1024 * 1024 ||
            ((File.GetAttributes(root) | File.GetAttributes(folder) | File.GetAttributes(file)) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("无法读取该会话的 BGI 配置，请手动选择原神程序。");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var json = JsonDocument.Parse(stream, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!json.RootElement.TryGetProperty("genshinStartConfig", out var block) ||
            !block.TryGetProperty("installPath", out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("该会话的 BGI 未填写原神位置，请手动选择游戏程序。");
        return GameExecutable.Validate(value.GetString()!);
    }

    private static string FileName(string profile)
    {
        if (profile != ModuleMessaging.ProfileKey) throw new InvalidOperationException("登录账号已改变。");
        return Path.Combine(AppIdentity.DataDir, "game-automation", profile + ".json");
    }

    internal static Dictionary<string, GameConfig> Read(string profile)
    {
        var file = FileName(profile);
        if (!File.Exists(file)) return new();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var settings = JsonSerializer.Deserialize<Dictionary<string, GameConfig>>(stream) ?? throw new InvalidDataException();
        foreach (var (account, config) in settings)
            if (config.Routes is { } routes && routes.Contains("99"))
                settings[account] = config with { Routes = routes.Where(id => id != "99").ToArray() };
        return settings;
    }

    internal static void Update(string profile, Action<Dictionary<string, GameConfig>> change)
    {
        var values = Read(profile);
        change(values);
        var file = FileName(profile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(values));
            File.Move(temporary, file, true);
        }
        finally { File.Delete(temporary); }
    }
}
