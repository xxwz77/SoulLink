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
        private readonly string _toolPath;

        private CollectCdRouteSync(string scriptDirectory, string toolPath)
        {
            _scriptDirectory = scriptDirectory;
            _toolPath = toolPath;
        }

        internal static CollectCdRouteSync Resolve(string targetRoot)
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

            string script = Path.Combine(user.FullName, "JsScript", ScriptName);
            string tool = Path.Combine(script, "pathing", ToolName);
            if (!File.Exists(tool))
                throw new FileNotFoundException("找不到采集 CD 管理路线工具：" + tool);
            if (!File.Exists(Path.Combine(script, "route-manager", "mappings.json")))
                throw new FileNotFoundException("采集 CD 管理尚未保存路线映射：" + script);

            return new CollectCdRouteSync(script, tool);
        }

        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo
            {
                FileName = _toolPath,
                WorkingDirectory = Path.GetDirectoryName(_toolPath)!,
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
