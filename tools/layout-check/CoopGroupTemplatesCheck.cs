using System.Text.Json.Nodes;
using SoulLink.Services;

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--check-installed-legacy")
    throw new ArgumentException("Supply a verified BetterGI installation as the read-only source.");
var sample = Path.GetFullPath(args[0]);
var root = Directory.CreateTempSubdirectory("soullink-coop-group-check-");
try
{
    File.Create(Path.Combine(root.FullName, "BetterGI.exe")).Dispose();
    string groups = Directory.CreateDirectory(Path.Combine(root.FullName, "User", "ScriptGroup")).FullName;
    foreach (string folder in new[] { "AAA-Artifacts-Bulk-Supply", "ArtifactsGroupPurchasing" })
    {
        var dest = Directory.CreateDirectory(Path.Combine(root.FullName, "User", "JsScript", folder));
        foreach (string file in new[] { "manifest.json", "settings.json", "main.js" })
            File.Copy(Path.Combine(sample, "User", "JsScript", folder, file), Path.Combine(dest.FullName, file));
    }

    var initial = Path.Combine(groups, "已有配置.json");
    const string existingGroup = """{"name":"已有配置","index":5,"projects":[]}""";
    File.WriteAllText(initial, existingGroup);
    var paths = CoopGroupTemplates.Generate(root.FullName);
    Require(paths.Length == 3 && paths.All(path => Path.IsPathFullyQualified(path) && File.Exists(path)), "three groups");
    var groupsRead = paths.Select(path => JsonNode.Parse(File.ReadAllText(path))!.AsObject()).ToArray();
    Require(groupsRead.Select(group => group["index"]!.GetValue<int>()).SequenceEqual([6, 7, 8]), "indexes appended");
    Require(groupsRead.All(group => group["projects"] is JsonArray { Count: 1 }), "one JS project per group");
    var solo = Settings(groupsRead[0]);
    var main = Settings(groupsRead[1]);
    var alt = Settings(groupsRead[2]);
    Require(solo["onlyActivate"]!.GetValue<bool>() && solo["autoOnline"]!.GetValue<string>() == "", "solo activation and no automatic online action");
    Require(main["preKick"]!.GetValue<bool>() && !main["energySavingPlaceholder"]!.GetValue<bool>() &&
        !main["disableStrictMode"]!.GetValue<bool>() && !main["runDebug"]!.GetValue<bool>(), "main profile with strict mode");
    var extraRouteSchema = JsonNode.Parse(File.ReadAllText(Path.Combine(sample, "User", "JsScript", "ArtifactsGroupPurchasing", "settings.json")))!
        .AsArray().SingleOrDefault(row => row?["name"]?.GetValue<string>() == "runExtra");
    Require(extraRouteSchema == null ? main["runExtra"] == null :
        JsonNode.DeepEquals(main["runExtra"], extraRouteSchema["default"] ?? JsonValue.Create(false)),
        "main extra route follows the installed script default");
    Require(!alt["preKick"]!.GetValue<bool>() && alt["energySavingPlaceholder"]!.GetValue<bool>() &&
        alt["energySavingKey"]!.GetValue<string>() == "F2" && alt["runDebug"]!.GetValue<bool>() &&
        !alt["disableStrictMode"]!.GetValue<bool>(), "alternate debug and standby profile");
    Require(main["yourIndex"]!.GetValue<string>() == "" && alt["yourIndex"]!.GetValue<string>() == "", "no placeholder seat");

    var original = paths.Select(File.ReadAllBytes).ToArray();
    Require(CoopGroupTemplates.Generate(root.FullName).SequenceEqual(paths) &&
        paths.Select(File.ReadAllBytes).Zip(original).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)), "idempotent rerun");
    Require(File.ReadAllText(initial) == existingGroup, "other groups stay intact");

    string?[] upgradedFields = ["onlyActivate", null, "runDebug"];
    int[] reordered = [12, 3, 42];
    for (int i = 0; i < paths.Length; i++)
    {
        groupsRead[i]["index"] = reordered[i];
        if (upgradedFields[i] is { } field) Settings(groupsRead[i])[field] = false;
        if (i > 0) Settings(groupsRead[i])["runExtra"] = true;
        File.WriteAllText(paths[i], groupsRead[i].ToJsonString());
    }
    var customMain = File.ReadAllBytes(paths[1]);
    Require(CoopGroupTemplates.Generate(root.FullName).SequenceEqual(paths), "legacy groups are upgraded in place");
    var upgraded = paths.Select(File.ReadAllBytes).ToArray();
    for (int i = 0; i < paths.Length; i++)
    {
        var group = JsonNode.Parse(upgraded[i])!.AsObject();
        Require(group["index"]!.GetValue<int>() == reordered[i], "legacy upgrade preserves current order");
        if (upgradedFields[i] is { } field)
        {
            Require(Settings(group)[field]!.GetValue<bool>(), "legacy checkbox upgraded");
            Settings(groupsRead[i])[field] = true;
        }
        Require(JsonNode.DeepEquals(group, groupsRead[i]), "remaining group and project options unchanged");
    }
    Require(upgraded[1].AsSpan().SequenceEqual(customMain), "preserves user's customized main extra route without rewriting the file");
    Require(Settings(JsonNode.Parse(upgraded[2])!.AsObject())["energySavingPlaceholder"]!.GetValue<bool>(),
        "preserves alternate energy-saving place holding while enabling its debug mode");
    Require(CoopGroupTemplates.Generate(root.FullName).SequenceEqual(paths) &&
        paths.Select(File.ReadAllBytes).Zip(upgraded).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)) &&
        Directory.EnumerateFiles(groups).All(path => Path.GetExtension(path) == ".json"), "legacy upgrade is byte-idempotent and cleans staged files");

    groupsRead[1]["projects"]![0]!["jsScriptSettingsObject"]!["preKick"] = false;
    File.WriteAllText(paths[1], groupsRead[1].ToJsonString());
    var edited = File.ReadAllBytes(paths[1]);
    Settings(groupsRead[0])["onlyActivate"] = false;
    File.WriteAllText(paths[0], groupsRead[0].ToJsonString());
    var notYetUpgraded = File.ReadAllBytes(paths[0]);
    try
    {
        CoopGroupTemplates.Generate(root.FullName);
        throw new Exception("same-name edited group should cause a conflict");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains(CoopGroupTemplates.MainName)) { }
    Require(File.ReadAllBytes(paths[1]).AsSpan().SequenceEqual(edited), "hand-edited group preserved");
    Require(File.ReadAllBytes(paths[0]).AsSpan().SequenceEqual(notYetUpgraded), "custom conflict doesn't partially upgrade other templates");

    if (args.Length == 2)
    {
        var realPaths = paths.Select(path => Path.Combine(sample, "User", "ScriptGroup", Path.GetFileName(path))).ToArray();
        var realOriginals = realPaths.Select(File.ReadAllBytes).ToArray();
        for (int i = 0; i < paths.Length; i++)
            File.WriteAllBytes(paths[i], realOriginals[i]);
        Require(CoopGroupTemplates.Generate(root.FullName).SequenceEqual(paths), "installed legacy groups upgrade in an isolated directory");
        var realUpgraded = paths.Select(File.ReadAllBytes).ToArray();
        for (int i = 0; i < paths.Length; i++)
        {
            var expected = JsonNode.Parse(realOriginals[i])!.AsObject();
            if (upgradedFields[i] is { } field) Settings(expected)[field] = true;
            Require(JsonNode.DeepEquals(expected, JsonNode.Parse(realUpgraded[i])), "upgrade preserves all other installed settings");
            Require(File.ReadAllBytes(realPaths[i]).AsSpan().SequenceEqual(realOriginals[i]), "installed source remains byte-identical");
        }
        Require(realOriginals[1].AsSpan().SequenceEqual(realUpgraded[1]), "installed main group requires no update");
        Require(Settings(JsonNode.Parse(realUpgraded[2])!.AsObject())["energySavingPlaceholder"]!.GetValue<bool>(),
            "installed alternate upgrade keeps energy-saving place holding");
        Require(CoopGroupTemplates.Generate(root.FullName).SequenceEqual(paths) &&
            paths.Select(File.ReadAllBytes).Zip(realUpgraded).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)),
            "installed legacy groups remain byte-idempotent after upgrade");
        Console.WriteLine("PASS isolated migration of installed BetterGI groups, including preserved main and alternate settings.");
    }

    var alternateRoot = root.CreateSubdirectory("alternate-only").FullName;
    File.Create(Path.Combine(alternateRoot, "BetterGI.exe")).Dispose();
    string alternateGroups = Directory.CreateDirectory(Path.Combine(alternateRoot, "User", "ScriptGroup")).FullName;
    string coopFolder = "ArtifactsGroupPurchasing";
    var alternateScripts = Directory.CreateDirectory(Path.Combine(alternateRoot, "User", "JsScript", coopFolder));
    foreach (string file in new[] { "manifest.json", "settings.json", "main.js" })
        File.Copy(Path.Combine(sample, "User", "JsScript", coopFolder, file), Path.Combine(alternateScripts.FullName, file));
    var alternatePaths = CoopGroupTemplates.Generate(alternateRoot, CoopGroupTemplates.TemplateSet.AlternateOnly);
    Require(alternatePaths is [var alternatePath] && Path.GetFileNameWithoutExtension(alternatePath) == CoopGroupTemplates.AlternateName,
        "alternate result contains only alternate template");
    Require(Directory.EnumerateFiles(alternateGroups).Count() == 1 &&
        !Directory.Exists(Path.Combine(alternateRoot, "User", "JsScript", "AAA-Artifacts-Bulk-Supply")),
        "alternate-only works without the solo bulk script");
    var alternateGroup = JsonNode.Parse(File.ReadAllText(alternatePaths[0]))!.AsObject();
    var alternateSettings = Settings(alternateGroup);
    Require(alternateGroup["projects"]![0]!["folderName"]!.GetValue<string>() == coopFolder &&
        !alternateSettings["preKick"]!.GetValue<bool>() &&
        alternateSettings["energySavingPlaceholder"]!.GetValue<bool>() &&
        alternateSettings["energySavingKey"]!.GetValue<string>() == "F2" && alternateSettings["runDebug"]!.GetValue<bool>(),
        "alternate-only reads the coop project and uses standby/debug settings");

    var unrelatedGroups = new[] { CoopGroupTemplates.SoloName, CoopGroupTemplates.MainName }.Select((name, index) =>
    {
        string path = Path.Combine(alternateGroups, name + ".json");
        File.WriteAllText(path, new JsonObject { ["name"] = name, ["index"] = index + 8, ["projects"] = new JsonArray() }.ToJsonString());
        return (Path: path, Original: File.ReadAllBytes(path));
    }).ToArray();
    var alternateOriginal = File.ReadAllBytes(alternatePaths[0]);
    Require(CoopGroupTemplates.Generate(alternateRoot, CoopGroupTemplates.TemplateSet.AlternateOnly).SequenceEqual(alternatePaths) &&
        File.ReadAllBytes(alternatePaths[0]).AsSpan().SequenceEqual(alternateOriginal), "alternate-only rerun is idempotent");
    Require(unrelatedGroups.All(group => File.ReadAllBytes(group.Path).AsSpan().SequenceEqual(group.Original)),
        "alternate-only never validates or alters another template's customized contents");
    alternateSettings["runDebug"] = false;
    File.WriteAllText(alternatePaths[0], alternateGroup.ToJsonString());
    Require(CoopGroupTemplates.Generate(alternateRoot, CoopGroupTemplates.TemplateSet.AlternateOnly).SequenceEqual(alternatePaths) &&
        File.ReadAllBytes(alternatePaths[0]).AsSpan().SequenceEqual(alternateOriginal), "alternate-only upgrades its own generated legacy file");
    Require(unrelatedGroups.All(group => File.ReadAllBytes(group.Path).AsSpan().SequenceEqual(group.Original)),
        "alternate-only legacy upgrade leaves customized groups outside its scope alone");
    Console.WriteLine("PASS BetterGI group templates: settings, legacy and alternate-only upgrades, idempotency, customized files");
}
finally
{
    var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    if (string.Equals(root.Parent?.FullName, parent, StringComparison.OrdinalIgnoreCase) &&
        root.Name.StartsWith("soullink-coop-group-check-", StringComparison.Ordinal)) root.Delete(recursive: true);
}

static JsonObject Settings(JsonObject group) => group["projects"]![0]!["jsScriptSettingsObject"]!.AsObject();

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
