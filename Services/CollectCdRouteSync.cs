using System;
using System.Diagnostics;
using System.IO;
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

        private CollectCdRouteSync(string scriptDirectory, string toolPath)
        {
            _scriptDirectory = scriptDirectory;
            ToolPath = toolPath;
        }

        internal static CollectCdRouteSync Resolve(string targetRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            string scripts = Path.Combine(user.FullName, "JsScript");
            if (!Directory.Exists(scripts))
                throw new DirectoryNotFoundException("找不到此 BetterGI 的 JS 脚本目录：" + scripts);

            string legacyScript = Path.Combine(scripts, ScriptName);
            string legacyTool = Path.Combine(legacyScript, "pathing", ToolName);
            if (File.Exists(legacyTool) && HasRouteMappings(legacyScript))
                return new CollectCdRouteSync(legacyScript, legacyTool);

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            CollectCdRouteSync? match = null;
            string? unmappedTool = null;
            foreach (string tool in Directory.EnumerateFiles(scripts, ToolName, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = new DirectoryInfo(Path.GetDirectoryName(tool)!);
                for (var current = directory; current != null && !current.FullName.Equals(scripts, StringComparison.OrdinalIgnoreCase);
                    current = current.Parent)
                {
                    if (!HasRouteMappings(current.FullName)) continue;
                    if (match != null)
                        throw new InvalidOperationException("找到多个已有路线映射的采集 CD 管理路线工具，请确认要保留的工具：" +
                            Environment.NewLine + match.ToolPath + Environment.NewLine + tool);
                    match = new CollectCdRouteSync(current.FullName, tool);
                    break;
                }
                unmappedTool ??= tool;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (match != null) return match;

            if (unmappedTool != null)
                throw new FileNotFoundException(@"找到了采集 CD 管理路线工具，但其所属脚本尚未保存 route-manager\mappings.json：" + unmappedTool);
            throw new FileNotFoundException("在此 BetterGI 的 JS 脚本目录下找不到 " + ToolName + "：" + scripts);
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
