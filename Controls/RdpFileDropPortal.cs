using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using SoulLink.Relay;
using SoulLink.Services;

namespace SoulLink.Controls;

internal static class RdpFileDropPortal
{
    private static readonly HashSet<RdpConsole> Consoles = [];
    private const string WaitingForWindow = "打开本机账号的 RDP 画面后，会启动文件拖放组件。";
    private static CancellationTokenSource? _lifetime;
    internal static string Status { get; private set; } = WaitingForWindow;
    internal static event Action? StatusChanged;

    // Called on the application's WPF dispatcher.
    internal static void SetRegistered(RdpConsole console, bool registered)
    {
        if (!registered)
        {
            if (Consoles.Remove(console) && Consoles.Count == 0) Shutdown();
            return;
        }
        Consoles.Add(console);
        if (_lifetime != null) return;
        var dispatcher = console.Dispatcher;
        dispatcher.ShutdownStarted -= OnShutdown;
        dispatcher.ShutdownStarted += OnShutdown;
        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        PublishStatus("正在启动普通权限的文件拖放组件…");
        _ = Task.Run(() => ListenAsync(dispatcher, lifetime));
    }

    internal static void ReportRegistrationFailure(string reason)
    {
        if (Consoles.Count == 0) PublishStatus(reason);
    }

    private static void PublishStatus(string status)
    {
        if (Status == status) return;
        Status = status;
        StatusChanged?.Invoke();
    }

    private static void OnShutdown(object? sender, EventArgs args) => Shutdown();

    private static void Shutdown()
    {
        var lifetime = _lifetime;
        _lifetime = null;
        lifetime?.Cancel();
        PublishStatus(WaitingForWindow);
    }

    private static async Task ListenAsync(Dispatcher dispatcher, CancellationTokenSource lifetime)
    {
        CancellationToken token = lifetime.Token;
        try
        {
            string executable = Path.Combine(AppContext.BaseDirectory, "tools", "SoulLink.RdpFileDrop.exe");
            if (!File.Exists(executable)) throw new FileNotFoundException("安装目录缺少文件拖放组件。");

            int sessionId = SessionService.CurrentSessionId;
            var account = WtsSessionQuery.AccountForSession(sessionId);
            if (account.User.Length == 0 || account.Domain.Length == 0)
                throw new InvalidOperationException("当前桌面账号未就绪。");
            var desktop = (SecurityIdentifier)new NTAccount(account.Domain, account.User)
                .Translate(typeof(SecurityIdentifier));
            using var identity = WindowsIdentity.GetCurrent();
            using var primary = RdpFileDropProtocol.OpenDesktopToken(desktop, sessionId, primary: true);
            string name = Guid.NewGuid().ToString("N");
            var access = new PipeSecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            access.AddAccessRule(new PipeAccessRule(desktop, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            using var pipe = NamedPipeServerStreamAcl.Create(RdpFileDropPortalWire.PipePrefix + name,
                PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, access);
            token.ThrowIfCancellationRequested();
            RdpFileDropPortalStatus status;
            using (var helper = Launch(executable, name, primary, out uint helperPid))
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
                    if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint connectedPid)
                        || helperPid != connectedPid)
                        throw new UnauthorizedAccessException("文件拖放组件身份不匹配。");
                    status = await RdpFileDropPortalWire.ReadStartupAsync(pipe, connect.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    (ex is OperationCanceledException or IOException) &&
                    GetExitCodeProcess(helper, out uint code) && code == RdpFileDropPortalWire.AccessDeniedExitCode)
                {
                    throw new UnauthorizedAccessException("普通权限的文件拖放组件未获准连接当前主程序。", ex);
                }
            }

            if (status != RdpFileDropPortalStatus.Ready)
                throw new IOException(status == RdpFileDropPortalStatus.ExplorerTrackingUnavailable
                    ? "无法监听资源管理器的拖动事件，请重新开启文件拖放。"
                    : "Windows 拖放目标未能注册，请重新开启文件拖放。");
            await PublishCurrentStatusAsync(dispatcher, lifetime, "文件拖放组件已就绪。").ConfigureAwait(false);

            while (await RdpFileDropPortalWire.ReadAsync(pipe, token).ConfigureAwait(false) is { } request)
            {
                if (request.Paths == null || request.Paths.Length is 0 or > RdpFileDropPortalWire.MaxPaths
                    || request.Paths.Any(static path => string.IsNullOrWhiteSpace(path) || path.Length > 32767)) continue;
                await dispatcher.InvokeAsync(() => Dispatch(request), DispatcherPriority.Input, token).Task
                    .ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            throw new IOException("文件拖放组件已退出，请重新开启文件拖放。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            string reason = ex switch
            {
                OperationCanceledException => "文件拖放组件未能及时启动，请重新开启文件拖放。",
                EndOfStreamException => "文件拖放组件未完成启动，请检查安装包。",
                _ => ex.Message,
            };
            LogBus.Warn("普通权限资源管理器拖放暂不可用", reason);
            await PublishCurrentStatusAsync(dispatcher, lifetime, reason).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (!dispatcher.HasShutdownStarted)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (ReferenceEquals(_lifetime, lifetime)) _lifetime = null;
                    }).Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (dispatcher.HasShutdownStarted) { }
            finally { lifetime.Dispose(); }
        }
    }

    private static async Task PublishCurrentStatusAsync(Dispatcher dispatcher, CancellationTokenSource lifetime, string status)
    {
        if (lifetime.IsCancellationRequested || dispatcher.HasShutdownStarted) return;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_lifetime, lifetime)) PublishStatus(status);
            }).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (dispatcher.HasShutdownStarted) { }
    }

    private static void Dispatch(RdpFileDropPortalRequest request)
    {
        foreach (var console in Consoles)
        {
            try
            {
                if (console.TryAcceptExplorerFileDrop(request)) return;
            }
            catch (Exception ex)
            {
                console.ReportFileDropFailure(ex.Message, showMessage: true);
                return;
            }
        }
    }

    private static SafeProcessHandle Launch(string executable, string pipeKey, SafeAccessTokenHandle token, out uint processId)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = "winsta0\\default" };
        string commandLine = $"\"{executable}\" {pipeKey} {Environment.ProcessId}";
        string? directory = Path.GetDirectoryName(executable);
        var command = new StringBuilder(commandLine);
        if (!CreateProcessWithTokenW(token, 0, executable, command, 0, IntPtr.Zero,
            directory, ref startup, out var process)
            && !CreateProcessAsUserW(token, executable, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero,
                false, 0, IntPtr.Zero, directory, ref startup, out process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法以当前桌面的普通权限启动文件拖放组件。");
        CloseHandle(process.Thread);
        processId = process.ProcessId;
        return new SafeProcessHandle(process.Process, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, Width, Height, BufferWidth, BufferHeight, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBuffer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags,
        string application, StringBuilder commandLine, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application,
        StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfo startup,
        out ProcessInfo process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
