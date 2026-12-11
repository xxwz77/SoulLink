using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SoulLink.Models;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Services;

internal sealed record CoopRideMember(Guid Seat, string Uid, string Name, int Position, byte[]? NameImageBase64 = null);

internal static class CoopRideLaunch
{
    private static readonly ConcurrentDictionary<string,SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    internal static SemaphoreSlim InstallationGate(string exe) => Gates.GetOrAdd(exe, _ => new(1, 1));

    internal static Account[] LocalAccounts() => AccountScope.Accounts().Where(AccountScope.UsesLocalDelivery).ToArray();

    internal static string[] ConfigGroups(Account account) => BgiDataCenter.ListConfigs(account.UserName, "ScriptGroup")
        .Where(ValidGroupName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static string? GroupFile(string installationRoot, string groupName) => ValidGroupName(groupName)
        ? Path.Combine(installationRoot, "User", "ScriptGroup", groupName + ".json") : null;

    internal static bool TryReadSoloGroup(string exe, string name, out string file, out byte[] before, out byte[] updated)
    {
        file = "";
        before = updated = [];
        if (Path.GetDirectoryName(exe) is not { } root || GroupFile(root, name) is not { } groupFile) return false;
        file = groupFile;
        if (!File.Exists(file) || !ValidPath(root, file)) return false;
        before = File.ReadAllBytes(file);
        return TryPrepareSolo(before, out updated);
    }

    internal static bool TryApplySoloGroup(string exe, string name, int sessionId, Func<bool> current)
    {
        if (!current() || !TryReadSoloGroup(exe, name, out var file, out var before, out var updated)) return false;
        return TryReplaceGroup(file, before, updated, () => current() && ValidPath(Path.GetDirectoryName(exe)!, file) &&
            !BgiTaskPreparer.HasRunningProcess(sessionId, exe));
    }

    internal static bool TryReplaceGroup(string file, byte[] before, byte[] updated, Func<bool> canWrite)
    {
        if (!canWrite()) return false;
        if (ReferenceEquals(before, updated)) return before.AsSpan().SequenceEqual(File.ReadAllBytes(file));
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(updated);
                stream.Flush(flushToDisk: true);
            }
            if (!canWrite() || !before.AsSpan().SequenceEqual(File.ReadAllBytes(file))) return false;
            File.Replace(temp, file, null);
            return canWrite() && updated.AsSpan().SequenceEqual(File.ReadAllBytes(file));
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static bool TryPrepareSolo(byte[] bytes, out byte[] updated)
    {
        updated = bytes;
        try
        {
            var document = ReadGroup(bytes);
            if (document?["projects"] is not JsonArray projects) return false;
            var bulk = projects.OfType<JsonObject>().Where(project =>
                string.Equals((project["folderName"] as JsonValue)?.GetValue<string>(),
                    DogfoodRecordReader.ScriptFolder, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (bulk.Length == 0) return true; // Existing custom solo groups can use a different script.
            if (bulk.Length != 1) return false;
            var settings = bulk[0]["jsScriptSettingsObject"];
            if (settings is not null and not JsonObject) return false;
            var fields = settings as JsonObject ?? new JsonObject();
            if (fields["onlyActivate"] is JsonValue current && current.TryGetValue<bool>(out var enabled) && enabled)
                return true;
            fields["onlyActivate"] = true;
            if (settings == null) bulk[0]["jsScriptSettingsObject"] = fields;
            updated = SerializeGroup(document);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException)
        { return false; }
    }

    private static JsonNode? ReadGroup(byte[] bytes)
    {
        var utf8 = bytes.AsSpan();
        if (utf8.StartsWith(System.Text.Encoding.UTF8.Preamble)) utf8 = utf8[3..];
        return JsonNode.Parse(utf8, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
    }

    private static byte[] SerializeGroup(JsonNode group) =>
        JsonSerializer.SerializeToUtf8Bytes(group, new JsonSerializerOptions { WriteIndented = true });

    internal static bool ValidGroupName(string value)=> !string.IsNullOrWhiteSpace(value) && value.Length<=100 &&
        value==value.Trim() && value.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !value.Any(char.IsControl) &&
        value is not ("." or "..") && !value.EndsWith('.');
    internal static bool ValidPath(string root,string path)
    {
        for(string? entry=path; entry!=null; entry=Path.GetDirectoryName(entry))
        {
            if ((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0) return false;
            if(string.Equals(entry,root,StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
