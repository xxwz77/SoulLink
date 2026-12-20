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
        internal BgiAssistantShutdown Assistant { get; } = new();

        internal void RequireCurrent(Target update, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            update.RequireAccess?.Invoke();
            var current = ResolveUpdateProcessTarget(update);
            if (current.Exe != target.Exe)
                throw new InvalidOperationException("更新期间 BetterGI 安装目录已变更，请重新确认后重试。");
            if (current.OwnerSid != target.OwnerSid || current.User != target.User)
                throw new InvalidOperationException("更新期间 Windows 账号身份已变更，请重新确认后重试。");
            if (current.SessionId != target.SessionId || (login != null && SessionExplorer.InspectLoggedOn(target.SessionId) != login))
                throw new InvalidOperationException("更新期间 Windows 登录会话已变更，请重新确认后重试。");
        }

        public void Dispose() => lease.Dispose();
    }

    private static UpdateInstallation LockUpdateInstallation(Target update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        update.RequireAccess?.Invoke();
        var target = ResolveUpdateProcessTarget(update);
        var login = target.SessionId > 0 ? SessionExplorer.InspectLoggedOn(target.SessionId) : null;
        if (target.SessionId > 0 && login == null)
            throw new InvalidOperationException("无法读取目标 Windows 会话的登录身份，登录可能已变化，请刷新后重试。");
        if (login != null && login.OwnerSid != target.OwnerSid)
            throw new InvalidOperationException("目标 Windows 会话属于其他账号，请核对账号与会话绑定。");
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
        throw new InvalidOperationException("同一 Windows 会话中有多个 BetterGI 进程使用此安装目录，请退出多余实例后重试。");
    }

    private static List<Process> FindUpdateProcesses(BgiEditorRuntime.Target target, string name, string? exactPath)
    {
        var matches = new List<Process>();
        if (target.SessionId <= 0 && exactPath == null) return matches;
        var candidates = Process.GetProcessesByName(name);
        string label = name == BgiProcessName ? "BetterGI" : "茶包助手";
        try
        {
            foreach (var process in candidates)
            {
                (bool Matches, string? Error) evidence;
                try
                {
                    // Skip unrelated sessions before requesting a handle, then verify again under the handle.
                    if (exactPath == null && process.SessionId != target.SessionId) continue;
                    if (!BgiProcessProbe.TryRead(process, handle =>
                    {
                        if (exactPath == null && BgiProcessProbe.ReadSessionId(process.Id) != target.SessionId)
                            return (false, null);
                        string image = BgiProcessProbe.ReadImage(handle);
                        if (!BgiEditorRuntime.Equal(Path.GetFileName(image), name + ".exe") ||
                            (exactPath != null && !BgiEditorRuntime.Equal(BgiPathResolver.Normalize(image), exactPath)))
                            return (false, null);
                        var identity = BrokerSecurity.InspectProcess(process.Id);
                        if (identity.SessionId == target.SessionId && identity.Sid == target.OwnerSid)
                        {
                            _ = process.SafeHandle;
                            return (true, null);
                        }
                        if (string.IsNullOrEmpty(identity.Sid)) return (false, "无法读取进程所属的 Windows 账号");
                        if (exactPath == null) return (false, null);
                        return (false, identity.Sid != target.OwnerSid ? "同一安装目录的进程由其他 Windows 账号运行" : "同一安装目录的进程在其他 Windows 会话运行");
                    }, out evidence)) continue;
                }
                catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex))
                {
                    throw new InvalidOperationException($"无法读取 {label} 进程（PID {process.Id}）的身份，请检查当前实例的权限。", ex);
                }
                if (evidence.Error is { } error)
                    throw new InvalidOperationException($"{label} PID {process.Id} · {error}。");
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

    private static Task CloseUpdateAssistantAsync(Target update, UpdateInstallation installation,
        Action<string> log, bool settle, CancellationToken ct) =>
        installation.Assistant.CloseAsync(
            () => FindUpdateProcesses(installation.Target, TeaBagProcessName, exactPath: null),
            () => installation.RequireCurrent(update, ct), StopAssistantProcessAsync,
            text => log("│ [" + update.UserName + "] " + text), settle, ct);

    private static async Task StopAssistantProcessAsync(Process process, CancellationToken ct)
    {
        if (BgiProcessProbe.HasExited(process)) return;
        ct.ThrowIfCancellationRequested();
        try
        {
            process.Kill();
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex))
        {
            // Windows can reject TerminateProcess while a concurrent shutdown is still completing.
            // Only the original, pinned process handle can prove that this race is harmless.
            if (!BgiProcessProbe.HasExited(process)) await Task.Delay(250, ct).ConfigureAwait(false);
            if (BgiProcessProbe.HasExited(process)) return;
            string reason = ex is Win32Exception { NativeErrorCode: 5 } ? "访问被拒绝，请检查当前实例的权限" : ex.Message;
            throw new BgiAssistantShutdown.StopFailed($"无法关闭茶包助手 PID {process.Id}，{reason}。", ex);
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
