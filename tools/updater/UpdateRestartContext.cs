using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SoulLink;

internal static class UpdateRestartContext
{
    private const string RestartArguments = "SOULLINK_UPDATE_RESTART_ARGS_V1";

    internal static void Set(ProcessStartInfo updater, string dataDir, string configPath,
        IReadOnlyList<string> uiArguments)
    {
        updater.Environment["SOULLINK_DATA_DIR"] = Path.GetFullPath(dataDir);
        updater.Environment["SOULLINK_CONFIG"] = Path.GetFullPath(configPath);
        updater.Environment[RestartArguments] = JsonSerializer.Serialize(uiArguments);
    }

    internal static ProcessStartInfo CreateMainStartInfo(string executable, string directory)
    {
        string? serialized = Environment.GetEnvironmentVariable(RestartArguments);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = serialized == null
        };
        if (serialized == null) return start;

        var arguments = JsonSerializer.Deserialize<string[]>(serialized);
        if (arguments == null) throw new InvalidDataException("找不到更新前的启动参数。");
        start.Environment.Remove(RestartArguments);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
}
