using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.RdpRemoteMask;

internal static class ScheduledMaskBootstrap
{
    internal static int StartRestricted(SecurityIdentifier user, string pipeName, uint hostPid)
    {
        using var process = Process.GetCurrentProcess();
        if (process.SessionId <= 0 || Environment.ProcessPath is not { } image ||
            !string.Equals(Path.GetFileName(image), "SoulLink.RdpRemoteMask.exe", StringComparison.OrdinalIgnoreCase))
            return 5;

        try
        {
            using var token = OrdinaryDesktopToken.OpenCurrentRestrictedToken(user, process.SessionId);
            if (!OrdinaryDesktopToken.MatchesToken(token, user, process.SessionId)) return 5;
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = @"winsta0\default",
                Flags = 1 // STARTF_USESHOWWINDOW, SW_HIDE.
            };
            var args = new StringBuilder(FormattableString.Invariant($"\"{image}\" --pipe {pipeName} --host-pid {hostPid}"));
            if (!CreateProcessAsUserW(token, image, args, IntPtr.Zero, IntPtr.Zero, false, 0,
                IntPtr.Zero, Path.GetDirectoryName(image), ref startup, out var child))
            {
                ApplicationLog.Write("remote-mask", $"无法启动普通权限遮罩助手（Windows 错误 {Marshal.GetLastWin32Error()}）");
                return 5;
            }
            CloseHandle(child.Thread);
            CloseHandle(child.Process);
            return 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ApplicationLog.Write("remote-mask", $"无法核验普通权限遮罩令牌（{ex.GetType().Name}）");
            return 5;
        }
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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags,
        IntPtr environment, string? currentDirectory, ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
