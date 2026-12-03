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
    private static readonly Version FirstHelper = ProtectedScheduledHelpers.MinimumVersion;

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
            var requestedMinimum = App.Config.Settings.DeliveryMode == AgentDeliveryMode.SystemTask &&
                Version.TryParse(BrokerInstall.ReadRequiredAgentVersion(AgentSync.SelfExe), out var scheduledMinimum)
                ? scheduledMinimum : null;
            using var image = OpenHelper(out string helper, out string failure, requestedMinimum);
            if (image == null) return Result(false, failure);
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

    internal static FileStream? OpenHelper(out string path, out string failure, Version? minimumVersion = null)
    {
        Version minimum = minimumVersion is { } requested && requested > FirstHelper ? requested : FirstHelper;
        // The engine installs the shared agent independently of the versioned development helper.
        string[] candidates = App.Config.Settings.DeliveryMode == AgentDeliveryMode.SystemTask
            ? [..ProtectedScheduledHelpers.InstalledCandidates(BrokerInstall.Root), BrokerInstall.AgentExe]
            : CloudUpdater.IsDevelopmentBuild
                ? [BgiSessionHelperBootstrap.InstalledHelper, BrokerInstall.AgentExe]
                : [BrokerInstall.AgentExe];
        Version? newestFound = null;
        bool unrecognizedFile = false;
        foreach (string candidate in candidates)
        {
            if (EngineComponentVersions.Read(candidate, EngineComponentVersions.AgentFile) is not { } version)
            {
                unrecognizedFile |= File.Exists(candidate);
                continue;
            }
            if (newestFound == null || version > newestFound) newestFound = version;
            if (version < minimum) continue;

            try
            {
                // Recheck the actual binary with the read handle held so an update cannot replace it before dispatch.
                var image = BgiSessionHelperBootstrap.HoldHelper(candidate, minimum);
                if (image == null) continue;
                path = candidate;
                failure = "";
                return image;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Try another installed candidate before registering any task or writing any request.
            }
        }

        path = "";
        failure = newestFound switch
        {
            { } found when found >= minimum => "已发现兼容的会话启动助手，但无法验证受保护的安装文件。请在设置中修复启动助手。",
            { } outdated => $"本机的会话启动助手为 {outdated}，需要 {minimum} 或更新版本。请在设置中更新启动助手。",
            null when unrecognizedFile => $"无法识别本机会话启动助手的文件版本。请在设置中修复启动助手，版本须为 {minimum} 或更新版本。",
            _ => $"本机缺少会话启动助手。请在设置中安装启动助手，版本须为 {minimum} 或更新版本。"
        };
        return null;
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
