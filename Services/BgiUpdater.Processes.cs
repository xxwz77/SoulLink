using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class BgiUpdater
{
    private static Process? InspectUpdateBgi(BgiEditorRuntime.Target target)
    {
        var matches = FindUpdateProcesses(target, BgiProcessName, target.Exe);
        if (matches.Count == 0) return null;
        if (matches.Count == 1) return matches[0];
        foreach (var process in matches) process.Dispose();
        throw BgiEditorRuntime.Unknown();
    }

    private static List<Process> FindUpdateProcesses(BgiEditorRuntime.Target target, string name, string? exactPath)
    {
        var matches = new List<Process>();
        if (target.SessionId <= 0) return matches;
        var candidates = Process.GetProcessesByName(name);
        try
        {
            foreach (var process in candidates)
            {
                try
                {
                    if (process.SessionId != target.SessionId || process.HasExited) continue;
                    // Keep the process handle open while verifying the PID's image and owner.
                    _ = process.SafeHandle;
                    string image = process.MainModule?.FileName ?? throw BgiEditorRuntime.Unknown();
                    if (!BgiEditorRuntime.Equal(Path.GetFileName(image), name + ".exe") ||
                        (exactPath != null && !BgiEditorRuntime.Equal(BgiPathResolver.Normalize(image), exactPath))) continue;
                    var identity = BrokerSecurity.InspectProcess(process.Id);
                    if (identity.SessionId == target.SessionId && identity.Sid == target.OwnerSid) matches.Add(process);
                    else if (exactPath != null) throw BgiEditorRuntime.Unknown();
                }
                catch (Exception ex) when ((ex is InvalidOperationException or Win32Exception) && process.HasExited) { }
            }
            return matches;
        }
        catch
        {
            matches.Clear();
            throw;
        }
        finally
        {
            foreach (var process in candidates)
                if (!matches.Contains(process)) process.Dispose();
        }
    }

    private static async Task CloseUpdateAssistantAsync(BgiEditorRuntime.Target target, Action requireTarget,
        Action<string> log, CancellationToken ct)
    {
        requireTarget();
        List<Process> assistants;
        try { assistants = FindUpdateProcesses(target, TeaBagProcessName, exactPath: null); }
        catch (Exception ex) when (ex is EditorFault or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            throw new InvalidOperationException("无法确认目标账号茶包助手的进程身份。", ex);
        }
        try
        {
            if (assistants.Count == 0)
            {
                log("茶包助手未运行，跳过关闭");
                return;
            }
            foreach (var process in assistants)
            {
                requireTarget();
                ct.ThrowIfCancellationRequested();
                if (process.HasExited) continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException ||
                    ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException("无法关闭目标账号的茶包助手 PID " + process.Id + "。", ex);
                }
            }
            log("已确认茶包助手退出（" + assistants.Count + " 个进程）");
        }
        finally
        {
            foreach (var process in assistants) process.Dispose();
        }
    }
}
