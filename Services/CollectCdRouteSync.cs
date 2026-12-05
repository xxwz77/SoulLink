using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    internal sealed class CollectCdRouteSync
    {
        private const string ScriptName = "采集cd管理";
        private const string ToolName = "采集cd管理路线工具.exe";

        private readonly string _scriptDirectory;
        internal string ToolPath { get; }
        internal sealed record CollectorOption(string Id, string Name);

        private CollectCdRouteSync(string scriptDirectory, string toolPath)
        {
            _scriptDirectory = scriptDirectory;
            ToolPath = toolPath;
        }

        internal static CollectCdRouteSync Resolve(string targetRoot, CancellationToken cancellationToken, string? selected = null)
        {
            string scripts = ResolveScriptsDirectory(targetRoot);
            string legacyScript = Path.Combine(scripts, ScriptName);
            string legacyTool = Path.Combine(legacyScript, "pathing", ToolName);
            cancellationToken.ThrowIfCancellationRequested();
            if (selected == null && File.Exists(legacyTool) && HasRouteMappings(legacyScript))
                return new CollectCdRouteSync(legacyScript, legacyTool);

            var candidates = FindCandidates(scripts, cancellationToken).ToArray();
            if (selected != null)
                return candidates.FirstOrDefault(candidate => string.Equals(OptionId(scripts, candidate,
                    ReadVersion(candidate._scriptDirectory)), selected, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("此会话已选的采集 JS 版本不可用，请重新选择。");
            if (candidates.Length == 1) return candidates[0];
            if (candidates.Length > 1)
                throw new InvalidOperationException("找到多个已有路线映射的采集 CD 管理路线工具，请在路线仓库中选择该会话使用的版本。");
            throw new FileNotFoundException(@"找不到带有 route-manager\mappings.json 的采集 CD 管理脚本：" + scripts);
        }

        internal static IReadOnlyList<CollectorOption> ListOptions(string targetRoot, CancellationToken cancellationToken)
        {
            string scripts = ResolveScriptsDirectory(targetRoot);
            if (!Directory.Exists(scripts)) return [];
            return FindCandidates(scripts, cancellationToken).Select(candidate =>
            {
                string name = Path.GetRelativePath(scripts, candidate._scriptDirectory);
                string? version = ReadVersion(candidate._scriptDirectory);
                if (!string.IsNullOrEmpty(version)) name += " · " + version;
                return new CollectorOption(OptionId(scripts, candidate, version), name);
            }).OrderBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        private static string OptionId(string scripts, CollectCdRouteSync candidate, string? version)
            => Path.GetRelativePath(scripts, candidate.ToolPath) + "\n" + (version ?? "");

        private static string ResolveScriptsDirectory(string targetRoot)
        {
            var folder = new DirectoryInfo(Path.GetFullPath(targetRoot.Trim().Trim('"')));
            DirectoryInfo? user = null;
            for (DirectoryInfo? current = folder; current != null; current = current.Parent)
            {
                if (current.Name.Equals("AutoPathing", StringComparison.OrdinalIgnoreCase)
                    && current.Parent is { } parent
                    && parent.Name.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    user = parent;
                    break;
                }
            }

            if (user == null)
                throw new InvalidOperationException(@"无法从路线目标定位 BGI。请选择 BGI 的 User\AutoPathing 或其下的路线目录。");

            return Path.Combine(user.FullName, "JsScript");
        }

        private static IEnumerable<CollectCdRouteSync> FindCandidates(string scripts, CancellationToken cancellationToken)
        {
            if (!Directory.Exists(scripts)) yield break;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            foreach (string tool in Directory.EnumerateFiles(scripts, ToolName, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = new DirectoryInfo(Path.GetDirectoryName(tool)!);
                for (var current = directory; current != null && !current.FullName.Equals(scripts, StringComparison.OrdinalIgnoreCase);
                    current = current.Parent)
                {
                    if (!HasRouteMappings(current.FullName)) continue;
                    yield return new CollectCdRouteSync(current.FullName, tool);
                    break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private static string? ReadVersion(string script)
        {
            var manifest = new FileInfo(Path.Combine(script, "manifest.json"));
            if (!manifest.Exists || manifest.Length is <= 0 or > 65536 ||
                (manifest.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(manifest.FullName));
                return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("version", out var version)
                    && version.ValueKind == JsonValueKind.String && version.GetString() is { Length: > 0 and <= 40 } text ? text : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        private static bool HasRouteMappings(string script)
            => File.Exists(Path.Combine(script, "route-manager", "mappings.json"));

        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo
            {
                FileName = ToolPath,
                WorkingDirectory = Path.GetDirectoryName(ToolPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--sync-all");
            startInfo.ArgumentList.Add(_scriptDirectory);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动采集 CD 管理路线工具。");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            // The tool can clear a group before rebuilding it. Let a running rebuild finish.
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string reason = error.Result.Trim();
                if (reason.Length == 0) reason = output.Result.Trim();
                throw new InvalidOperationException("路线工具退出码：" + process.ExitCode
                    + (reason.Length > 0 ? "。 " + reason : "。"));
            }
        }
    }
}
