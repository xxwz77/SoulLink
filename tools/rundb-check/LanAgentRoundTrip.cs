using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;

internal static class LanAgentRoundTrip
{
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    private static void Check(bool value, string detail)
    {
        if (!value) throw new InvalidOperationException(detail);
        Console.WriteLine("OK " + detail);
    }

    private static async Task WaitAsync(Func<bool> done, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!done()) await Task.Delay(100, timeout.Token);
        Check(true, description);
    }

    // Uses the production agent EXE in a fresh directory; the only permitted action target is a disposable test process.
    internal static async Task<int> RunAsync(string agentFile)
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-LanFixture-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        using var identity = WindowsIdentity.GetCurrent();
        string id = Guid.NewGuid().ToString("N");
        string target = Path.Combine(AppContext.BaseDirectory, "LanFixture-" + Guid.NewGuid().ToString("N") + ".exe");
        string agent = Path.Combine(root.FullName, "SoulLink.Agent.exe");
        string agentState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoulLink", "LanAgent", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32]);
        var account = new Account { Id = id, UserName = identity.Name };
        var cfg = App.Config;
        cfg.Accounts.Add(account);
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        string logs = Directory.CreateDirectory(Path.Combine(root.FullName, "log")).FullName;
        string log = Path.Combine(logs, "better-genshin-impact" + DateTime.Today.ToString("yyyyMMdd") + ".log");
        string pairing = Path.Combine(root.FullName, LanAgentHost.PairingFile);
        const string sample = "[12:00:01.123] [INF] 配置组 \"局域网测试\" 加载完成，共1个脚本，开始执行";
        File.WriteAllText(log, sample + "\r\n", new UTF8Encoding(false));
        File.Copy(agentFile, agent);
        File.Copy(Environment.ProcessPath!, target);
        Process? worker = null;
        try
        {
            LanAgentHost.ExportPairing(account, "127.0.0.1", port, logs, [target], pairing);
            // A restart must preserve the listener identity and account credential.
            LanAgentHost.Stop();
            string original = File.ReadAllText(pairing);
            var profile = JsonNode.Parse(original)!;
            string token = profile["token"]!.GetValue<string>();
            string wrongToken = (token[0] == 'A' ? 'B' : 'A') + token[1..];
            string[] stages = ["配对文件与 Windows 用户", "TCP 端口", "TLS 证书", "账号配对", "BGI 日志目录", "快捷动作程序"];

            async Task ProbeAsync(string scenario, bool success, params string[] states)
            {
                using var p = Process.Start(new ProcessStartInfo(agent, "--lan-check --quiet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = root.FullName,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }) ?? throw new InvalidOperationException("无法启动诊断夹具中的代理。");
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                string report = await stdout;
                Check((p.ExitCode == 0) == success, scenario + "返回预期退出码");
                Check(string.IsNullOrWhiteSpace(await stderr), scenario + "只向标准输出写报告");
                string[] rows = report.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => line.StartsWith('[')).ToArray();
                Check(rows.Length == stages.Length, scenario + "报告包含六个检查阶段");
                for (int index = 0; index < stages.Length; index++)
                {
                    string expected = $"[{states[index]}] {stages[index]}";
                    Check(rows[index].StartsWith(expected, StringComparison.Ordinal), scenario + "报告" + expected);
                }
                string normalizedReport = report.Replace(@"\\", "\\").Replace('/', '\\');
                Check(!new[] { token, wrongToken, id }.Any(value => report.Contains(value, StringComparison.OrdinalIgnoreCase)) &&
                    !new[] { root.FullName, target, agentState }.Any(path =>
                        normalizedReport.Contains(path, StringComparison.OrdinalIgnoreCase)),
                    scenario + "报告不暴露凭据、账号 ID 或本地完整路径");
                Check(!LanAgentHost.Online(id) && LanAgentLogs.Snapshot(id).Files.Count == 0 && !Directory.Exists(agentState),
                    scenario + "未启动命令轮询、上传日志或写入代理状态");
            }

            void ChangePairing(string key, string value)
            {
                var modified = profile.DeepClone();
                modified[key] = value;
                File.WriteAllText(pairing, modified.ToJsonString());
            }

            File.Delete(pairing);
            await ProbeAsync("缺少配对文件时", false, "失败", "跳过", "跳过", "跳过", "跳过", "跳过");
            File.WriteAllText(pairing, original);
            await ProbeAsync("TCP 端口拒绝时", false, "通过", "失败", "跳过", "跳过", "通过", "通过");
            LanAgentHost.StartConfigured();
            string pin = profile["certificateSha256"]!.GetValue<string>();
            ChangePairing("certificateSha256", (pin[0] == '0' ? '1' : '0') + pin[1..]);
            await ProbeAsync("证书指纹错误时", false, "通过", "通过", "失败", "跳过", "通过", "通过");
            ChangePairing("token", wrongToken);
            await ProbeAsync("账号凭据错误时", false, "通过", "通过", "通过", "失败", "通过", "通过");
            Check(string.IsNullOrEmpty(LanAgentHost.CheckTime(id)), "未通过的诊断不登记配对检查");
            ChangePairing("bgiLogDirectory", Path.Combine(root.FullName, "missing-log"));
            await ProbeAsync("本地日志目录不存在时", true, "通过", "通过", "通过", "通过", "提醒", "通过");
            File.WriteAllText(pairing, original);
            await ProbeAsync("配置完整时", true, "通过", "通过", "通过", "通过", "通过", "通过");
            Check(!string.IsNullOrEmpty(LanAgentHost.CheckTime(id)), "A 收到已认证的配对检查");

            var start = new ProcessStartInfo(agent) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root.FullName };
            start.Environment["SOULLINK_LAN_TEST_HELPER"] = "1";
            worker = Process.Start(start)!;
            await WaitAsync(() => LanAgentHost.Online(id), "双击代理后，A 收到已配对账号的轮询");
            bool HasLog()
            {
                byte[] expected = File.ReadAllBytes(log);
                foreach (var file in LanAgentLogs.Snapshot(id).Files.Where(f => f.Length == expected.Length))
                {
                    using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    byte[] actual = new byte[expected.Length];
                    stream.ReadExactly(actual);
                    if (actual.AsSpan().SequenceEqual(expected)) return true;
                }
                return false;
            }
            await WaitAsync(HasLog, "B 原始日志完整到达 A");
            File.AppendAllText(log, "[12:00:02.000] [INF] 配置组 \"局域网测试\" 执行结束\r\n", new UTF8Encoding(false));
            await WaitAsync(HasLog, "追加日志无缺失、重复");
            await WaitAsync(() =>
            {
                BgiLogCenter.Tick([account]);
                RunRecordStore.FlushAsync().GetAwaiter().GetResult();
                return RunRecordStore.QueryRunsAsync(LanAgentLogs.RecordAccount(id), 7).GetAwaiter().GetResult()
                    .Any(run => run.GroupName == "局域网测试" && run.EndAtMs.HasValue);
            }, "A 的数据中心能查询 B 的完整运行记录");
            Task<ExecResult> Action(ActionKind kind, string path) => ActionService.ExecuteAsync(
                new ActionItem { AccountId = id, ExePath = path, Kind = kind, StopBgiFirst = false }, cfg);
            foreach (var kind in new[] { ActionKind.Launch, ActionKind.Restart, ActionKind.Close })
            {
                var result = await Action(kind, target);
                Check(result.Ok, kind + " 收到目标进程回执：" + result.Message);
            }
            foreach (var mode in new[] { AgentDeliveryMode.WindowsService, AgentDeliveryMode.SystemTask })
            {
                cfg.Settings.UseBrokerChannel = mode == AgentDeliveryMode.WindowsService;
                ManualAgentMode.NotifyLocalDeliveryChanged();
                Check(LanAgentHost.Online(id) && !worker.HasExited, $"{mode} 不重启已认证的局域网代理");
                Check((await Action(ActionKind.Launch, target)).Ok && (await Action(ActionKind.Close, target)).Ok,
                    $"{mode} 与真实 TLS 命令及回执共存");
            }
            Check(!(await Action(ActionKind.Launch, target + ".unknown.exe")).Ok, "B 拒绝未列入允许列表的程序");
            LanAgentHost.Unpair(account);
            Check(LanAgentHost.IsPaired(id) && !(await Action(ActionKind.Launch, target)).Ok, "解除配对后不会回落到 A 的同名会话");
            return 0;
        }
        finally
        {
            if (File.Exists(pairing)) File.Delete(pairing);
            LanAgentHost.Stop();
            BgiLogCenter.Clear();
            await RunRecordStore.ShutdownAsync();
            IngestCursorStore.ShutdownForTest();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (worker != null)
            {
                if (!worker.HasExited)
                    try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)); } catch (TimeoutException) { }
                if (!worker.HasExited && OpenProcessToken(worker.Handle, 8, out var handle))
                {
                    using (handle)
                    using (var owner = new WindowsIdentity(handle.DangerousGetHandle()))
                        if (owner.User == identity.User && worker.MainModule?.FileName == agent) worker.Kill();
                }
                if (!worker.HasExited) await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                worker.Dispose();
            }
            if (File.Exists(target)) File.Delete(target);
            if (Directory.Exists(agentState)) Directory.Delete(agentState, true);
            if (root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                root.Name.StartsWith("SoulLink-LanFixture-", StringComparison.Ordinal))
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { root.Delete(true); break; }
                    catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                    { await Task.Delay(150); }
                }
            }
        }
    }
}
