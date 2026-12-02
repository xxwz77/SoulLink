using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.TaskEdit
{
    /// <summary>
    /// SoulLink.TaskEdit 入口（设计文档 §11.4 候选 B / §17.1）。
    ///
    /// ── 启动参数（由主程序传入，用户不需要手敲）──────────────────────
    ///   --port &lt;对外端口&gt;        默认取 config.json 的 settings.webPort
    ///   --internal-port &lt;内部端口&gt; 主程序回环监听端口（反代目标）
    ///   --parent-pid &lt;PID&gt;     手动恢复网页时，跟随正在运行的主程序退出
    ///   --no-firewall              不调 netsh（测试/无权限环境）
    ///   --check                    只校验配置与端口可用性，不常驻（给主程序探活用）
    ///
    /// ── 内部端点口的传递方式（本任务的选型说明）────────────────────────
    ///   选 **命令行参数为主 + config.json 的 webInternalPort 为兜底**：
    ///   ① 主程序启动本服务时把内部端口作为参数传进来，是一次性的、随进程生命周期
    ///      自然失效的值，**不需要跨重启持久化**，也不会在磁盘上留任何东西；
    ///   ② 参数没传（用户手动双击 exe）时，读 config.json 的 webInternalPort；
    ///   ③ 两者都没有 → 仍然正常启动监听，只是反代返回「主程序未运行」页，
    ///      并在控制台明确提示。**不猜端口**（猜错会转发到别人的服务上）。
    ///   对比其它方案：临时文件容易被残留的旧文件误导；注册表要写权限；
    ///   动态探测端口号更不可靠（同机可能有多个 SoulLink 实例）。
    /// </summary>
    public static class Program
    {
        // DEV and stable ship a helper with the same filename. Scope its lock to its installation.
        private static string MutexName
        {
            get
            {
                string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SoulLink.Services.AppIdentity.ExeDir))
                    .ToUpperInvariant();
                string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
                return @"Local\SoulLink.TaskEdit.v2." + scope;
            }
        }

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            var opts = ParseArgs(args);

            if (opts.Check)
            {
                var probe = ServiceConfig.Load(opts.InternalPort > 0 ? opts.InternalPort : 0);
                int port = opts.Port > 0 ? opts.Port : probe.WebPort;
                Console.WriteLine("[TaskEdit] config=" + probe.ConfigPath);
                Console.WriteLine("[TaskEdit] webPort=" + port + "  internalPort=" + probe.InternalPort);
                foreach (string w in probe.Warnings) Console.WriteLine("[TaskEdit] 警告：" + w);
                if (!probe.MayListen(port)) { Console.WriteLine("[TaskEdit] 网页访问未开启，或缺少有效端口及访问口令。"); return 3; }
                bool free = IsPortFree(port);
                Console.WriteLine("[TaskEdit] 端口 " + port + (free ? " 可用" : " 已被占用"));
                return free ? 0 : 4;
            }

            Mutex mutex = null;
            try
            {
                mutex = new Mutex(true, MutexName, out bool created);
                if (!created)
                {
                    // ★ 单实例：两个进程抢同一端口只会有一个静默失效（Windows 端口独占），
                    //   必须**明确告诉用户**而不是假装启动成功。
                    Console.Error.WriteLine("[TaskEdit] 已经有一个 SoulLink.TaskEdit 实例在运行，本进程退出。");
                    Console.Error.WriteLine("           如需重启，请先关闭现有实例（或退出主程序后再试）。");
                    return 5;
                }

                string? managed = Environment.GetEnvironmentVariable(ManagedWebAuthentication.EnvironmentName);
                var authentication = managed == null ? null : ManagedWebAuthentication.Decode(managed);
                if (authentication != null)
                    Environment.SetEnvironmentVariable(ManagedWebAuthentication.EnvironmentName, null);
                var config = ServiceConfig.Load(opts.InternalPort, authentication);
                if (opts.Port > 0) configOverridePort(config, opts.Port);

                Console.WriteLine("[TaskEdit] 配置：" + config.ConfigPath);
                foreach (string w in config.Warnings) Console.WriteLine("[TaskEdit] 警告：" + w);

                if (opts.RelayOnly && (authentication == null || opts.ParentPid <= 0 || opts.Port == opts.InternalPort ||
                    !WebAccessPolicy.IsValidPort(opts.Port) || !WebAccessPolicy.IsValidPort(opts.InternalPort) ||
                    !Guid.TryParseExact(authentication.Token, "N", out _)))
                {
                    Console.Error.WriteLine("[TaskEdit] 中转回环模式需要主程序管理和有效端口。");
                    return 3;
                }
                if (!opts.RelayOnly && !config.MayListen(config.WebPort, authentication != null))
                {
                    Console.WriteLine("[TaskEdit] 网页访问未开启，或缺少有效端口及访问口令。");
                    return 3;
                }

                var auth = new AuthGate(config.WebPassword, config.WebAuthToken, out _, authentication != null);

                using var quit = new ManualResetEventSlim(false);
                using var parent = opts.ParentPid > 0 ? Process.GetProcessById(opts.ParentPid) : null;
                if (parent != null)
                {
                    if (parent.HasExited) return 0;
                    parent.Exited += (_, _) => quit.Set();
                    parent.EnableRaisingEvents = true;
                }

                var server = new TaskEditServer(config, auth, authentication != null, relayOnly: opts.RelayOnly)
                    { ConfigureFirewall = !opts.NoFirewall && !opts.RelayOnly };
                if (!server.Start()) return 6;
                if (authentication != null)
                {
                    Console.WriteLine(ManagedWebAuthentication.ReadySignal);
                    _ = Task.Run(() => ReadAuthenticationUpdates(server, quit, opts.RelayOnly));
                }

                // ── 优雅退出：Ctrl+C / Ctrl+Break / 进程关闭 ──
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;    // 阻止默认的强制终止，走我们自己的清理
                    Console.WriteLine("[TaskEdit] 收到 Ctrl+C，正在停止…");
                    quit.Set();
                };
                AppDomain.CurrentDomain.ProcessExit += (_, __) => { try { server.Stop(); } catch { } };

                Console.WriteLine("[TaskEdit] 就绪。按 Ctrl+C 退出。");
                quit.Wait();
                server.Stop();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[TaskEdit] 致命错误：" + ex.GetType().Name + " " + ex.Message);
                try
                {
                    File.WriteAllText(
                        Path.Combine(Path.GetTempPath(), "soullink-taskedit-crash.log"),
                        ex.ToString(), new UTF8Encoding(false));
                }
                catch { }
                return 1;
            }
            finally
            {
                try { mutex?.ReleaseMutex(); } catch { }
                try { mutex?.Dispose(); } catch { }
            }
        }

        private static async Task ReadAuthenticationUpdates(TaskEditServer server, ManualResetEventSlim quit, bool relayOnly)
        {
            try
            {
                while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    var settings = ManagedWebAuthentication.Decode(line);
                    if (relayOnly ? !Guid.TryParseExact(settings.Token, "N", out _) : string.IsNullOrWhiteSpace(settings.Password))
                        return;
                    server.ApplyAuthentication(settings);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Text.Json.JsonException)
            {
                Console.Error.WriteLine("[TaskEdit] 网页鉴权配置同步中断，停止对外监听。");
            }
            finally
            {
                try { quit.Set(); } catch (ObjectDisposedException) { }
            }
        }

        internal sealed class Options
        {
            internal int Port;
            internal int InternalPort;
            internal int ParentPid;
            internal bool NoFirewall;
            internal bool RelayOnly;
            internal bool Check;
        }

        private static Options ParseArgs(string[] args)
        {
            var o = new Options();
            if (args == null) return o;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? "";
                string next = i + 1 < args.Length ? args[i + 1] : "";
                if (a.Equals("--port", StringComparison.OrdinalIgnoreCase) && int.TryParse(next, out int p))
                { o.Port = p; i++; }
                else if (a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(a.Substring(7), out int p2)) o.Port = p2;
                else if (a.Equals("--internal-port", StringComparison.OrdinalIgnoreCase) && int.TryParse(next, out int ip))
                { o.InternalPort = ip; i++; }
                else if (a.StartsWith("--internal-port=", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(a.Substring(16), out int ip2)) o.InternalPort = ip2;
                else if (a.Equals("--parent-pid", StringComparison.OrdinalIgnoreCase) && int.TryParse(next, out int parentPid))
                { o.ParentPid = parentPid; i++; }
                else if (a.Equals("--no-firewall", StringComparison.OrdinalIgnoreCase)) o.NoFirewall = true;
                else if (a.Equals("--relay-only", StringComparison.OrdinalIgnoreCase)) o.RelayOnly = true;
                else if (a.Equals("--check", StringComparison.OrdinalIgnoreCase)) o.Check = true;
            }
            return o;
        }

        /// <summary>命令行显式端口覆盖配置（仅当参数给了才覆盖）。</summary>
        private static void configOverridePort(ServiceConfig config, int port)
        {
            try
            {
                var prop = typeof(ServiceConfig).GetProperty("WebPort",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public);
                prop?.SetValue(config, port);
            }
            catch { }
        }

        /// <summary>端口是否空闲（只测能否绑回环；真正绑定在 Start 里做）。</summary>
        private static bool IsPortFree(int port)
        {
            try
            {
                var l = new System.Net.HttpListener();
                l.Prefixes.Add("http://+:" + port + "/");
                l.Start();
                l.Stop();
                l.Close();
                return true;
            }
            catch { return false; }
        }
    }
}
