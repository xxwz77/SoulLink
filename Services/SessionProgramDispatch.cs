using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class SessionProgramDispatch
{
    private static readonly Version FirstHelper = new(1, 0, 24);

    internal static SessionProgramLaunch.Request? Prepare(int sessionId, string expectedOwnerSid, string exe,
        string arguments, string workingDirectory, ProgramLaunchMode mode)
    {
        if (!Enum.IsDefined(mode) || SessionExplorer.InspectLoggedOn(sessionId) is not { } session ||
            !string.IsNullOrEmpty(expectedOwnerSid) && expectedOwnerSid != session.OwnerSid ||
            !SessionExplorer.TryNormalizePath(exe?.Trim().Trim('"'), out var path) ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
            !RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(path)!) || !File.Exists(path) ||
            arguments is { Length: > 24000 } || arguments?.Contains('\0') == true) return null;
        if (string.IsNullOrWhiteSpace(workingDirectory)) workingDirectory = Path.GetDirectoryName(path)!;
        if (!SessionExplorer.TryNormalizePath(workingDirectory, out var directory) || !Directory.Exists(directory) ||
            !RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(directory)!)) return null;
        return new(session, path, arguments ?? "", directory, mode == ProgramLaunchMode.HiddenBat);
    }

    internal static async Task<SystemLauncher.Result> RunAsync(SessionProgramLaunch.Request request,
        Func<bool> authorized, CancellationToken ct)
    {
        string route = request.HiddenBat ? "隐藏 BAT" : "资源管理器";
        var elapsed = Stopwatch.StartNew();
        SystemLauncher.Result Result(bool ok, string message) => new()
        {
            Ok = ok, Message = message, DispatchRoute = route, ElapsedMs = elapsed.ElapsedMilliseconds
        };
        var binding = request.Session;
        bool Current() => !ct.IsCancellationRequested && authorized() &&
            SessionExplorer.InspectLoggedOn(binding.SessionId) == binding;
        string key = Guid.NewGuid().ToString("N");
        string task = "SoulLink.DesktopLaunch." + key;
        bool registered = false, sent = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Current()) return Result(false, "启动前目标会话或授权已变化。");
            string helper = CloudUpdater.IsDevelopmentBuild ? BgiSessionHelperBootstrap.InstalledHelper :
                Path.Combine(BrokerInstall.Root, EngineComponentVersions.AgentFile);
            if (string.IsNullOrEmpty(helper) || EngineComponentVersions.Read(helper, EngineComponentVersions.AgentFile)
                is not { } version || version < FirstHelper) return Result(false, "目标会话需要 1.0.24 或更新版本的启动助手。");
            using var image = BgiSessionHelperBootstrap.HoldHelper(helper);
            if (image == null) return Result(false, "无法验证会话启动助手。");
            using var pipe = SessionExplorer.CreatePipe(SessionProgramLaunch.PipeName(key), binding.OwnerSid);
            string account = new SecurityIdentifier(binding.OwnerSid).Translate(typeof(NTAccount)).Value;
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(TimeSpan.FromSeconds(10));
            DateTime createdAfter = DateTime.UtcNow;
            string helperArgs = FormattableString.Invariant($"{SessionProgramLaunch.HelperArgument} {key} {Environment.ProcessId}");
            await Task.Run(() => BgiSessionHelperBootstrap.RegisterDesktopTask(task, helper, helperArgs,
                binding.SessionId, account, () => registered = true, () => !connect.IsCancellationRequested && Current(),
                "PT2M"), connect.Token).ConfigureAwait(false);
            if (!registered || !Current()) return Result(false, "启动前目标会话或授权已变化。");
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
                return Result(false, "无法验证会话启动助手的身份。");
            using var peer = BgiSessionHelperBootstrap.OpenPeer(pid, helper, binding, createdAfter, isWorker: false, runAsAdmin: false);
            if (peer == null || !Current()) return Result(false, "目标会话或启动助手已变化。");
            using var receipt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            receipt.CancelAfter(TimeSpan.FromSeconds(80));
            sent = true;
            await BgiQueuePipe.WriteAsync(pipe, request, receipt.Token).ConfigureAwait(false);
            var reply = await BgiQueuePipe.ReadAsync<SessionProgramLaunch.Reply>(pipe, receipt.Token).ConfigureAwait(false);
            return Result(reply.Ok, reply.Message);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or COMException or UnauthorizedAccessException or
            OperationCanceledException or SecurityException or ArgumentException or InvalidOperationException or
            JsonException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return Result(false, sent ? "启动已提交，未收到执行回执。请查看目标桌面。" : "无法连接目标会话的程序启动助手。");
        }
        finally
        {
            if (registered) await Task.Run(() => BgiSessionHelperBootstrap.DeleteTask(task)).ConfigureAwait(false);
        }
    }
}
