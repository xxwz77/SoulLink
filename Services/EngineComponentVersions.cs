using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services
{
    internal static class EngineComponentVersions
    {
        internal const string AgentFile = "SoulLink.Agent.exe";
        internal const string BrokerFile = "SoulLink.Broker.exe";
        internal const string BrokerServiceName = "SoulLink.DevBroker";
        internal const string BrokerPipeName = "SoulLink.DevBroker.v1";
        internal const string MinimumBrokerVersion = "2.17.13";
        internal static readonly Version BrokerMinimum = Version.Parse(MinimumBrokerVersion);
        internal const string AgentRequiredFile = "SoulLink.Agent.required.version";
        internal static readonly Version BrokerRuntimeReportVersion = new(3, 3, 43);
        internal static readonly Version AgentRuntimeReportVersion = new(1, 0, 26);

        internal static Version? Read(string path, string component)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.Equals(info.OriginalFilename, Path.ChangeExtension(component, ".dll"), StringComparison.OrdinalIgnoreCase))
                    return null;
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            }
            catch { return null; }
        }

        internal static bool NeedsUpdate(string target, string component, Version offered)
            => Read(target, component) is not { } current || current < offered;

        internal static bool IsRegisteredBroker(string servicePath)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + BrokerServiceName);
                return key?.GetValue("ImagePath") is string command
                    && string.Equals(command.Trim(), "\"" + servicePath + "\" --broker", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // 旧服务使用主程序的 PE 标识。仅接受已注册在固定安装路径的 Broker。
        internal static Version? ReadInstalledBroker(string servicePath)
            => Read(servicePath, BrokerFile)
                ?? (IsRegisteredBroker(servicePath) ? Read(servicePath, "SoulLink.exe") : null);

        private static string RuntimeReport(string servicePath) => servicePath + ".runtime.version";

        internal static void RecordRunningBroker(string servicePath, Version version)
        {
            using var process = Process.GetCurrentProcess();
            string report = RuntimeReport(servicePath);
            string staging = report + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllLines(staging, [process.Id.ToString(), process.StartTime.ToUniversalTime().Ticks.ToString(), version.ToString(3)]);
                File.Move(staging, report, overwrite: true);
            }
            finally { File.Delete(staging); }
        }

        internal static Version? ReadRunningBroker(string servicePath)
        {
            try
            {
                if (!IsRegisteredBroker(servicePath)) return null;
                int pid = RunningBrokerProcessId();
                if (pid <= 0) return null;
                using var process = Process.GetProcessById(pid);
                if (process.SessionId != 0 || process.HasExited) return null;
                var started = process.StartTime.ToUniversalTime();
                return ReadBrokerInstance(servicePath, pid, started, ReadInstalledBroker(servicePath));
            }
            catch { return null; }
        }

        internal static Version? ReadBrokerInstance(string servicePath, int pid, DateTime startedUtc, Version? installed)
        {
            string report = RuntimeReport(servicePath);
            if (File.Exists(report))
            {
                using var stream = new FileStream(report, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                if (int.TryParse(reader.ReadLine(), out int observedPid) && observedPid == pid
                    && long.TryParse(reader.ReadLine(), out long startedTicks) && startedTicks == startedUtc.Ticks
                    && Version.TryParse(reader.ReadLine(), out var reported) && reported.Build >= 0)
                    return reported;
            }
            return ReadLegacyInstance(servicePath, startedUtc, installed, BrokerRuntimeReportVersion);
        }

        internal static Version? ReadLegacyInstance(string path, DateTime startedUtc, Version? installed, Version reportingFloor)
            => installed != null && installed < reportingFloor && File.Exists(path)
                && startedUtc >= File.GetLastWriteTimeUtc(path) && startedUtc >= File.GetCreationTimeUtc(path)
                ? installed : null;

        internal static Version? ReadAgentInstance(string path, DateTime startedUtc, string? appVersion)
        {
            if (Version.TryParse(appVersion, out var running) && running.Build >= 0)
                return new Version(running.Major, running.Minor, running.Build);
            return ReadLegacyInstance(path, startedUtc, Read(path, AgentFile), AgentRuntimeReportVersion);
        }

        internal static FileStream LockComponentUpdate(string directory)
            => new(Path.Combine(directory, ".component-update.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        internal static NamedPipeClientStream? ReserveLegacyBroker(string servicePath)
        {
            if (!IsRegisteredBroker(servicePath)) return null;
            int pid = RunningBrokerProcessId();
            if (pid <= 0) return null;
            return ReserveBrokerPipe(BrokerPipeName, pid, RunningBrokerProcessId);
        }

        internal static NamedPipeClientStream? ReserveBrokerPipe(string pipeName, int pid, Func<int> currentPid)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.None, TokenImpersonationLevel.Identification);
            try
            {
                pipe.Connect(2000);
                if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) && peer == pid
                    && currentPid() == pid)
                    return pipe;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { }
            pipe.Dispose();
            return null;
        }

        internal static bool IsRunningBrokerPeer(NamedPipeClientStream pipe) =>
            GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) && peer > 0 &&
            RunningBrokerProcessId() == peer;

        private static int RunningBrokerProcessId()
        {
            IntPtr manager = OpenSCManager(null, null, 1);
            if (manager == IntPtr.Zero) return 0;
            try
            {
                IntPtr service = OpenService(manager, BrokerServiceName, 4);
                if (service == IntPtr.Zero) return 0;
                try
                {
                    return QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _)
                        && status.CurrentState == 4 ? status.ProcessId : 0;
                }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            internal int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
            internal int CheckPoint, WaitHint, ProcessId, ServiceFlags;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machine, string? database, int access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string service, int access);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        internal static Version? ReadMarker(string path)
        {
            try
            {
                return Version.TryParse(File.ReadAllText(path).Trim(), out var version) && version.Build >= 0
                    ? new Version(version.Major, version.Minor, version.Build) : null;
            }
            catch { return null; }
        }

        internal static Version? Higher(Version? first, Version? second)
            => first == null || (second != null && second > first) ? second : first;

        internal static bool MeetsMinimum(Version? actual, Version? minimum)
            => actual != null && (minimum == null || actual >= minimum);

        internal static bool AllAgentsManaged(IEnumerable<int> running, IEnumerable<int> managed)
            => new HashSet<int>(running).IsSubsetOf(managed);

        internal static Dictionary<int, int> RunningInstalledAgents(string target)
        {
            var result = new Dictionary<int, int>();
            string processName = Path.GetFileNameWithoutExtension(target);
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (!process.ProcessName.StartsWith(processName, StringComparison.OrdinalIgnoreCase) || process.HasExited)
                            continue;
                        var path = process.MainModule?.FileName;
                        if (path == null || string.Equals(path, target, StringComparison.OrdinalIgnoreCase)
                            || path.StartsWith(target + ".old-", StringComparison.OrdinalIgnoreCase))
                            result[process.Id] = process.SessionId;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        try { result[process.Id] = process.SessionId; }
                        catch { result[process.Id] = 0; }
                    }
                }
            }
            return result;
        }
    }
}
