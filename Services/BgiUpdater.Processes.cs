using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Relay;

namespace SoulLink.Services;

public static partial class BgiUpdater
{
    private sealed class UpdateInstallation(BgiEditorRuntime.Target target, SessionExplorer.Binding? login, FileStream lease)
        : IDisposable
    {
        internal BgiEditorRuntime.Target Target => target;
        internal string Directory { get; } = Path.GetDirectoryName(target.Exe)!;

        internal void RequireCurrent(Target update, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            update.RequireAccess?.Invoke();
            if (ResolveUpdateProcessTarget(update) != target ||
                (login != null && SessionExplorer.InspectLoggedOn(target.SessionId) != login))
                throw new InvalidOperationException("更新目标的账号、会话或安装目录已变更，请重新确认后重试。");
        }

        public void Dispose() => lease.Dispose();
    }

    private static UpdateInstallation LockUpdateInstallation(Target update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        update.RequireAccess?.Invoke();
        var target = ResolveUpdateProcessTarget(update);
        var login = target.SessionId > 0 ? SessionExplorer.InspectLoggedOn(target.SessionId) : null;
        if (target.SessionId > 0 && login?.OwnerSid != target.OwnerSid) throw BgiEditorRuntime.Unknown();
        string lockPath = Path.Combine(Path.GetDirectoryName(target.Exe)!, ".soullink-bgi-update.lock");
        RequireUnlinkedUpdateEntry(lockPath);
        FileStream lease;
        try
        {
            lease = new FileStream(lockPath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法锁定该账号的 BetterGI 安装目录，请确认没有其他更新并检查目录权限。", ex);
        }
        return new UpdateInstallation(target, login, lease);
    }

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
        if (target.SessionId <= 0 && exactPath == null) return matches;
        var candidates = Process.GetProcessesByName(name);
        try
        {
            foreach (var process in candidates)
            {
                if (!BgiProcessProbe.TryRead(process, handle =>
                {
                    if (exactPath == null && BgiProcessProbe.ReadSessionId(process.Id) != target.SessionId)
                        return (Matches: false, Unknown: false);
                    string image = BgiProcessProbe.ReadImage(handle);
                    if (!BgiEditorRuntime.Equal(Path.GetFileName(image), name + ".exe") ||
                        (exactPath != null && !BgiEditorRuntime.Equal(BgiPathResolver.Normalize(image), exactPath)))
                        return (Matches: false, Unknown: false);
                    var identity = BrokerSecurity.InspectProcess(process.Id);
                    bool verified = identity.SessionId == target.SessionId && identity.Sid == target.OwnerSid;
                    if (verified) _ = process.SafeHandle;
                    return (Matches: verified, Unknown: !verified && (exactPath != null || string.IsNullOrEmpty(identity.Sid)));
                }, out var evidence)) continue;
                if (evidence.Unknown) throw BgiEditorRuntime.Unknown();
                if (evidence.Matches) matches.Add(process);
            }
            matches.RemoveAll(BgiProcessProbe.HasExited);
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
                if (BgiProcessProbe.HasExited(process)) continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) && BgiProcessProbe.HasExited(process)) { }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException ||
                    ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException("无法关闭目标账号的茶包助手 PID " + process.Id + "。", ex);
                }
            }
            requireTarget();
            EnsureUpdateAssistantClosed(target);
            log("已确认茶包助手退出（" + assistants.Count + " 个进程）");
        }
        finally
        {
            foreach (var process in assistants) process.Dispose();
        }
    }

    private static void EnsureUpdateAssistantClosed(BgiEditorRuntime.Target target)
    {
        var remaining = FindUpdateProcesses(target, TeaBagProcessName, exactPath: null);
        foreach (var process in remaining) process.Dispose();
        if (remaining.Count > 0)
            throw new InvalidOperationException("目标账号的茶包助手仍在运行，请退出后重新更新。");
    }
}
