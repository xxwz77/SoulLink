using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SoulLink.Services;

internal static partial class CoopGroupTemplates
{
    internal const string SoloName = "SoulLink 单人狗粮批发";
    internal const string MainName = "SoulLink 联机狗粮（大号）";
    internal const string AlternateName = "SoulLink 联机狗粮（小号）";
    private const string BulkFolder = "AAA-Artifacts-Bulk-Supply";
    private const string CoopFolder = "ArtifactsGroupPurchasing";
    private const string ManualTeamMode = "按照下列配置自动进入并运行";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed record Project(string Title, string Folder, string Source, JsonObject Settings, JsonArray Schema);
    private sealed record Template(string Name, Project Project, JsonObject Settings, JsonObject? PreviousSettings = null);
    private sealed record Group(string Path, byte[]? Content = null, byte[]? PreviousContent = null);
    private sealed record StagedGroup(Group Group, string Temp, string? Backup);
    internal enum TemplateSet { All, AlternateOnly }

    // Only the verified stopped-account entry point calls the writer in the desktop app.
    internal static string[] Generate(string bgiRoot) => Generate(bgiRoot, TemplateSet.All);
    internal static string[] Generate(string bgiRoot, TemplateSet templates) => Write(Build(bgiRoot, templates));

    private static Group[] Build(string bgiRoot, TemplateSet templates)
    {
        if (!Enum.IsDefined(templates)) throw new ArgumentOutOfRangeException(nameof(templates));
        if (!Path.IsPathFullyQualified(bgiRoot) || bgiRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("须使用本机 BetterGI 安装的完整路径。");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(bgiRoot));
        string folder = Path.Combine(root, "User", "ScriptGroup");
        RequireLocalEntry(Path.Combine(root, "BetterGI.exe"));
        RequireLocalEntry(folder);
        var requested = new List<Template>();
        if (templates == TemplateSet.All)
        {
            var bulk = ReadProject(root, BulkFolder);
            var solo = (JsonObject)bulk.Settings.DeepClone();
            Set(bulk, solo, "onlyActivate", false);
            Set(bulk, solo, "autoOnline", "");
            Set(bulk, solo, "fastMode", false);
            var oldSolo = (JsonObject)solo.DeepClone();
            Set(bulk, solo, "onlyActivate", true);
            requested.Add(new(SoloName, bulk, solo, oldSolo));
        }

        var coop = ReadProject(root, CoopFolder);
        var shared = (JsonObject)coop.Settings.DeepClone();
        Set(coop, shared, "groupMode", ManualTeamMode);
        Set(coop, shared, "runningOrder", "1");
        Set(coop, shared, "yourIndex", "");
        Set(coop, shared, "autoReonline", "0");
        Set(coop, shared, "waitingOneDragon", "");
        Set(coop, shared, "afterOneDragon", "");
        Set(coop, shared, "disableStrictMode", false);
        Set(coop, shared, "runDebug", false);
        Set(coop, shared, "energySavingKey", "F2");
        for (int i = 1; i <= 4; i++)
        {
            Set(coop, shared, $"p{i}UID", "");
            Set(coop, shared, $"p{i}Name", "");
        }
        if (templates == TemplateSet.All)
        {
            var main = (JsonObject)shared.DeepClone();
            Set(coop, main, "preKick", true);
            Set(coop, main, "energySavingPlaceholder", false);
            requested.Add(new(MainName, coop, main));
        }
        Set(coop, shared, "preKick", false);
        Set(coop, shared, "energySavingPlaceholder", true);
        var oldAlternate = (JsonObject)shared.DeepClone();
        Set(coop, shared, "runDebug", true);
        requested.Add(new(AlternateName, coop, shared, oldAlternate));

        var paths = requested.Select(entry => Path.Combine(folder, entry.Name + ".json")).ToArray();
        int lastIndex = 0;
        foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
        {
            RequireLocalEntry(file);
            JsonObject? existing;
            try { existing = JsonNode.Parse(File.ReadAllText(file)) as JsonObject; }
            catch (JsonException) { continue; } // An unreadable reserved filename is still rejected below.
            if (existing?["index"] is JsonValue index && index.TryGetValue<int>(out var value))
                lastIndex = Math.Max(lastIndex, value);
            if (existing?["name"] is JsonValue name && name.TryGetValue<string>(out var groupName) &&
                requested.Any(item => string.Equals(item.Name, groupName, StringComparison.OrdinalIgnoreCase)) &&
                !paths.Contains(file, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"配置组「{groupName}」已在其他文件中存在，已保留现有配置。");
        }

        var groups = new Group[requested.Count];
        for (int i = 0; i < requested.Count; i++)
        {
            var (name, project, settings, previousSettings) = requested[i];
            string path = paths[i];
            if (!File.Exists(path))
            {
                groups[i] = new(path, Serialize(CreateGroup(name, checked(++lastIndex), project, settings)));
                continue;
            }

            RequireLocalEntry(path);
            byte[] original = File.ReadAllBytes(path);
            JsonObject? existing;
            try { existing = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(original).TrimStart('\uFEFF')) as JsonObject; }
            catch (JsonException) { existing = null; }
            // BetterGI may reorder otherwise unchanged groups. Keep the active order through the upgrade.
            if (existing?["index"] is not JsonValue index || !index.TryGetValue<int>(out int existingIndex))
                throw Conflict(name);
            var desired = CreateGroup(name, existingIndex, project, settings);
            KeepUnmanagedSettings(desired, existing, project);
            if (JsonNode.DeepEquals(desired, existing) || SameDispatchedGroup(desired, existing, project))
                groups[i] = new(path);
            else
            {
                if (previousSettings == null) throw Conflict(name);
                var previous = CreateGroup(name, existingIndex, project, previousSettings);
                KeepUnmanagedSettings(previous, existing, project);
                if (!JsonNode.DeepEquals(previous, existing)) throw Conflict(name);
                groups[i] = new(path, Serialize(desired), original);
            }
        }
        return groups;
    }

    // The launch path fills a complete four-seat roster into a previously generated
    // group. Compare only a disposable copy; never copy any previous roster into
    // a fresh template, an upgrade, another role or a different run.
    private static bool SameDispatchedGroup(JsonObject desired, JsonObject existing, Project project)
    {
        if (project.Folder != CoopFolder || existing["projects"] is not JsonArray { Count: 1 } items ||
            items[0] is not JsonObject item || item["jsScriptSettingsObject"] is not JsonObject current ||
            current["yourIndex"] is not JsonValue slot || !slot.TryGetValue<string>(out var position) ||
            position is not ("1" or "2" or "3" or "4")) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var copy = (JsonObject)existing.DeepClone();
        var stripped = copy["projects"]![0]!["jsScriptSettingsObject"]!.AsObject();
        stripped["yourIndex"] = "";
        for (int i = 1; i <= 4; i++)
        {
            if (current[$"p{i}UID"] is not JsonValue uid || !uid.TryGetValue<string>(out var id) ||
                id.Length is < 9 or > 10 || !id.All(char.IsAsciiDigit) || !seen.Add(id) ||
                current[$"p{i}Name"] is not JsonValue name || !name.TryGetValue<string>(out var label) ||
                string.IsNullOrWhiteSpace(label) || label.Length > 40 || label.Any(char.IsControl)) return false;
            stripped[$"p{i}UID"] = "";
            stripped[$"p{i}Name"] = "";
        }
        return JsonNode.DeepEquals(desired, copy);
    }

    private static InvalidOperationException Conflict(string name) =>
        new($"配置组「{name}」已存在且内容不同，已保留现有配置。");

    private static byte[] Serialize(JsonObject model) => JsonSerializer.SerializeToUtf8Bytes(model, Json);

    private static void KeepUnmanagedSettings(JsonObject template, JsonObject existing, Project project)
    {
        // BetterGI expands the group's pathing configuration when it saves. Preserve those values.
        var defaults = template["config"]!["pathingConfig"]!.AsObject();
        if (existing["config"] is JsonObject config && config["pathingConfig"] is JsonObject pathing)
            foreach (var (key, value) in pathing)
                if (!defaults.ContainsKey(key)) defaults.Add(key, value?.DeepClone());

        // The user's extra-route preference is independent of these templates.
        if (project.Folder != CoopFolder || existing["projects"] is not JsonArray { Count: 1 } entries ||
            entries[0] is not JsonObject entry || entry["jsScriptSettingsObject"] is not JsonObject existingSettings) return;
        var settings = template["projects"]![0]!["jsScriptSettingsObject"]!.AsObject();
        const string extraRoute = "runExtra";
        if (existingSettings.TryGetPropertyValue(extraRoute, out var extra)) settings[extraRoute] = extra?.DeepClone();
        else settings.Remove(extraRoute);
    }

    private static string[] Write(Group[] groups, Action? requireClosed = null)
    {
        var files = new List<StagedGroup>();
        var applied = new List<StagedGroup>();
        bool committed = false;
        try
        {
            foreach (var group in groups)
            {
                if (group.Content is not { } content) continue;
                requireClosed?.Invoke();
                RequireLocalEntry(Path.GetDirectoryName(group.Path)!);
                string staged = group.Path + "." + Guid.NewGuid().ToString("N");
                var file = new StagedGroup(group, staged + ".tmp", group.PreviousContent != null ? staged + ".bak" : null);
                using var stream = new FileStream(file.Temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                files.Add(file);
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            foreach (var file in files)
            {
                var (group, temp, backup) = file;
                requireClosed?.Invoke();
                RequireLocalEntry(Path.GetDirectoryName(group.Path)!);
                if (backup == null) File.Move(temp, group.Path);
                else
                {
                    RequireLocalEntry(group.Path);
                    if (!MatchesFile(group.Path, group.PreviousContent!)) throw ChangedDuringWrite();
                    try { File.Replace(temp, group.Path, backup); }
                    catch
                    {
                        if (File.Exists(backup)) applied.Add(file);
                        throw;
                    }
                }
                applied.Add(file);
                if (backup != null && !MatchesFile(backup, group.PreviousContent!)) throw ChangedDuringWrite();
            }
            foreach (var (group, _, _) in applied)
                if (!MatchesFile(group.Path, group.Content!))
                    throw new IOException("写入后的配置组核验失败。");
            committed = true;
            return groups.Select(group => group.Path).ToArray();
        }
        catch
        {
            foreach (var (group, _, backup) in Enumerable.Reverse(applied))
            {
                if (!File.Exists(group.Path) && backup != null) File.Move(backup, group.Path);
                else if (MatchesFile(group.Path, group.Content!))
                {
                    if (backup == null) File.Delete(group.Path);
                    else File.Replace(backup, group.Path, null);
                }
            }
            throw;
        }
        finally
        {
            foreach (var (_, temp, backup) in files)
            {
                File.Delete(temp);
                if (committed && backup != null) File.Delete(backup);
            }
        }
    }

    private static bool MatchesFile(string path, byte[] content)
    {
        if (!File.Exists(path)) return false;
        RequireLocalEntry(path);
        return content.AsSpan().SequenceEqual(File.ReadAllBytes(path));
    }

    private static IOException ChangedDuringWrite() => new("写入时检测到 BetterGI 配置组已变更，未覆盖变更后的配置。");

    private static Project ReadProject(string bgiRoot, string directory)
    {
        string project = Path.Combine(bgiRoot, "User", "JsScript", directory);
        string manifestPath = Path.Combine(project, "manifest.json");
        RequireLocalEntry(manifestPath);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath));
        string? title = manifest?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(title) || manifest?["main"]?.GetValue<string>() != "main.js" ||
            manifest["settings_ui"]?.GetValue<string>() != "settings.json")
            throw new InvalidOperationException($"已安装脚本「{directory}」的入口或自定义设置格式不受支持。");
        string sourcePath = Path.Combine(project, "main.js"), settingsPath = Path.Combine(project, "settings.json");
        RequireLocalEntry(sourcePath);
        RequireLocalEntry(settingsPath);
        if (JsonNode.Parse(File.ReadAllText(settingsPath)) is not JsonArray schema)
            throw new InvalidOperationException($"已安装脚本「{title}」缺少自定义设置。");
        var defaults = new JsonObject();
        foreach (var row in schema.OfType<JsonObject>())
        {
            if (row["name"]?.GetValue<string>() is not { Length: > 0 } field) continue;
            var initial = row["default"]?.DeepClone() ?? (row["type"]?.GetValue<string>() switch
            {
                "checkbox" => JsonValue.Create(false),
                "input-text" => JsonValue.Create(""),
                "select" => row["options"]?.AsArray().FirstOrDefault()?.DeepClone(),
                _ => null,
            });
            if (initial != null && !defaults.TryAdd(field, initial))
                throw new InvalidOperationException($"已安装脚本「{title}」的自定义设置有重复字段。");
        }
        return new(title, directory, File.ReadAllText(sourcePath), defaults, schema);
    }

    private static void Set(Project project, JsonObject settings, string field, JsonNode value)
    {
        var row = project.Schema.OfType<JsonObject>().SingleOrDefault(item => item["name"]?.GetValue<string>() == field);
        string? type = row?["type"]?.GetValue<string>();
        bool supported = type switch
        {
            "input-text" => value.GetValueKind() == JsonValueKind.String,
            "checkbox" => value.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            "select" => row?["options"] is JsonArray options && options.Any(option => JsonNode.DeepEquals(option, value)),
            _ => false,
        };
        bool consumesField = Regex.IsMatch(project.Source, @"\bsettings\." + Regex.Escape(field) + @"\b") ||
            (Regex.IsMatch(field, "^p[1-4](?:UID|Name)$") &&
             project.Source.Contains(field.EndsWith("UID", StringComparison.Ordinal) ? "}UID`]" : "}Name`]", StringComparison.Ordinal));
        if (!supported || !consumesField)
            throw new InvalidOperationException($"已安装脚本「{project.Title}」不支持配置字段 {field}，未生成配置组。");
        settings[field] = value;
    }

    private static JsonObject CreateGroup(string name, int index, Project project, JsonObject settings) => new()
    {
        ["index"] = index,
        ["taskCenterStartTaskId"] = null,
        ["name"] = name,
        ["config"] = new JsonObject
        {
            ["pathingConfig"] = new JsonObject { ["enabled"] = true, ["autoPickEnabled"] = true, ["jsScriptUseEnabled"] = true },
            ["shellConfig"] = new JsonObject { ["disable"] = false, ["timeout"] = 60, ["noWindow"] = true, ["output"] = true },
            ["enableShellConfig"] = false,
            ["autoPickConfig"] = new JsonObject { ["whiteList"] = new JsonArray(), ["blackList"] = new JsonArray() },
        },
        ["projects"] = new JsonArray(new JsonObject
        {
            ["taskCenterTaskId"] = null,
            ["name"] = project.Title,
            ["folderName"] = project.Folder,
            ["jsScriptSettingsObject"] = settings,
            ["soloTaskSettingsObject"] = null,
            ["nextFlag"] = false,
            ["index"] = 1,
            ["type"] = "Javascript",
            ["status"] = "Enabled",
            ["schedule"] = "Daily",
            ["runNum"] = 1,
            ["allowJsNotification"] = false,
            ["allowJsHTTPHash"] = "",
        }),
    };

    private static void RequireLocalEntry(string path)
    {
        for (string? item = path; item != null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("BetterGI 安装、脚本或配置组目录包含重定向，无法确认独立安装。");
    }
}
