using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static partial class SessionExplorer
{
    internal const string BgiCommand = "roleBgiStartV3";
    private static readonly TimeSpan RoleBgiStartupLimit = TimeSpan.FromSeconds(18);
    internal sealed record BgiRequest(Binding Session, string Exe, string Arguments, string WorkingDirectory, bool CheckOnly);

    internal sealed class BgiReadinessException(string message) : Exception(message);

    internal static (uint Pid, LaunchForeground.Outcome? Foreground) RunRoleBgi(BgiRequest request, CancellationToken ct = default)
    {
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        if (request.Session == null || identity.IsSystem || identity.User?.Value != request.Session.OwnerSid ||
            Inspect(current.SessionId) != request.Session || !BgiSessionLaunch.TryExecutable(request.Exe, out var exe) ||
            !TryNormalizePath(request.WorkingDirectory, out var directory) || !Directory.Exists(directory) ||
            request.Arguments is not { Length: <= 24000 } || request.Arguments.Any(char.IsControl) || !File.Exists(exe))
            throw new InvalidOperationException("目标账号、会话或 BetterGI 路径无效。");

        var user = identity.User!;
        var token = identity.AccessToken;
        long logonId = RdpFileDropProtocol.ReadRoleLogonId(token)
            ?? throw new UnauthorizedAccessException("无法验证角色代理的登录令牌。");
        bool elevated = RdpFileDropProtocol.ReadRoleElevation(token)
            ?? throw new UnauthorizedAccessException("无法验证角色代理的令牌权限。");
        if (!RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(exe)!) ||
            !RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(directory)!))
            throw new InvalidOperationException("BetterGI 需要本机磁盘上的路径。");
        using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        ct.ThrowIfCancellationRequested();
        if (Inspect(current.SessionId) != request.Session || !AgentSecurity.InputDesktopReady(current.SessionId))
            throw new InvalidOperationException("目标 Windows 登录会话或桌面已变更。");
        LaunchForeground.DesktopSnapshot? desktop = null;
        LaunchForeground.Outcome? foreground = null;
        if (!request.CheckOnly)
        {
            desktop = LaunchForeground.CaptureDesktop(current.SessionId, request.Session.OwnerSid, out string diagnostic);
            if (desktop == null) foreground = new(false, diagnostic);
        }
        uint pid = CreateDesktopChild(token, exe, $"\"{exe}\" {request.Arguments}", directory,
            useDesktopEnvironment: true, inheritRoleToken: true, checkOnly: request.CheckOnly,
            confirm: (process, childPid) =>
            {
                var (readyPid, activated) = ConfirmRoleBgiWindow(
                    process, childPid, exe, request.Session, user, logonId, elevated, desktop, ct);
                foreground ??= activated;
                return readyPid;
            });
        return (pid, foreground);
    }

    private sealed record RoleProcess(uint Pid, SafeProcessHandle Handle, long Creation);

    private static (uint Pid, LaunchForeground.Outcome? Foreground) ConfirmRoleBgiWindow(SafeProcessHandle rootHandle,
        uint pid, string image, Binding binding, SecurityIdentifier user, long logonId, bool elevated,
        LaunchForeground.DesktopSnapshot? desktop, CancellationToken ct)
    {
        if (!ReadRoleProcessTimes(rootHandle, out long creation, out _, out _, out _))
            throw new BgiReadinessException("BetterGI 进程已创建，无法验证启动实例。");

        const uint waitTimeout = 258;
        var tracked = new Dictionary<uint, RoleProcess> { [pid] = new(pid, rootHandle, creation) };
        var timer = Stopwatch.StartNew();
        long noLiveProcessSince = -1, windowSince = 0;
        uint lastWindowPid = 0;
        IntPtr lastWindow = IntPtr.Zero;
        try
        {
            while (timer.Elapsed < RoleBgiStartupLimit)
            {
                if (ct.IsCancellationRequested || Inspect(binding.SessionId) != binding)
                    throw new BgiReadinessException("BetterGI 进程已创建，登录会话变化，无法确认就绪。");
                TrackRoleBgiSuccessors(tracked, image, binding, user, logonId, elevated);

                bool sawLiveProcess = false;
                uint windowPid = 0;
                IntPtr window = IntPtr.Zero;
                foreach (var candidate in tracked.Values)
                {
                    if (WaitRoleProcess(candidate.Handle, 0) != waitTimeout) continue;
                    sawLiveProcess = true;
                    window = LaunchForeground.FindResponsiveWindow((int)candidate.Pid);
                    if (window == IntPtr.Zero) continue;
                    windowPid = candidate.Pid;
                    break;
                }

                long now = timer.ElapsedMilliseconds;
                if (sawLiveProcess) noLiveProcessSince = -1;
                else if (noLiveProcessSince < 0) noLiveProcessSince = now;
                else if (now - noLiveProcessSince >= 1200)
                    throw new BgiReadinessException("BetterGI 进程已创建，但在窗口就绪前退出。");

                if (windowPid != lastWindowPid || window != lastWindow)
                {
                    lastWindowPid = windowPid;
                    lastWindow = window;
                    windowSince = now;
                }
                if (windowPid != 0 && now - windowSince >= 800)
                {
                    var ready = tracked[windowPid];
                    bool StillAuthorized() => !ct.IsCancellationRequested && Inspect(binding.SessionId) == binding
                        && AgentSecurity.InputDesktopReady(binding.SessionId)
                        && WaitRoleProcess(ready.Handle, 0) == waitTimeout
                        && MatchesRoleBgiProcess(ready.Handle, image, user, binding.SessionId, logonId, elevated);
                    if (StillAuthorized())
                    {
                        LaunchForeground.Outcome? foreground = desktop == null ? null :
                            LaunchForeground.ActivateWithin((int)windowPid, ready.Creation, desktop,
                                RoleBgiStartupLimit, RoleBgiStartupLimit - timer.Elapsed, ct, StillAuthorized,
                                useForegroundInputQueue: true);
                        if (!StillAuthorized())
                            throw new BgiReadinessException("BetterGI 进程已创建，但前台确认期间目标进程或会话已变化。");
                        return (windowPid, foreground);
                    }
                }

                ct.WaitHandle.WaitOne(150);
            }
            throw new BgiReadinessException("BetterGI 进程已创建，但等待同一会话的可用窗口超时。");
        }
        finally
        {
            foreach (var child in tracked.Values)
                if (child.Pid != pid) child.Handle.Dispose();
        }
    }

    private static void TrackRoleBgiSuccessors(Dictionary<uint, RoleProcess> tracked, string image, Binding binding,
        SecurityIdentifier user, long logonId, bool elevated)
    {
        const uint snapshotProcess = 2, queryAndSynchronize = 0x1000 | 0x100000, waitSignaled = 0;
        using var snapshot = CreateRoleProcessSnapshot(snapshotProcess, 0);
        if (snapshot.IsInvalid) return;
        var entry = new RoleProcessEntry { Size = (uint)Marshal.SizeOf<RoleProcessEntry>() };
        if (!ReadFirstRoleProcess(snapshot, ref entry)) return;
        do
        {
            if (tracked.Count >= 16) return;
            if (entry.Id == 0 || entry.Id > int.MaxValue || tracked.ContainsKey(entry.Id) ||
                !tracked.TryGetValue(entry.Parent, out var parent) ||
                !string.Equals(entry.ImageName, Path.GetFileName(image), StringComparison.OrdinalIgnoreCase))
                continue;

            var child = OpenRoleProcess(queryAndSynchronize, false, entry.Id);
            bool keep = false;
            try
            {
                if (child.IsInvalid || !ReadRoleProcessTimes(child, out long created, out _, out _, out _) ||
                    created < parent.Creation)
                    continue;
                // A pinned parent is kept for the whole launch. An exited parent's PID
                // cannot authenticate a process created after the parent's exit time.
                if (WaitRoleProcess(parent.Handle, 0) == waitSignaled &&
                    (!ReadRoleProcessTimes(parent.Handle, out _, out long exited, out _, out _) || created > exited))
                    continue;
                if (!MatchesRoleBgiProcess(child, image, user, binding.SessionId, logonId, elevated)) continue;
                tracked.Add(entry.Id, new(entry.Id, child, created));
                keep = true;
            }
            finally { if (!keep) child.Dispose(); }
        } while (ReadNextRoleProcess(snapshot, ref entry));
    }

    private static bool MatchesRoleBgiProcess(SafeProcessHandle process, string image, SecurityIdentifier user,
        int sessionId, long logonId, bool elevated)
    {
        var actual = new StringBuilder(image.Length + 16);
        int length = actual.Capacity;
        if (!ReadRoleProcessImage(process, 0, actual, ref length) ||
            !actual.ToString().Equals(image, StringComparison.OrdinalIgnoreCase) ||
            !OpenRoleProcessToken(process, 8, out var token))
            return false;
        using (token) return RdpFileDropProtocol.MatchesRoleLaunchToken(token, user, sessionId, logonId, elevated);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RoleProcessEntry
    {
        internal uint Size, InstanceCount, Id;
        internal UIntPtr Heap;
        internal uint ModuleId, ThreadCount, Parent;
        internal int BasePriority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        internal string ImageName;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateToolhelp32Snapshot")]
    private static extern SafeFileHandle CreateRoleProcessSnapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW")]
    private static extern bool ReadFirstRoleProcess(SafeFileHandle snapshot, ref RoleProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW")]
    private static extern bool ReadNextRoleProcess(SafeFileHandle snapshot, ref RoleProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static extern SafeProcessHandle OpenRoleProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "GetProcessTimes")]
    private static extern bool ReadRoleProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject")]
    private static extern uint WaitRoleProcess(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool ReadRoleProcessImage(SafeProcessHandle process, int flags, StringBuilder fileName, ref int length);
    [DllImport("advapi32.dll", EntryPoint = "OpenProcessToken")]
    private static extern bool OpenRoleProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

}
