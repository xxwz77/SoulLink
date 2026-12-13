using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal static class UiMessageQuotaDiagnostics
{
    private const int ErrorNotEnoughQuota = 1816;
    private const int QuotaHResult = unchecked((int)0x80070718);
    private const uint PostedMessageTypes = 0x0108; // QS_POSTMESSAGE | QS_ALLPOSTMESSAGE
    private const uint GdiObjects = 0;
    private const uint UserObjects = 1;
    private const int SnapshotIntervalMs = 30_000;
    private static long _nextSnapshotAt;
    private static int _suppressed;

    // Called on the WPF UI thread. Log directly so diagnostics do not post more UI work.
    internal static bool TryLog(Exception exception)
    {
        for (Exception? error = exception; error != null; error = error.InnerException)
        {
            if (error is not Win32Exception { NativeErrorCode: ErrorNotEnoughQuota }
                && error.HResult != QuotaHResult) continue;

            long now = Environment.TickCount64;
            if (now < _nextSnapshotAt)
            {
                _suppressed++;
                return true;
            }

            _nextSnapshotAt = now + SnapshotIntervalMs;
            // The high word reports categories currently pending. Windows does not supply queue depth here.
            uint postedFlags = GetQueueStatus(PostedMessageTypes) >> 16;
            nint process = GetCurrentProcess();
            string handles = GetProcessHandleCount(process, out uint count) ? count.ToString() : "unavailable";
            ApplicationLog.WriteCritical("error",
                $"[UI] win32={ErrorNotEnoughQuota} thread={GetCurrentThreadId()} postedFlags=0x{postedFlags:X4} " +
                $"handles={handles} user={GetGuiResources(process, UserObjects)} gdi={GetGuiResources(process, GdiObjects)} " +
                $"repeated={_suppressed} method={error.TargetSite?.DeclaringType?.FullName}.{error.TargetSite?.Name}");
            _suppressed = 0;
            return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern uint GetQueueStatus(uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessHandleCount(nint process, out uint count);
}
