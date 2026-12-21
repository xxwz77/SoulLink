using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

namespace SoulLink.Services;

// A process can begin exiting between enumeration and OpenProcess, before we have
// a handle to wait on. Only repeat the read-only scan, never the stop or update.
internal static class BgiUpdateProcessScan
{
    internal static List<T> Find<T>(string label, Func<T[]> snapshot, Func<T, int> pid,
        Func<T, (bool Matches, string? Error)> inspect, Func<T, bool> exited, CancellationToken ct)
        where T : class, IDisposable
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = snapshot();
            var matches = new List<T>();
            bool retry = false, complete = false;
            try
            {
                foreach (var candidate in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    (bool Matches, string? Error) evidence;
                    try { evidence = inspect(candidate); }
                    catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex))
                    {
                        if (attempt < 3) { retry = true; break; }
                        string detail = ex is Win32Exception win ? $"（系统错误 {win.NativeErrorCode}）" : "";
                        throw new InvalidOperationException($"无法读取 {label} 进程（PID {pid(candidate)}）的身份{detail}，请检查当前实例的权限。", ex);
                    }
                    if (evidence.Error != null)
                        throw new InvalidOperationException($"{label} PID {pid(candidate)} · {evidence.Error}。");
                    if (evidence.Matches) matches.Add(candidate);
                }
                if (!retry)
                {
                    matches.RemoveAll(p => exited(p));
                    ct.ThrowIfCancellationRequested();
                    complete = true;
                    return matches;
                }
            }
            finally
            {
                foreach (var candidate in candidates)
                    if (!complete || !matches.Contains(candidate)) candidate.Dispose();
            }
            // A fresh snapshot must prove absence or revalidate every live candidate.
            if (ct.WaitHandle.WaitOne(100 << attempt)) ct.ThrowIfCancellationRequested();
        }
    }

    internal static bool IsOriginalRunning(int originalPid, long originalStart,
        int currentPid, long currentStart, bool originalExited)
    {
        if (originalPid != currentPid || originalStart != currentStart)
            throw new InvalidOperationException("BetterGI 已被重新启动，无法继续关闭原进程，请重试更新。");
        return !originalExited;
    }
}
