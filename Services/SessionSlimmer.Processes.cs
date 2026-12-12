using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SoulLink.Models;

namespace SoulLink.Services
{
    public static partial class SessionSlimmer
    {
        public static bool CanSelectUser(string user)
        {
            string name = SessionService.BareName(user?.Trim() ?? "");
            return name.Length > 0 && !AccountScope.IsPrimaryUser(name)
                && App.Config?.Accounts?.Any(a => string.Equals(SessionService.BareName(a.UserName?.Trim() ?? ""), name, StringComparison.OrdinalIgnoreCase)) == true;
        }

        public static bool CanSelectSession(SessionInfo session)
            => session.Id > 0 && !session.IsConsoleSession && CanSelectUser(session.UserName)
                && session.Id != CurrentSessionId && (uint)session.Id != WTSGetActiveConsoleSessionId();

        private static int CurrentSessionId
        {
            get { using var process = Process.GetCurrentProcess(); return process.SessionId; }
        }

        private static string? SessionOwnerSid(int sessionId, string expectedUser)
        {
            if (sessionId <= 0 || sessionId == CurrentSessionId || (uint)sessionId == WTSGetActiveConsoleSessionId()
                || !CanSelectUser(expectedUser)) return null;
            var (user, domain) = WtsSessionQuery.AccountForSession(sessionId);
            if (!string.Equals(user, SessionService.BareName(expectedUser.Trim()), StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(domain))
                return null;
            bool configured = App.Config?.Accounts?.Any(a =>
                string.Equals(a.UserName?.Trim(), user, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.UserName?.Trim(), domain + "\\" + user, StringComparison.OrdinalIgnoreCase)) == true;
            if (!configured) return null;
            try
            {
                var expected = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
                using var current = WindowsIdentity.GetCurrent();
                return current.User is not { } self || expected.Equals(self) ? null : expected.Value;
            }
            catch { return null; }
        }

        public static SessionStat Count(int sessionId, string expectedUser)
            => CountSessions([(sessionId, expectedUser)])[sessionId];

        internal static IReadOnlyDictionary<int, SessionStat> CountSessions(
            IReadOnlyList<(int SessionId, string ExpectedUser)> sessions, bool automatic = false)
        {
            var targets = sessions.ToDictionary(session => session.SessionId, session =>
            {
                string? owner = SessionOwnerSid(session.SessionId, session.ExpectedUser);
                return (Owner: owner, Stat: new SessionStat { SessionId = session.SessionId, OwnerVerified = owner != null });
            });
            var killNames = EffectiveKillNameSet();
            if (automatic) killNames.IntersectWith(SafeToKill);
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        int sessionId = process.SessionId;
                        if (!targets.TryGetValue(sessionId, out var target)) continue;
                        var (owner, stat) = target;
                        string name = process.ProcessName;
                        long memory = 0;
                        if (!automatic)
                            try { memory = process.PrivateMemorySize64; } catch { }
                        stat.Total++;
                        stat.TotalBytes += memory;
                        if (owner != null && killNames.Contains(name))
                        {
                            using var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate, false, process.Id);
                            if (!TryReadIdentity(handle, process.Id, sessionId, owner, name, out long started, out string path) ||
                                automatic && !IsProtectedOptionalImage(path))
                            {
                                stat.Unverified++;
                                continue;
                            }
                            stat.CleanupTargets.Add(new() { Pid = process.Id, Name = name, ExePath = path,
                                StartFileTime = started });
                            stat.Killable++;
                            stat.KillableBytes += memory;
                            stat.KillableDetail.TryGetValue(name, out var detail);
                            stat.KillableDetail[name] = (detail.Count + 1, detail.Bytes + memory);
                        }
                        else if (name is "SearchHost" or "Widgets" or "WidgetService")
                        {
                            stat.PolicyOnly++;
                            stat.PolicyOnlyBytes += memory;
                        }
                    }
                    catch { }
                }
            }
            return targets.ToDictionary(target => target.Key, target => target.Value.Stat);
        }

        internal static Result Slim(int sessionId, string expectedUser, IReadOnlyList<RemoteProcess> preview)
        {
            var killNames = EffectiveKillNameSet();
            var (count, errors) = EndSelected(sessionId, expectedUser, preview.Where(p => killNames.Contains(Normalize(p.Name))));
            return new Result
            {
                Killed = count,
                Message = "已请求结束 " + count + " 个外围进程"
                    + (errors.Count == 0 ? "。" : "。\n" + string.Join("\n", errors))
            };
        }

        internal static Result SlimVerifiedLogin(RdpSessionOperation.Session login, string user, Func<bool> granted)
        {
            const string revoked = "账号授权或 Windows 登录已变化，已停止会话瘦身。";
            bool Authorized() => granted() && IsCurrentSlimLogin(login) && granted();
            var result = new Result();
            if (!Authorized() || SessionOwnerSid(login.Id, user) != login.OwnerSid)
            {
                result.Message = revoked;
                return result;
            }

            var preview = CountSessions([(login.Id, user)], automatic: true)[login.Id];
            if (!preview.OwnerVerified || !Authorized())
            {
                result.Message = revoked;
                return result;
            }
            var errors = new List<string>();
            foreach (var target in preview.CleanupTargets)
            {
                if (!Authorized())
                {
                    errors.Add(revoked);
                    break;
                }
                // A process that predates this login cannot be part of its startup payload.
                if (target.StartFileTime < login.LogonTime || !EffectiveKillNameSet().Contains(Normalize(target.Name)))
                    continue;
                if (TryEndProcess(target.Pid, login.Id, login.OwnerSid, target.Name, target.StartFileTime,
                    target.ExePath, out string error, Authorized))
                {
                    result.Killed++;
                    result.Names.Add($"{target.Name} ({target.Pid})");
                }
                else errors.Add($"{target.Name} ({target.Pid})：{error}");
            }
            if (preview.Unverified > 0) errors.Add($"跳过 {preview.Unverified} 个无法核验身份或安装位置的候选进程。");
            result.Message = (result.Killed == 0 ? "未结束外围进程。" : $"已确认结束 {result.Killed} 个外围进程。")
                + (errors.Count == 0 ? "" : " " + string.Join(" ", errors));
            return result;
        }

        internal static bool IsCurrentSlimLogin(RdpSessionOperation.Session login) =>
            RdpSessionOperation.Inspect(login.Id, requireActualDisconnectedState: true) is { State: "Active" } current &&
            current.Id == login.Id && current.OwnerSid == login.OwnerSid && current.LogonTime == login.LogonTime &&
            current.Id != CurrentSessionId && RdpSessionOperation.IsSafeRdp(current, WTSGetActiveConsoleSessionId());

        private static bool IsProtectedOptionalImage(string path)
        {
            static bool Below(string path, string root) =>
                path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrEmpty(windows) || string.IsNullOrEmpty(programs)) return false;
            try
            {
                return (Below(path, Path.Combine(programs, "WindowsApps")) ||
                    Below(path, Path.Combine(windows, "SystemApps")) ||
                    string.Equals(Path.GetDirectoryName(path), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase))
                    && BrokerProgramProtocol.IsProtectedImage(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        public static (int ended, List<string> errors) EndSelected(int sessionId, string expectedUser, IEnumerable<RemoteProcess> targets)
        {
            int ended = 0;
            var errors = new List<string>();
            if (App.Config?.Settings?.SessionSlimKillEnabled != true)
            {
                errors.Add("会话瘦身清理已关闭。");
                return (ended, errors);
            }
            string? owner = SessionOwnerSid(sessionId, expectedUser);
            if (owner == null) { errors.Add("无法确认目标账号及会话。"); return (ended, errors); }
            foreach (var target in targets)
            {
                if (TryEndProcess(target.Pid, sessionId, owner, target.Name, target.StartFileTime, target.ExePath, out string error))
                    ended++;
                else
                    errors.Add(target.Name + " (" + target.Pid + ")：" + error);
            }
            return (ended, errors);
        }

        private static bool TryEndProcess(int pid, int sessionId, string owner, string name, long started,
            string? expectedPath, out string error, Func<bool>? authorizedCommit = null)
        {
            error = "进程身份已变更或无法核对";
            if (pid <= 4 || started <= 0 || IsProtected(name)) return false;
            const uint synchronize = 0x00100000;
            uint access = ProcessQueryLimitedInformation | ProcessTerminate;
            if (authorizedCommit != null) access |= synchronize;
            using var process = OpenProcess(access, false, pid);
            if (!TryReadIdentity(process, pid, sessionId, owner, name, out long actualStart, out string path)
                || actualStart != started
                || (expectedPath != null && !string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase))) return false;
            if (authorizedCommit?.Invoke() == false)
            {
                error = "账号授权或 Windows 登录已变化";
                return false;
            }
            if (!TerminateProcess(process, 1))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            if (authorizedCommit == null || WaitForSingleObject(process, 1200) == 0) return true;
            error = "已请求结束，尚未确认退出";
            return false;
        }

        private static bool TryReadIdentity(SafeProcessHandle process, int pid, int sessionId, string owner,
            string name, out long started, out string path)
        {
            started = 0;
            path = "";
            if (process.IsInvalid || !ProcessIdToSessionId(pid, out int actualSession) || actualSession != sessionId
                || !GetProcessTimes(process, out started, out _, out _, out _) || started <= 0
                || !OwnsProcess(process, owner)) return false;

            var buffer = new StringBuilder(1024);
            int length = buffer.Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref length)) return false;
            path = buffer.ToString();
            return string.Equals(Normalize(Path.GetFileName(path)), Normalize(name), StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasGameSlimPrivileges() => Environment.IsPrivilegedProcess;

        private static List<GameProcess> ReadGameProcesses(RdpSessionOperation.Session login,
            HashSet<string> allowed, out int unreadable)
        {
            var targets = new List<GameProcess>();
            unreadable = 0;
            if (allowed.Count == 0) return targets;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != login.Id || !allowed.Contains(process.ProcessName)) continue;
                        string name = process.ProcessName;
                        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
                        if (TryReadIdentity(handle, process.Id, login.Id, login.OwnerSid, name, out long started, out string path))
                            targets.Add(new(process.Id, name, path, started));
                        else unreadable++;
                    }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                    {
                        // The process may no longer exist by the time it is examined.
                    }
                }
            }
            return targets;
        }

        private static bool TryTrimGameProcess(GameProcess target, RdpSessionOperation.Session login,
            Func<bool> authorized, out string error)
        {
            const uint processSetQuota = 0x0100;
            error = "进程身份已变更或无法核对";
            if (target.Pid <= 4 || target.Started < login.LogonTime) return false;
            using var handle = OpenProcess(ProcessQueryLimitedInformation | processSetQuota, false, target.Pid);
            if (!TryReadIdentity(handle, target.Pid, login.Id, login.OwnerSid, target.Name, out long started, out string path)
                || started != target.Started || !string.Equals(path, target.Path, StringComparison.OrdinalIgnoreCase)) return false;
            if (!authorized())
            {
                error = "账号授权、清理设置或 Windows 登录已变化";
                return false;
            }
            if (K32EmptyWorkingSet(handle)) return true;
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        private static bool OwnsProcess(SafeProcessHandle process, string owner)
        {
            if (!OpenProcessToken(process, 8, out var token)) return false;
            using (token)
            {
                try { return string.Equals(BrokerSecurity.ReadUserSid(token.DangerousGetHandle()), owner, StringComparison.Ordinal); }
                catch { return false; }
            }
        }

        private const uint ProcessTerminate = 0x0001;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ProcessIdToSessionId(int processId, out int sessionId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool K32EmptyWorkingSet(SafeProcessHandle process);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    }
}
