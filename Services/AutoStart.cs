using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SoulLink.Services
{
    /// <summary>
    /// 开机自启（限定用户 + 最高权限 + 不弹 UAC）。
    ///
    /// ★ 为什么用计划任务而不是注册表 Run 项：
    ///   本程序清单要求 requireAdministrator，Run 项启动时会弹 UAC，
    ///   用户每次开机都得点"是"。计划任务可设 RunLevel=Highest 直接提权。
    ///
    /// ★ 为什么用 XML 而不是 schtasks 命令行：
    ///   schtasks 的 /sc onlogon 不支持"指定用户 + 最高权限"的组合。
    /// </summary>
    public static class AutoStart
    {
        internal const string StartupArgument = "--autostart";
        private const int TaskUpdate = 4;
        private const int TaskDontAddPrincipalAce = 16;
        private const int TaskIgnoreRegistrationTriggers = 32;
        private const int InteractiveToken = 3;
        private const int TaskNotFound = unchecked((int)0x80070002);
        private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        internal enum MarkerStatus { Disabled, Current, NeedsMarker, WrongUser, Unverified }

        /// <summary>任务名按身份区分，两个版本各自独立。</summary>
        public static string TaskName => AppIdentity.Name + "AutoStart";

        /// <summary>主程序所属的 Windows 用户，独立于挂机账号范围。</summary>
        public static string CurrentUser => Environment.UserName;

        public static bool IsEnabled()
        {
            try
            {
                var (ok, _) = Run("schtasks.exe", "/query /tn " + Q(TaskName), 8000);
                return ok;
            }
            catch { return false; }
        }

        /// <summary>查询任务绑定的用户（用于界面回显）。</summary>
        public static string? GetBoundUser()
        {
            try
            {
                var (ok, output) = Run("schtasks.exe",
                    "/query /tn " + Q(TaskName) + " /fo list /v", 10000);
                if (!ok) return null;
                foreach (var line in output.Replace("\r", "").Split('\n'))
                {
                    string t = line.Trim();
                    // 中英文系统的字段名
                    if (t.StartsWith("Run As User:", StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith("运行用户:", StringComparison.Ordinal)
                        || t.StartsWith("运行方式用户:", StringComparison.Ordinal))
                    {
                        int i = t.IndexOf(':');
                        if (i >= 0) return t.Substring(i + 1).Trim();
                    }
                }
            }
            catch { }
            return null;
        }

        // Retain the old method signature for existing callers. A saved RDP login
        // never determines either the task principal or its logon trigger.
        public static Task<(bool ok, string message)> EnableAsync(string userName, string exePath) => EnableAsync(exePath);

        public static async Task<(bool ok, string message)> EnableAsync(string exePath)
        {
            try
            {
                if (!File.Exists(exePath))
                    return (false, "找不到程序本体：" + exePath);

                string xml = BuildXml(exePath);
                string tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xml");
                bool ok;
                string msg;
                try
                {
                    // /f replaces the old task only when the user explicitly enables or repairs it.
                    File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true));
                    (ok, msg) = await Task.Run(() =>
                        Run("schtasks.exe", "/create /tn " + Q(TaskName) + " /xml " + Q(tmp) + " /f", 30000));
                }
                finally { try { File.Delete(tmp); } catch { } }

                if (!ok)
                    return (false, "创建自启任务失败：" + Shorten(msg));

                if (await InspectLoginTaskAsync(exePath) != MarkerStatus.Current)
                    return (false, "任务创建后未能确认主用户登录触发和运行身份，请重新检查。");

                return (true, "已启用开机自启，主用户登录时启动。");
            }
            catch (Exception ex) { return (false, "设置自启失败：" + ex.Message); }
        }

        public static async Task<(bool ok, string message)> DisableAsync()
        {
            try
            {
                if (!IsEnabled()) return (true, "自启已经是关闭状态");
                var (ok, msg) = await Task.Run(() =>
                    Run("schtasks.exe", "/delete /tn " + Q(TaskName) + " /f", 15000));
                return ok ? (true, "已关闭开机自启") : (false, "关闭自启失败：" + Shorten(msg));
            }
            catch (Exception ex) { return (false, "关闭自启失败：" + ex.Message); }
        }

        internal static Task<MarkerStatus> InspectLoginTaskAsync(string exePath) => CheckLoginTaskAsync(exePath, false);
        internal static Task<MarkerStatus> EnsureLoginTaskMarkerAsync(string exePath) => CheckLoginTaskAsync(exePath, true);

        private static Task<MarkerStatus> CheckLoginTaskAsync(string exePath, bool applyMarker) => Task.Run(() =>
        {
            object? scheduler = null, folder = null, task = null, updated = null, readback = null;
            try
            {
                var type = Type.GetTypeFromProgID("Schedule.Service");
                if (type == null || (scheduler = Activator.CreateInstance(type)) == null) return MarkerStatus.Unverified;
                dynamic service = scheduler;
                service.Connect();
                folder = service.GetFolder("\\");
                dynamic root = folder;
                try { task = root.GetTask(TaskName); }
                catch (Exception error) when (error.HResult == TaskNotFound) { return MarkerStatus.Disabled; }
                dynamic existing = task!;
                if (!(bool)existing.Enabled) return MarkerStatus.Disabled;

                string xml = existing.Xml;
                var (status, replacement, account) = UpgradeLoginTaskXml(xml, exePath);
                if (status != MarkerStatus.NeedsMarker || !applyMarker) return status;
                if (!(bool)existing.Enabled || !string.Equals(xml, (string)existing.Xml, StringComparison.Ordinal))
                    return MarkerStatus.Unverified;
                // Update only the existing task, preserving its principal and access control.
                updated = root.RegisterTask(TaskName, replacement, TaskUpdate | TaskDontAddPrincipalAce | TaskIgnoreRegistrationTriggers,
                    account, null, InteractiveToken, null);
                if (updated == null) return MarkerStatus.Unverified;

                // Registration only confirms submission. Verify what the scheduler actually retained.
                try { readback = root.GetTask(TaskName); }
                catch (Exception error) when (error.HResult == TaskNotFound) { return MarkerStatus.Disabled; }
                dynamic persisted = readback!;
                if (!(bool)persisted.Enabled) return MarkerStatus.Disabled;
                return UpgradeLoginTaskXml((string)persisted.Xml, exePath).Status;
            }
            catch (Exception) { return MarkerStatus.Unverified; }
            finally
            {
                ReleaseCom(readback);
                ReleaseCom(updated);
                ReleaseCom(task);
                ReleaseCom(folder);
                ReleaseCom(scheduler);
            }
        });

        internal static (MarkerStatus Status, string? Xml, string? Account) UpgradeLoginTaskXml(string xml, string exePath)
        {
            XNamespace ns = TaskNamespace;
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            if (document.Root is not { } root || root.Name != ns + "Task")
                return (MarkerStatus.Unverified, null, null);
            if (!Enabled(root.Element(ns + "Settings")?.Element(ns + "Enabled")))
                return (MarkerStatus.Disabled, null, null);
            if (root.Element(ns + "Triggers")?.Elements().ToArray() is not [var trigger] || trigger.Name != ns + "LogonTrigger")
                return (MarkerStatus.Unverified, null, null);
            if (!Enabled(trigger.Element(ns + "Enabled")))
                return (MarkerStatus.Disabled, null, null);

            var actions = root.Element(ns + "Actions");
            if (actions?.Elements().ToArray() is not [var exec] || exec.Name != ns + "Exec" ||
                root.Element(ns + "Principals")?.Elements().ToArray() is not [var principal] || principal.Name != ns + "Principal" ||
                (string?)principal.Element(ns + "LogonType") != "InteractiveToken" ||
                (string?)principal.Element(ns + "UserId") is not { Length: > 0 } account ||
                (string?)exec.Element(ns + "Command") is not { } command || !SameExecutable(command, exePath))
                return (MarkerStatus.Unverified, null, null);

            using var primary = WindowsIdentity.GetCurrent();
            string sid = PrimarySid(primary);
            bool IsPrimary(string? id) => string.Equals(id?.Trim(), sid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id?.Trim(), primary.Name, StringComparison.OrdinalIgnoreCase);
            if (!IsPrimary(account) || !IsPrimary((string?)trigger.Element(ns + "UserId")))
                return (MarkerStatus.WrongUser, null, null);

            var arguments = exec.Element(ns + "Arguments");
            string current = arguments?.Value ?? "";
            var marker = InspectStartupArguments(current);
            if (marker != MarkerStatus.NeedsMarker) return (marker, null, null);
            string replacement = current.Length == 0 ? StartupArgument : current + " " + StartupArgument;
            if (InspectStartupArguments(replacement) != MarkerStatus.Current) return (MarkerStatus.Unverified, null, null);
            if (arguments == null) exec.Element(ns + "Command")!.AddAfterSelf(new XElement(ns + "Arguments", replacement));
            else arguments.Value = replacement;
            return (MarkerStatus.NeedsMarker, document.ToString(SaveOptions.DisableFormatting), account);
        }

        private static bool Enabled(XElement? element) => element?.Value.Trim() is null or "true" or "1";

        private static bool SameExecutable(string command, string exePath)
        {
            string path = command.Trim();
            if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
            return Path.IsPathFullyQualified(path) && Path.IsPathFullyQualified(exePath) &&
                string.Equals(Path.GetFullPath(path), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);
        }

        private static MarkerStatus InspectStartupArguments(string arguments)
        {
            IntPtr argv = CommandLineToArgvW("SoulLink.exe " + arguments, out int count);
            if (argv == IntPtr.Zero) return MarkerStatus.Unverified;
            try
            {
                bool marked = false;
                for (int i = 1; i < count; i++)
                {
                    string arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
                    if (string.Equals(arg, StartupArgument, StringComparison.OrdinalIgnoreCase)) marked = true;
                    // A permanent resume flag would skip the desktop update on every login.
                    if (string.Equals(arg, "--autostart-resume", StringComparison.OrdinalIgnoreCase))
                        return MarkerStatus.Unverified;
                }
                return marked ? MarkerStatus.Current : MarkerStatus.NeedsMarker;
            }
            finally { _ = LocalFree(argv); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr memory);

        private static void ReleaseCom(object? value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        private static string PrimarySid(WindowsIdentity identity) =>
            identity.User?.Value ?? throw new InvalidOperationException("无法确认主用户的 Windows 身份。");

        internal static string BuildXml(string exePath)
        {
            using var identity = WindowsIdentity.GetCurrent();
            string fullUser = PrimarySid(identity);
            string workDir = Path.GetDirectoryName(exePath) ?? "";

            return @"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>SoulLink 开机自启（主用户登录时）</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>" + XmlEscape(fullUser) + @"</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>" + XmlEscape(fullUser) + @"</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>" + XmlEscape(exePath) + @"</Command>
      <Arguments>" + StartupArgument + @"</Arguments>
      <WorkingDirectory>" + XmlEscape(workDir) + @"</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";
        }

        private static string XmlEscape(string s) =>
            (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                     .Replace("\"", "&quot;").Replace("'", "&apos;");

        private static string Q(string s) => "\"" + (s ?? "").Replace("\"", "\\\"") + "\"";

        private static string Shorten(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "（无输出）";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= 200 ? s : s.Substring(0, 200) + "…";
        }

        private static (bool ok, string output) Run(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = SystemLauncher.ConsoleEncoding(),
                    StandardErrorEncoding = SystemLauncher.ConsoleEncoding()
                };
                using var p = Process.Start(psi);
                if (p == null) return (false, "无法启动进程");
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit(timeoutMs);
                return (p.ExitCode == 0, (o + " " + e).Trim());
            }
            catch (Exception ex) { return (false, ex.Message); }
        }
    }
}
