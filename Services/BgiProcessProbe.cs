using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class BgiProcessProbe
{
    private const uint QueryAndSynchronize = 0x1000 | 0x100000;
    private const int InvalidProcessId = 87;

    internal static bool TryRead<T>(Process candidate, Func<SafeProcessHandle, T> read, [MaybeNullWhen(false)] out T value)
    {
        value = default;
        // Hold a handle across image, session and owner checks so this PID cannot be recycled mid-probe.
        using var process = TryOpenLive(candidate.Id);
        if (process == null) return false;
        try { value = read(process); }
        catch (Exception ex) when (IsProcessReadError(ex) && Exited(process)) { return false; }
        return !Exited(process);
    }

    internal static SafeProcessHandle? TryOpenLive(int processId)
    {
        var process = OpenProcess(QueryAndSynchronize, false, processId);
        if (process.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            process.Dispose();
            if (error == InvalidProcessId) return null;
            throw new Win32Exception(error);
        }
        try
        {
            if (!Exited(process)) return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
        process.Dispose();
        return null;
    }

    internal static bool IsLiveInSession(int processId, int sessionId, long startedTicksUtc = 0)
    {
        using var process = TryOpenLive(processId);
        return process != null && MatchesLiveSession(process, processId, sessionId, startedTicksUtc);
    }

    internal static bool MatchesLiveSession(SafeProcessHandle process, int processId, int sessionId, long startedTicksUtc) =>
        ReadSessionId(processId) == sessionId &&
        (startedTicksUtc == 0 || ReadStartedTicks(process) == startedTicksUtc) && !Exited(process);

    internal static bool HasExited(Process selected) => Exited(selected.SafeHandle);

    internal static bool IsProcessReadError(Exception error) =>
        error is Win32Exception or InvalidOperationException or NotSupportedException;

    internal static string ReadImage(SafeProcessHandle process)
    {
        var path = new StringBuilder(32768);
        int length = path.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, path, ref length) || length <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return path.ToString();
    }

    internal static int ReadSessionId(int processId)
    {
        if (!ProcessIdToSessionId(processId, out int session)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return session;
    }

    internal static long ReadStartedTicks(SafeProcessHandle process)
    {
        if (!GetProcessTimes(process, out long creation, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return DateTime.FromFileTimeUtc(creation).Ticks;
    }

    internal static bool Exited(SafeProcessHandle process) => WaitForSingleObject(process, 0) switch
    {
        0 => true,
        258 => false,
        _ => throw new Win32Exception(Marshal.GetLastWin32Error()),
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
}
