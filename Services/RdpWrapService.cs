using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace SoulLink.Services
{
    /// <summary>RDP Wrapper（TermWrap）当前状态。</summary>
    public sealed class RdpWrapStatus
    {
        /// <summary>配置里记录的目录。</summary>
        public string WrapDir = "";
        /// <summary>该目录下 TermWrap.dll 是否存在。</summary>
        public bool DllExists;
        /// <summary>TermService 的 ServiceDll 当前值。</summary>
        public string CurrentServiceDll = "";
        /// <summary>当前 ServiceDll 是否指向本目录的 TermWrap.dll。</summary>
        public bool Installed;
        /// <summary>TermService 是否在运行。</summary>
        public bool ServiceRunning;
        /// <summary>TermWrap.dll 是否已加载进 svchost（真正生效的标志）。</summary>
        public bool DllLoaded;

        public string Summary
        {
            get
            {
                if (!DllExists) return Installed ? "安装文件缺失，可重新安装" : "待安装：安装时自动部署文件";
                if (!Installed) return "未安装：TermService 未指向本目录";
                if (!ServiceRunning) return "已配置，但服务未运行";
                if (!DllLoaded) return "已配置，但 DLL 尚未加载（需重启服务）";
                return "已安装并生效";
            }
        }
    }

    /// <summary>
    /// RDP Wrapper / TermWrap 管理。
    ///
    /// ★ 为什么动态生成而不是内置 .reg 文件（用户明确要求）：
    ///   现成的 reg 把 "C:\Program Files\RDP Wrap\" 写死在 hex(2) 里，
    ///   换台机器或换个安装位置就失效。这里改成按目录现算路径再写注册表。
    ///
    /// ★ 为什么必须重启服务：
    ///   ServiceDll 只在服务启动时读取。ServiceDllUnloadOnStop=1 意味着停止服务会卸载 DLL，
    ///   所以 Restart-Service TermService 就能让新路径生效，**不需要重启整台电脑**。
    ///   代价是所有 RDP 会话会断开重连 —— 使用该功能时应确保没有正在挂机的会话。
    /// </summary>
    public static class RdpWrapService
    {
        private const string TermServiceParams =
            @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";

        private const string DefaultServiceDll = @"%SystemRoot%\System32\termsrv.dll";

        /// <summary>默认安装目录。</summary>
        public static string DefaultWrapDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RDP Wrap");

        /// <summary>内嵌资源名 → 释放到目标目录时的文件名。</summary>
        private static readonly (string Resource, string FileName)[] EmbeddedFiles =
        {
            ("SoulLink.Assets.RdpWrap.TermWrap.dll",  "TermWrap.dll"),
            ("SoulLink.Assets.RdpWrap.Zydis.dll",     "Zydis.dll"),
            ("SoulLink.Assets.RdpWrap.UmWrap.dll",    "UmWrap.dll"),
            ("SoulLink.Assets.RdpWrap.EndpWrap.dll",  "EndpWrap.dll"),
        };

        /// <summary>
        /// 把内嵌的 TermWrap 相关 DLL 释放到目标目录（已存在且内容相同则跳过）。
        ///
        /// ★ 为什么要内嵌而不是让用户自己放：
        ///   用户原话「新机器是不是应该也携带这个文件夹里的全部文件」
        ///   「越简单越好，我每次都要去找文件，然后还得重启」。
        ///
        /// ★ 为什么用"内容比对"而不是"存在即跳过"：
        ///   以后升级 TermWrap 时，旧文件留在目标目录会导致新版本不生效。
        ///   有了比对，内容不同就覆盖。
        ///
        /// 返回 (成功的文件数, 说明)。
        /// </summary>
        internal static (bool complete, int copied, string message) DeployEmbeddedFiles(string targetDir)
        {
            if (string.IsNullOrWhiteSpace(targetDir))
                return (false, 0, "未指定目标目录");

            var asm = typeof(RdpWrapService).Assembly;
            var names = new HashSet<string>(asm.GetManifestResourceNames(), StringComparer.Ordinal);

            int copied = 0;
            int skipped = 0;
            var problems = new List<string>();

            try
            {
                Directory.CreateDirectory(targetDir);
            }
            catch (Exception ex)
            {
                return (false, 0, "无法创建目录 " + targetDir + "：" + ex.Message);
            }

            foreach (var (resource, fileName) in EmbeddedFiles)
            {
                try
                {
                    if (!names.Contains(resource))
                    {
                        problems.Add(fileName + "（未内嵌）");
                        continue;
                    }

                    using var stream = asm.GetManifestResourceStream(resource);
                    if (stream == null) { problems.Add(fileName + "（读取失败）"); continue; }

                    byte[] data;
                    using (var ms = new MemoryStream())
                    {
                        stream.CopyTo(ms);
                        data = ms.ToArray();
                    }

                    string dest = Path.Combine(targetDir, fileName);

                    // 已存在且字节完全相同 → 跳过（不触碰正在被 svchost 加载的 dll）
                    if (File.Exists(dest))
                    {
                        try
                        {
                            var old = File.ReadAllBytes(dest);
                            if (old.Length == data.Length && SameBytes(old, data)) { skipped++; continue; }
                        }
                        catch { }
                    }

                    string tmp = Path.Combine(targetDir, Path.GetRandomFileName());
                    try
                    {
                        using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            output.Write(data);
                        File.Move(tmp, dest, overwrite: true);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }

                    copied++;
                }
                catch (Exception ex)
                {
                    problems.Add(fileName + "（" + ex.Message + "）");
                }
            }

            string msg = copied > 0
                ? "已释放 " + copied + " 个文件到 " + targetDir
                : (skipped > 0 ? "文件已是最新，无需释放" : "没有可释放的文件");

            if (problems.Count > 0)
                msg += "；未完成：" + string.Join("、", problems);

            return (problems.Count == 0, copied, msg);
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        internal static string? ConfiguredWrapDir()
        {
            using var key = Registry.LocalMachine.OpenSubKey(TermServiceParams);
            var dll = key?.GetValue("ServiceDll") as string;
            return !string.IsNullOrEmpty(dll) && Path.IsPathFullyQualified(dll)
                && string.Equals(Path.GetFileName(dll), "TermWrap.dll", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(dll) : null;
        }

        /// <summary>
        /// 统计当前活动的远程会话数（用于提示"重启会断开这些会话"）。
        /// ★ 只读 query user，不做任何连接/断开操作。
        /// </summary>
        public static int CountActiveRdpSessions()
        {
            try
            {
                var psi = new ProcessStartInfo("query.exe", "user")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null) return 0;

                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);

                int n = 0;
                foreach (var line in o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    // RDP 会话名形如 rdp-tcp#0；console 不算
                    if (line.IndexOf("rdp-tcp", StringComparison.OrdinalIgnoreCase) >= 0) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>读取当前状态。</summary>
        public static RdpWrapStatus GetStatus(string wrapDir)
        {
            var st = new RdpWrapStatus { WrapDir = wrapDir ?? "" };

            try
            {
                st.DllExists = !string.IsNullOrWhiteSpace(wrapDir)
                               && File.Exists(Path.Combine(wrapDir, "TermWrap.dll"));
            }
            catch { st.DllExists = false; }

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(TermServiceParams);
                st.CurrentServiceDll = key?.GetValue("ServiceDll") as string ?? "";
            }
            catch { }

            try
            {
                string expected = Path.Combine(wrapDir, "TermWrap.dll");
                st.Installed = !string.IsNullOrWhiteSpace(st.CurrentServiceDll)
                               && string.Equals(Path.GetFullPath(st.CurrentServiceDll),
                                                Path.GetFullPath(expected),
                                                StringComparison.OrdinalIgnoreCase);
            }
            catch { st.Installed = false; }

            st.ServiceRunning = IsServiceRunning("TermService");
            st.DllLoaded = st.Installed && st.ServiceRunning && IsWrapDllLoaded(st.CurrentServiceDll);
            return st;
        }

        /// <summary>
        /// 写入注册表，把 TermService 指向指定目录的 TermWrap.dll。
        /// 只写 CurrentControlSet（它是 ControlSet00x 的别名），
        /// 不再像原始 .reg 那样两份都写 —— 两份写反而容易在 ControlSet 切换后不一致。
        /// </summary>
        public static async Task<(bool ok, string message)> InstallAsync(string wrapDir, bool autoRestart)
        {
            if (!LocalUserService.IsElevated()) return (false, "需要管理员权限");
            if (string.IsNullOrWhiteSpace(wrapDir)) return (false, "未指定 RDP Wrap 目录");

            // ★ 先把内嵌的运行时文件释放过去（新机器上目录可能根本不存在）。
            //   这样用户不需要自己找文件，也不依赖任何 .reg。
            var (complete, copied, deployMsg) = DeployEmbeddedFiles(wrapDir);
            if (!complete) return (false, "安装文件部署失败：" + deployMsg);

            string dll = Path.Combine(wrapDir, "TermWrap.dll");
            if (!File.Exists(dll))
                return (false, "目录里没有 TermWrap.dll，且内嵌释放失败：" + deployMsg);

            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(TermServiceParams, writable: true);
                if (key == null) return (false, "无法打开注册表项（权限不足）");

                // ★ 必须先备份当前真实值，再覆盖；否则"恢复"只能靠猜系统默认路径
                EnsureBackup(key);

                key.SetValue("ServiceDll", dll, RegistryValueKind.ExpandString);
                key.SetValue("ServiceDllUnloadOnStop", 1, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                return (false, "写注册表失败：" + ex.Message);
            }

            // ★★ 同时写实际的 ControlSet00x，和官方 0-Install_termwrap_merged.reg 一致。★★
            //
            //   为什么不能只写 CurrentControlSet：
            //   CurrentControlSet 是别名，由 HKLMSYSTEMSelectCurrent 决定指向哪个
            //   ControlSet00x。系统更新或异常恢复后这个指向**会变**（例如 001 → 002），
            //   那时只写别名的配置会跟着丢失，表现就是"更新系统后多用户失效、要重新导 reg"。
            //   官方 reg 两个都写，正是为了扛住这种切换。
            string controlSetNote = "";
            try
            {
                int current = ReadCurrentControlSetIndex();
                if (current > 0)
                {
                    string realPath = @"SYSTEM\ControlSet" + current.ToString("000")
                                      + @"\Services\TermService\Parameters";
                    using var real = Registry.LocalMachine.CreateSubKey(realPath, writable: true);
                    if (real != null)
                    {
                        real.SetValue("ServiceDll", dll, RegistryValueKind.ExpandString);
                        real.SetValue("ServiceDllUnloadOnStop", 1, RegistryValueKind.DWord);
                        controlSetNote = "，并写入 ControlSet" + current.ToString("000");
                    }
                }
            }
            catch (Exception ex)
            {
                // 写实际 ControlSet 失败不算致命：CurrentControlSet 那份已经生效
                controlSetNote = "（注意：写入实际 ControlSet 失败 " + ex.Message + "）";
            }

            if (!autoRestart)
                return (true, "已写入注册表。需要重启 TermService 才能生效。");

            var (ok, msg) = await RestartTermServiceAsync();
            string deployNote = copied > 0 ? "（已释放 " + copied + " 个文件）" : "";

            if (!ok) return (false, "配置已写入，重启远程桌面服务失败：" + msg);

            // ★★ 重启返回成功 ≠ DLL 真的加载了。★★
            //
            //   用户实测截图：状态栏显示「已配置，但 DLL 尚未加载（需重启服务）」，
            //   而操作日志却写「已生效」—— 两者矛盾，日志在撒谎。
            //
            //   原因：sc start 成功只代表服务进程起来了，
            //   不代表它加载的是我们指过去的那份 TermWrap.dll
            //   （可能加载失败、被 WOW64 重定向、或被 svchost 复用了旧模块）。
            //
            //   这里必须**实测 DLL 是否已加载进 svchost** 才算成功。
            bool loaded = await WaitForWrapDllLoadedAsync(dll, 15000);

            return loaded
                ? (true, "已安装并重启服务" + controlSetNote + deployNote + "，TermWrap 已加载生效")
                : (false, "服务已重启，但未确认远程桌面服务加载了 " + dll + "。请查看 Windows 系统事件日志中的服务错误。");
        }

        /// <summary>读取 HKLM\SYSTEM\Select\Current，得到实际生效的 ControlSet 编号。</summary>
        private static int ReadCurrentControlSetIndex()
        {
            try
            {
                using var sel = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Select");
                object? v = sel?.GetValue("Current");
                return v is int i ? i : 0;
            }
            catch { return 0; }
        }

        // ── 备份 / 恢复 ───────────────────────────────────────────────

        private const string BackupValueName = "SoulLink_Backup_ServiceDll";
        private const string BackupUnloadName = "SoulLink_Backup_ServiceDllUnloadOnStop";

        /// <summary>是否已经记录过原始值。</summary>
        public static bool HasBackup()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(TermServiceParams);
                return key?.GetValue(BackupValueName) is string;
            }
            catch { return false; }
        }

        /// <summary>读取备份的原始 ServiceDll。</summary>
        public static string? BackedUpServiceDll()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(TermServiceParams);
                return key?.GetValue(BackupValueName) as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// 首次安装前把**当前真实的 ServiceDll** 存进备份值。
        /// ★ 只备份一次：重复安装（比如换目录再装）不能把"已改成 TermWrap"的值当成原始值。
        /// ★ 直接写注册表备份值，而不是另存文件：注册表项本身就是"原位"，
        ///   即使应用被卸载、配置丢失，恢复路径仍然能读到原始值。
        /// </summary>
        private static void EnsureBackup(RegistryKey key)
        {
            if (key.GetValue(BackupValueName) is string) return;
            var original = key.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                as string ?? DefaultServiceDll;
            int unload = key.GetValue("ServiceDllUnloadOnStop") is int value ? value : 1;
            key.SetValue(BackupUnloadName, unload, RegistryValueKind.DWord);
            key.SetValue(BackupValueName, original, RegistryValueKind.String);
        }

        /// <summary>恢复到**安装前记录的原始值**（没有备份时退回系统默认 termsrv.dll）。</summary>
        public static async Task<(bool ok, string message)> RestoreAsync(bool autoRestart)
        {
            if (!LocalUserService.IsElevated()) return (false, "需要管理员权限");

            string target;
            int unload = 1;
            bool fromBackup = false;
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(TermServiceParams, writable: true);
                if (key == null) return (false, "无法打开注册表项（权限不足）");

                if (key.GetValue(BackupValueName) is string bak && !string.IsNullOrWhiteSpace(bak))
                {
                    target = bak;
                    if (key.GetValue(BackupUnloadName) is int u) unload = u;
                    fromBackup = true;
                }
                else
                {
                    // 从未安装过就没有备份，退回系统默认
                    target = DefaultServiceDll;
                }

                key.SetValue("ServiceDll", target, RegistryValueKind.ExpandString);
                key.SetValue("ServiceDllUnloadOnStop", unload, RegistryValueKind.DWord);
            }
            catch (Exception ex) { return (false, "写注册表失败：" + ex.Message); }

            string how = fromBackup ? "已恢复安装前的原始配置" : "没有备份记录，已恢复为系统默认 termsrv.dll";
            if (!autoRestart) return (true, how + "。重启 TermService 后生效。");

            var (ok, msg) = await RestartTermServiceAsync();
            return ok ? (true, how + "，并已重启服务")
                      : (false, how + "，但重启服务失败：" + msg);
        }

        /// <summary>
        /// 重启 TermService。
        /// ★ 这是唯一能让 ServiceDll 变更生效的办法；会断开所有现有 RDP 会话。
        /// </summary>
        public static Task<(bool ok, string message)> RestartTermServiceAsync()
        {
            return Task.Run(() =>
            {
                if (!LocalUserService.IsElevated()) return (false, "需要管理员权限");
                using var service = new ServiceController("TermService");
                var stopped = new List<ServiceController>();
                var failures = new List<string>();
                try
                {
                    StopActiveDependents(service, stopped);
                    StopService(service);
                    StartService(service);
                }
                catch (Exception ex)
                {
                    failures.Add("TermService：" + ex.GetBaseException().Message);
                }
                finally
                {
                    for (int i = stopped.Count - 1; i >= 0; i--)
                    {
                        using var dependent = stopped[i];
                        try { StartService(dependent); }
                        catch (Exception ex) { failures.Add(dependent.ServiceName + "：" + ex.GetBaseException().Message); }
                    }
                }
                return failures.Count == 0
                    ? (true, "远程桌面服务已重启，原先运行的依赖服务已恢复")
                    : (false, string.Join("；", failures));
            });
        }

        private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(30);

        private static void StopActiveDependents(ServiceController parent, List<ServiceController> stopped)
        {
            var dependents = parent.DependentServices;
            try
            {
                foreach (var dependent in dependents)
                {
                    if (dependent.Status == ServiceControllerStatus.Stopped) continue;
                    if (dependent.Status == ServiceControllerStatus.StopPending)
                    {
                        dependent.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
                        continue;
                    }
                    if (dependent.Status == ServiceControllerStatus.StartPending)
                        dependent.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
                    if (dependent.Status != ServiceControllerStatus.Running)
                        throw new InvalidOperationException(dependent.ServiceName + " 处于 " + dependent.Status);
                    StopActiveDependents(dependent, stopped);
                    // 在发出停止请求前记住原状态，超时或后续步骤失败时也能恢复。
                    stopped.Add(new ServiceController(dependent.ServiceName));
                    StopService(dependent);
                }
            }
            finally { foreach (var dependent in dependents) dependent.Dispose(); }
        }

        private static void StopService(ServiceController service)
        {
            service.Refresh();
            if (service.Status == ServiceControllerStatus.Stopped) return;
            if (service.Status == ServiceControllerStatus.StartPending)
                service.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop(false);
            service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
        }

        private static void StartService(ServiceController service)
        {
            service.Refresh();
            if (service.Status == ServiceControllerStatus.Running) return;
            if (service.Status == ServiceControllerStatus.StopPending)
                service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
        }

        private static async Task<bool> WaitForWrapDllLoadedAsync(string expected, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            do
            {
                if (IsWrapDllLoaded(expected)) return true;
                await Task.Delay(500).ConfigureAwait(false);
            } while (sw.ElapsedMilliseconds < timeoutMs);
            return IsWrapDllLoaded(expected);
        }

        public static bool IsServiceRunning(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                return controller.Status == ServiceControllerStatus.Running;
            }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatusProcess
        {
            public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
            public uint CheckPoint, WaitHint, ProcessId, ServiceFlags;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(System.Runtime.InteropServices.SafeHandle service, int level,
            out ServiceStatusProcess status, int size, out int needed);

        private static bool IsWrapDllLoaded(string expected)
        {
            try
            {
                using var service = new ServiceController("TermService");
                using var handle = service.ServiceHandle;
                if (!QueryServiceStatusEx(handle, 0, out var status, Marshal.SizeOf<ServiceStatusProcess>(), out _)
                    || status.CurrentState != (uint)ServiceControllerStatus.Running || status.ProcessId == 0) return false;
                using var host = Process.GetProcessById((int)status.ProcessId);
                foreach (ProcessModule module in host.Modules)
                    if (string.Equals(module.FileName, expected, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException
                or NotSupportedException) { }
            return false;
        }
    }
}
