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
    string[]? Routes = null, string Room = "", bool SkipImport = false, string SoloUid = "");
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

    internal sealed record Client(string GamePath, bool SkipImport);
    internal sealed record Pots(string Avatar, string TeamName, string[]? Routes, string Room, string SoloUid = "");
    private static readonly object Gate = new();

    private static (string Client, string Pots) Paths(string profile, string account)
    {
        var user = AccountScope.Accounts().Single(a => a.Id == account).UserName;
        var name = ExecutorFiles.Session(profile, account, user) + ".json";
        string FileFor(string module) => Path.Combine(ExecutorFiles.Folder(AppIdentity.DataDir, module, "配置文件"), name);
        return (FileFor("执行器"), FileFor("联机罐子"));
    }

    private static void Save(string profile, string account, GameConfig value, GameConfig? prior = null)
    {
        if (profile != ModuleMessaging.ProfileKey) throw new InvalidOperationException("登录账号已改变。");
        var paths = Paths(profile, account);
        static Client Device(GameConfig v) => new(v.GamePath, v.SkipImport);
        static Pots Role(GameConfig v) => new(v.Avatar, v.TeamName, v.Routes, v.Room, v.SoloUid);
        if (prior == null || Device(value) != Device(prior))
            ExecutorFiles.Write(paths.Client, JsonSerializer.SerializeToUtf8Bytes(Device(value), ExecutorFiles.Json), prior != null);
        if (prior == null || Role(value) != Role(prior))
            ExecutorFiles.Write(paths.Pots, JsonSerializer.SerializeToUtf8Bytes(Role(value), ExecutorFiles.Json), prior != null);
    }

    internal static Dictionary<string, GameConfig> Read(string profile)
    {
        if (profile != ModuleMessaging.ProfileKey) throw new InvalidOperationException("登录账号已改变。");
        var file = Path.Combine(AppIdentity.DataDir, "game-automation", profile + ".json");
        var legacy = File.Exists(file) ? ExecutorFiles.Load<Dictionary<string, GameConfig>>(file) : new();
#if LEGACY_EXECUTOR_HOST
        return legacy;
#else
        var values = new Dictionary<string, GameConfig>();
        foreach (var account in AccountScope.Accounts())
        {
            var id = account.Id;
            var paths = Paths(profile, id);
            if (!File.Exists(paths.Client) || !File.Exists(paths.Pots))
                Save(profile, id, legacy.GetValueOrDefault(id) ?? new GameConfig());
            var client = ExecutorFiles.Load<Client>(paths.Client);
            var role = ExecutorFiles.Load<Pots>(paths.Pots);
            values.Add(id, new(role.Avatar, client.GamePath, role.TeamName,
                role.Routes?.Where(k => k != "99").ToArray(), role.Room, client.SkipImport, role.SoloUid));
        }
        return values;
#endif
    }

    internal static void Update(string profile, Action<Dictionary<string, GameConfig>> change)
    {
        lock (Gate)
        {
            var values = Read(profile);
            var original = new Dictionary<string, GameConfig>(values);
            change(values);
            foreach (var (account, value) in values)
                if (original[account] != value) Save(profile, account, value, original[account]);
        }
    }
}
