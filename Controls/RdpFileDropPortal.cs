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
    private static CancellationTokenSource? _lifetime;

    // Called on the application's WPF dispatcher.
    internal static void SetRegistered(RdpConsole console, bool registered)
    {
        if (!registered)
        {
            Consoles.Remove(console);
            if (Consoles.Count == 0) Shutdown();
            return;
        }
        Consoles.Add(console);
        if (_lifetime != null) return;
        var dispatcher = console.Dispatcher;
        dispatcher.ShutdownStarted -= OnShutdown;
        dispatcher.ShutdownStarted += OnShutdown;
        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        _ = Task.Run(() => ListenAsync(dispatcher, lifetime));
    }

    private static void OnShutdown(object? sender, EventArgs args) => Shutdown();

    private static void Shutdown()
    {
        var lifetime = _lifetime;
        _lifetime = null;
        lifetime?.Cancel();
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
            uint helperPid = Launch(executable, name, primary);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(6));
                await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            }
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint connectedPid)
                || helperPid != connectedPid)
                throw new UnauthorizedAccessException("文件拖放组件身份不匹配。");

            while (await RdpFileDropPortalWire.ReadAsync(pipe, token).ConfigureAwait(false) is { } request)
            {
                if (request.Paths == null || request.Paths.Length is 0 or > RdpFileDropPortalWire.MaxPaths
                    || request.Paths.Any(static path => string.IsNullOrWhiteSpace(path) || path.Length > 32767)) continue;
                await dispatcher.InvokeAsync(() => Dispatch(request), DispatcherPriority.Input, token).Task
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogBus.Warn("普通权限资源管理器拖放暂不可用",
                ex is OperationCanceledException ? "文件拖放组件未能及时启动。" : ex.Message);
        }
        finally
        {
            if (!dispatcher.HasShutdownStarted)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_lifetime, lifetime)) _lifetime = null;
                }).Task.ConfigureAwait(false);
            }
            lifetime.Dispose();
        }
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
                LogBus.Warn("资源管理器文件拖放失败", ex.Message);
                return;
            }
        }
    }

    private static uint Launch(string executable, string pipeKey, SafeAccessTokenHandle token)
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
        CloseHandle(process.Process);
        return process.ProcessId;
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
}
