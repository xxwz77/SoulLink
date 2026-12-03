using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class SessionStillCapture
{
    internal const string Command = "capture-still-v1";
    internal const string AccountEnvironment = "SOULLINK_ACCOUNT_ID";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private const int MaxBytes = 8 * 1024 * 1024;
    private static int _capturing;

    internal sealed record Request(string Endpoint, string Account, int Session, string Sid, long LogonTime);
    internal sealed record Frame(byte[] Jpeg, int Width, int Height);
    private sealed record Header(int Length, int Width, int Height, StillCaptureStatus? Status = null);
    internal sealed class CaptureException(StillCaptureStatus status) : InvalidOperationException(FailureMessage(status))
    {
        internal bool WaitingForPixels => status is StillCaptureStatus.NoFrame or StillCaptureStatus.Blank or StillCaptureStatus.EncodedBlank;
    }

    internal static string FailureMessage(StillCaptureStatus status) => status switch
    {
        StillCaptureStatus.Blank => "目标 Windows 桌面持续返回全黑帧，未发送截图。",
        StillCaptureStatus.Protected => "目标 Windows 桌面的内容受保护，无法截图。",
        StillCaptureStatus.DesktopUnavailable => "无法访问目标 Windows 桌面，请确认会话已连接且解锁。",
        StillCaptureStatus.BackendUnavailable => "目标 Windows 桌面没有可用的受保护采集后端。",
        StillCaptureStatus.EncodedBlank => "JPEG 编码未保留桌面可见内容，未发送截图。",
        _ => "目标 Windows 桌面暂未返回可用的截图帧，请稍后重试。",
    };

    internal static string CreateEndpoint(string relayPipe) => relayPipe + "_still_" + Guid.NewGuid().ToString("N");

    internal static bool IsJpeg(byte[] jpeg) =>
        jpeg.Length is >= 4 and <= MaxBytes && jpeg[0] == 0xff && jpeg[1] == 0xd8
        && jpeg[^2] == 0xff && jpeg[^1] == 0xd9;

    internal static bool TryStart(string relayPipe, uint hostPid, Request request, CancellationToken relayLifetime)
    {
        string prefix = relayPipe + "_still_";
        if (relayLifetime.IsCancellationRequested || !IsLaunchHost(hostPid)
            || !string.Equals(request.Account, Environment.GetEnvironmentVariable(AccountEnvironment), StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.Account) || request.Session <= 0 || request.LogonTime <= 0
            || string.IsNullOrEmpty(request.Endpoint) || !request.Endpoint.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(request.Endpoint.AsSpan(prefix.Length), "N", out _)
            || Interlocked.CompareExchange(ref _capturing, 1, 0) != 0)
            return false;

        _ = Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(relayLifetime);
            deadline.CancelAfter(Limit);
            try
            {
                using var pipe = new NamedPipeClientStream(".", request.Endpoint, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
                await pipe.ConnectAsync(3000, deadline.Token).ConfigureAwait(false);
                if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != hostPid)
                    return;
                using var identity = WindowsIdentity.GetCurrent();
                using var process = Process.GetCurrentProcess();
                bool SameDesktop() => process.SessionId == request.Session && identity.User?.Value == request.Sid
                    && WtsSessionQuery.ReadIdentity(request.Session)?.LogonTime == request.LogonTime
                    && AgentSecurity.InputDesktopReady(request.Session);
                await RespondAsync(pipe, SameDesktop, () => SessionRecorder.CaptureStill(75, deadline.Token), deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException
                or TimeoutException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            finally { Volatile.Write(ref _capturing, 0); }
        });
        return true;
    }

    internal static bool IsLaunchHost(uint hostPid)
        => hostPid > 0 && uint.TryParse(Environment.GetEnvironmentVariable(ApplicationLog.AgentHostEnvironmentVariable),
            out uint configuredHost) && configuredHost == hostPid;

    internal static async Task RespondAsync(Stream pipe, Func<bool> authorizedDesktop,
        Func<StillCaptureImage.Result> capture, CancellationToken ct)
    {
        if (!await BgiQueuePipe.ReadAsync<bool>(pipe, ct).ConfigureAwait(false)) return;
        ct.ThrowIfCancellationRequested();
        var frame = authorizedDesktop() ? capture() : new(StillCaptureStatus.DesktopUnavailable);
        ct.ThrowIfCancellationRequested();
        bool sameDesktop = authorizedDesktop();
        if (frame is not { Status: StillCaptureStatus.Ready, Width: > 0, Height: > 0, Jpeg: { } jpeg } || !IsJpeg(jpeg) || !sameDesktop)
        {
            var status = !sameDesktop ? StillCaptureStatus.DesktopUnavailable
                : frame.Status == StillCaptureStatus.Ready ? StillCaptureStatus.NoFrame : frame.Status;
            await BgiQueuePipe.WriteAsync(pipe, new Header(0, 0, 0, status), ct).ConfigureAwait(false);
            return;
        }
        await BgiQueuePipe.WriteAsync(pipe, new Header(jpeg.Length, frame.Width, frame.Height), ct).ConfigureAwait(false);
        await pipe.WriteAsync(jpeg.AsMemory(), ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<Frame?> ReadFrameAsync(Stream pipe, Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized()) throw new OperationCanceledException("会话或截图授权已变更。");
        await BgiQueuePipe.WriteAsync(pipe, true, ct).ConfigureAwait(false);
        var header = await BgiQueuePipe.ReadAsync<Header>(pipe, ct).ConfigureAwait(false);
        if (!authorized()) throw new OperationCanceledException("会话或截图授权已变更。");
        if (header is { Length: 0, Width: 0, Height: 0 })
        {
            if (header.Status == null) return null;
            if (header.Status == StillCaptureStatus.Ready || !Enum.IsDefined(header.Status.Value))
                throw new InvalidDataException("代理返回了无效的截图状态。");
            throw new CaptureException(header.Status.Value);
        }
        if (header.Length is < 4 or > MaxBytes || header.Width <= 0 || header.Height <= 0 || header.Status != null)
            throw new InvalidDataException("代理返回了无效的截图。");
        var bytes = new byte[header.Length];
        await pipe.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!authorized()) throw new OperationCanceledException("会话或截图授权已变更。");
        if (!IsJpeg(bytes)) throw new InvalidDataException("代理返回了无效的 JPEG 截图。");
        return new Frame(bytes, header.Width, header.Height);
    }
}
