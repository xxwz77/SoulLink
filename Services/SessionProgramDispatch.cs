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
        string? CheckSession()
        {
            if (ct.IsCancellationRequested) return "启动操作已取消。";
            if (!authorized()) return "程序启动权限已变化。";
            return SessionExplorer.InspectLoggedOn(binding.SessionId) == binding ? null : "目标 Windows 登录会话已变化。";
        }
        string key = Guid.NewGuid().ToString("N");
        string task = "SoulLink.DesktopLaunch." + key;
        bool registered = false, sent = false;
        var rejection = BgiSessionHelperBootstrap.PeerRejection.None;
        try
        {
            if (CheckSession() is { } initialRejection) return Result(false, initialRejection);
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
                binding.SessionId, account, () => registered = true, () => !connect.IsCancellationRequested && CheckSession() == null,
                "PT2M"), connect.Token).ConfigureAwait(false);
            if (CheckSession() is { } registrationRejection) return Result(false, registrationRejection);
            if (!registered) return Result(false, "未能登记目标会话的程序启动助手。");
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
                return Result(false, "无法读取会话启动助手的进程标识。");
            using var peer = BgiSessionHelperBootstrap.OpenPeer(pid, helper, binding, createdAfter, isWorker: false,
                runAsAdmin: false, out rejection);
            if (peer == null) return Result(false, DescribeRejection(rejection));
            if (CheckSession() is { } dispatchRejection) return Result(false, dispatchRejection);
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
            return Result(false, sent ? "启动已提交，未收到执行回执。请查看目标桌面。" : DescribeRejection(rejection));
        }
        finally
        {
            if (registered) await Task.Run(() => BgiSessionHelperBootstrap.DeleteTask(task)).ConfigureAwait(false);
        }
    }

    private static string DescribeRejection(BgiSessionHelperBootstrap.PeerRejection reason) => reason switch
    {
        BgiSessionHelperBootstrap.PeerRejection.Process => "无法读取会话启动助手的进程信息。",
        BgiSessionHelperBootstrap.PeerRejection.StartTime => "会话启动助手的启动时间与本次请求不匹配。",
        BgiSessionHelperBootstrap.PeerRejection.Image => "会话启动助手的文件路径或保护权限校验未通过。",
        BgiSessionHelperBootstrap.PeerRejection.Identity => "无法核实会话启动助手的 Windows 用户与会话。",
        BgiSessionHelperBootstrap.PeerRejection.Exited => "会话启动助手已退出或无法确认仍在运行。",
        _ => "无法连接目标会话的程序启动助手。"
    };
}
