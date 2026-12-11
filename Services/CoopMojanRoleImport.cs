using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal sealed record CoopMojanRoleCandidate(string Name, string Uid, byte[]? NameImage, bool? Main)
{
    public override string ToString() => nameof(CoopMojanRoleCandidate);
}

internal static class CoopMojanRoleImport
{
    private const int MaxSettingsBytes = 2 * 1024 * 1024;
    private const int MaxCandidates = 32;
    private sealed record Identity(string Name, string Uid, bool? Main);

    internal static Task<CoopMojanRoleCandidate[]> ReadAsync(string accountId, CancellationToken ct) =>
        ReadAccountAsync(accountId, user => ReadForUser(AppIdentity.DataDir, user, ct), ct);

    internal static Task<CoopMojanRoleCandidate[]> ReadSelectedFolderAsync(string accountId, string folder, CancellationToken ct) =>
        ReadAccountAsync(accountId, user => ReadSelectedFolder(folder, user, ct), ct);

    private static Task<CoopMojanRoleCandidate[]> ReadAccountAsync(string accountId,
        Func<string, CoopMojanRoleCandidate[]> read, CancellationToken ct) => Task.Run(() =>
    {
        var config = App.Config;
        var account = FindAccount(config, accountId);
        if (account == null) return [];
        string user = account.UserName;
        var result = read(user);
        ct.ThrowIfCancellationRequested();
        return ReferenceEquals(config, App.Config) && ReferenceEquals(account, FindAccount(config, accountId)) &&
            account.UserName == user ? result : [];
    }, ct);

    private static Account? FindAccount(AppConfig config, string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        var accounts = AccountScope.Accounts(config).Where(AccountScope.UsesLocalDelivery).ToArray();
        var matches = accounts.Where(account => account.Id == accountId).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].UserName)) return null;
        string bare = SessionService.BareName(matches[0].UserName);
        return accounts.Count(account => string.Equals(SessionService.BareName(account.UserName), bare,
            StringComparison.OrdinalIgnoreCase)) == 1 ? matches[0] : null;
    }

    // The Mojan plugin stores each Windows session under its exact configured username.
    // Its transient matching files contain other players and are deliberately outside this reader.
    internal static CoopMojanRoleCandidate[] ReadForUser(string dataDirectory, string user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(user) || !LocalPath(dataDirectory)) return [];
        try
        {
            return ReadManaged(dataDirectory, user, selectedRoot: null, ct) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static CoopMojanRoleCandidate[] ReadSelectedFolder(string folder, string user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!LocalPath(folder)) return [];
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            string data = Path.Combine(root, "data");
            var managed = ReadManaged(root, user, root, ct) ?? ReadManaged(data, user, root, ct);
            if (managed != null) return managed;

            using var document = ReadJson(Path.Combine(root, "config.json"), out _);
            return document == null ? [] : ReadCandidates(default, Property(document.RootElement, "schedules"),
                standalone: true, [Path.Combine(root, "namePng")], ct);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    // Null means no managed settings file exists. An existing invalid file never falls through to another source.
    private static CoopMojanRoleCandidate[]? ReadManaged(string directory, string user, string? selectedRoot, CancellationToken ct)
    {
        using var current = ReadJson(Path.Combine(directory, "mojan-sessions-v2.json"), out bool missing);
        using var previous = missing ? ReadJson(Path.Combine(directory, "mojan-sessions.json"), out missing) : null;
        if (missing) return null;
        var rows = current != null ? Property(current.RootElement, "sessions") : previous?.RootElement ?? default;
        var profile = Property(Property(rows, user), "profile");
        if (!string.Equals(Text(profile, "user"), user, StringComparison.OrdinalIgnoreCase)) return [];

        string managed = Path.Combine(directory, "mojan", "namePng");
        string original = Text(profile, "sourceDirectory");
        string[] images = LocalPath(original) && (selectedRoot == null || InsideFolder(selectedRoot, original))
            ? [managed, Path.Combine(original, "namePng")] : [managed];
        return ReadCandidates(profile, Property(profile, "schedules"), standalone: false, images, ct);
    }

    private static CoopMojanRoleCandidate[] ReadCandidates(JsonElement profile, JsonElement schedules,
        bool standalone, string[] imageDirectories, CancellationToken ct)
    {
        var identities = new List<Identity>();
        Add(profile, "gameName");
        if (schedules.ValueKind == JsonValueKind.Array)
            foreach (var schedule in schedules.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (identities.Count >= MaxCandidates) break;
                var trigger = Property(schedule, "trigger");
                var action = Property(schedule, "action");
                if ((standalone ? Text(trigger, "type") : Text(schedule, "trigger")) == "trigger-ride")
                    Add(standalone ? Property(trigger, "config") : Property(schedule, "triggerConfig"), "username");
                if ((standalone ? Text(action, "type") : Text(schedule, "action")) == "auto-online")
                    Add(standalone ? Property(action, "config") : Property(schedule, "actionConfig"), "username");
            }

        var result = new List<CoopMojanRoleCandidate>(identities.Count);
        foreach (var identity in identities)
        {
            ct.ThrowIfCancellationRequested();
            byte[]? image = null;
            foreach (string directory in imageDirectories)
            {
                image = ReadImage(directory, identity.Name);
                if (image != null) break;
            }
            result.Add(new(identity.Name, identity.Uid, image, identity.Main));
        }
        return result.ToArray();

        void Add(JsonElement role, string nameKey)
        {
            string name = Text(role, nameKey);
            var rawUid = Property(role, "uid");
            string uid = rawUid.ValueKind == JsonValueKind.Number ? rawUid.GetRawText() : Text(role, "uid");
            if (name.Length is < 1 or > 40 || name.Any(char.IsControl) || uid.Length is < 9 or > 10 ||
                uid[0] == '0' || !uid.All(char.IsAsciiDigit)) return;
            bool? main = IsMain(role);
            int existing = identities.FindIndex(candidate => candidate.Uid == uid);
            if (existing < 0 && identities.Count < MaxCandidates) identities.Add(new(name, uid, main));
            else if (existing >= 0 && identities[existing] is { Name: var currentName, Main: null } && currentName == name && main.HasValue)
                identities[existing] = new(name, uid, main);
        }
    }

    private static JsonDocument? ReadJson(string path, out bool missing)
    {
        var bytes = ReadBytes(path, MaxSettingsBytes, out missing);
        if (bytes == null) return null;
        var json = bytes.AsMemory();
        if (json.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) json = json[3..];
        return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
    }

    private static JsonElement Property(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) return default;
        JsonElement result = default;
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (result.ValueKind != JsonValueKind.Undefined) return default;
            result = property.Value;
        }
        return result;
    }

    private static string Text(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString()?.Trim() ?? "" : "";

    private static bool? IsMain(JsonElement value)
        => MainFromFlag(Property(value, "notHost")) ?? MainFromFlag(Property(value, "noHost"));

    private static bool? MainFromFlag(JsonElement value) => value switch
    {
        { ValueKind: JsonValueKind.True } => false,
        { ValueKind: JsonValueKind.False } => true,
        { ValueKind: JsonValueKind.String } text when bool.TryParse(text.GetString(), out bool noHost) => !noHost,
        _ => null,
    };

    private static byte[]? ReadImage(string directory, string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith(' ') || name.EndsWith('.')) return null;
        string first = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal))
                && "0123456789¹²³".Contains(first[3]))) return null;
        try
        {
            var image = ReadBytes(Path.Combine(directory, name + ".png"), CoopRoleImage.MaxPngBytes, out _);
            return CoopRoleImage.Preview(image) != null ? image : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static bool LocalPath(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        !path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool InsideFolder(string root, string path)
    {
        string relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static byte[]? ReadBytes(string path, int limit, out bool missing)
    {
        missing = false;
        if (!LocalPath(path)) return null;
        path = Path.GetFullPath(path);
        try
        {
            if (!PlainPath(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            if (length <= 0 || length > limit) return null;
            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 && PlainPath(path) ? bytes : null;
        }
        catch (FileNotFoundException) { missing = true; return null; }
        catch (DirectoryNotFoundException) { missing = true; return null; }
    }

    private static bool PlainPath(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
