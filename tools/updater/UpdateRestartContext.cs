using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SoulLink;

internal static class UpdateRestartContext
{
    private const string RestartArguments = "SOULLINK_UPDATE_RESTART_ARGS_V1";
    private const string ProtectedData = "SOULLINK_UPDATE_PROTECTED_DATA_V1";
    private const string ProtectedConfig = "SOULLINK_UPDATE_PROTECTED_CONFIG_V1";
    private const string DataOverride = "SOULLINK_DATA_DIR";
    private const string ConfigOverride = "SOULLINK_CONFIG";

    internal static void Set(ProcessStartInfo updater, string dataDir, string configPath,
        IReadOnlyList<string> uiArguments)
    {
        // Effective paths are needed for install protection even when the previous
        // launch used normal configuration discovery.
        SetPath(ProtectedData, DataOverride, dataDir);
        SetPath(ProtectedConfig, ConfigOverride, configPath);
        updater.Environment[RestartArguments] = JsonSerializer.Serialize(uiArguments);

        void SetPath(string installerVariable, string overrideVariable, string path)
        {
            string fullPath = Path.GetFullPath(path);
            updater.Environment[installerVariable] = fullPath;
            if (updater.Environment.TryGetValue(overrideVariable, out var previous) &&
                !string.IsNullOrWhiteSpace(previous))
                updater.Environment[overrideVariable] = fullPath;
            else
                updater.Environment.Remove(overrideVariable);
        }
    }

    internal static IEnumerable<string> ProtectedPaths()
    {
        // Older applications sent effective paths through the runtime variables.
        // Keep using those paths to protect installations updated by those versions.
        foreach (string variable in new[] { ProtectedData, ProtectedConfig, DataOverride, ConfigOverride })
            if (Environment.GetEnvironmentVariable(variable) is { } path && !string.IsNullOrWhiteSpace(path))
                yield return Path.GetFullPath(path);
    }

    internal static ProcessStartInfo CreateMainStartInfo(string executable, string directory)
    {
        string? serialized = Environment.GetEnvironmentVariable(RestartArguments);
        bool hasInstallContext = serialized != null ||
            Environment.GetEnvironmentVariable(ProtectedData) != null ||
            Environment.GetEnvironmentVariable(ProtectedConfig) != null;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = !hasInstallContext
        };
        if (!hasInstallContext) return start;

        start.Environment.Remove(RestartArguments);
        start.Environment.Remove(ProtectedData);
        start.Environment.Remove(ProtectedConfig);
        if (serialized != null)
        {
            var arguments = JsonSerializer.Deserialize<string[]>(serialized);
            if (arguments == null) throw new InvalidDataException("找不到更新前的启动参数。");
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
        }
        return start;
    }
}
