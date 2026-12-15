using System;
using System.Diagnostics;
using System.IO;
using SoulLink;
using SoulLink.Services;

const string Data = "SOULLINK_DATA_DIR", Config = "SOULLINK_CONFIG";
var root = Directory.CreateTempSubdirectory("SoulLink-UpdateRestart-");
string exe = Path.Combine(root.FullName, "SoulLink.exe");
string local = Path.Combine(root.FullName, "data");
string legacy = Path.Combine(root.FullName, "legacy");
string portable = Path.Combine(root.FullName, "config.portable.json");
string[] restart = ["--identity=SoulLink", "--quiet", "--page=console"];
string? originalData = Environment.GetEnvironmentVariable(Data);
string? originalConfig = Environment.GetEnvironmentVariable(Config);

try
{
    string localConfig = Path.Combine(local, "config.json");
    string legacyConfig = Path.Combine(legacy, "config.json");
    Check("normal launch", [], local, localConfig, false);
    Check("different identity", ["--identity=Other"], local, localConfig, false);
    Check("only data override", restart, local, null, false);
    Check("only config override", restart, null, localConfig, false);
    Check("custom config", restart, local, Path.Combine(local, "other.json"), false);
    string custom = Path.Combine(root.FullName, "custom");
    Check("custom directory", restart, custom, Path.Combine(custom, "config.json"), false);
    Check("legacy updater, default paths", restart, local, localConfig, true);

    var updater = new ProcessStartInfo();
    UpdateRestartContext.Set(updater, local, localConfig, restart);
    if (updater.Environment.ContainsKey(Data) || updater.Environment.ContainsKey(Config))
        throw new Exception("Current updater introduced runtime overrides");

    Directory.CreateDirectory(legacy);
    File.WriteAllText(legacyConfig, "{}");
    Check("existing legacy config", restart, legacy, legacyConfig, true);
    Check("explicit empty local directory", restart, local, localConfig, false);
    File.WriteAllText(localConfig, "{}");
    Check("both configs, local is default", restart, local, localConfig, true);
    Check("both configs, explicit legacy", restart, legacy, legacyConfig, false);
    File.WriteAllText(portable, "{}");
    Check("portable config", restart, local, localConfig, false);
    await LoginStartupCheck.RunAsync(root.FullName);
}
finally
{
    Environment.SetEnvironmentVariable(Data, originalData);
    Environment.SetEnvironmentVariable(Config, originalConfig);
    root.Delete(recursive: true);
}

void Check(string name, string[] launchArgs, string? data, string? config, bool expected)
{
    Environment.SetEnvironmentVariable(Data, data);
    Environment.SetEnvironmentVariable(Config, config);
    bool restored = AppIdentity.RestoreDefaultPathsAfterUpdate(launchArgs, exe, legacy);
    var worker = new ProcessStartInfo();
    worker.Environment.TryGetValue(Data, out var inheritedData);
    worker.Environment.TryGetValue(Config, out var inheritedConfig);
    if (restored != expected || inheritedData != (expected ? null : data) ||
        inheritedConfig != (expected ? null : config))
        throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
