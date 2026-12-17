#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static partial class RelayAgent
{
    private static readonly string[] AttachmentSettings =
    [
        "SOULLINK_CAPTURE_DIR", "SOULLINK_WEB_PORT", "SOULLINK_WEB_REMOTE_PORT", "SOULLINK_WEB_TOKEN",
        "SOULLINK_WEB_ALLOW_NO_TOKEN", "SOULLINK_ACCOUNT_ID", "SOULLINK_REMOTE_CONTROL", "SOULLINK_SLIM_EDGE_POLICY",
        "SOULLINK_CAPTURE_MODE", "SOULLINK_STREAM_FPS", "SOULLINK_REC_FPS", "SOULLINK_VIDEO_BITRATE",
        "SOULLINK_NVENC_PRESET", "SOULLINK_VBV_INCREASE_PERCENT",
        ApplicationLog.AgentHostEnvironmentVariable, ApplicationLog.AgentRootEnvironmentVariable
    ];

    private static async Task<int> RunGuardAsync(string name, string proof)
    {
        using var process = Process.GetCurrentProcess();
        long? login = WtsSessionQuery.ReadIdentity(process.SessionId)?.LogonTime;
        if (login == null) return 5;
        using var control = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var lifetime = new CancellationTokenSource();
        Task attachment = Task.CompletedTask;
        try
        {
            await control.ConnectAsync(4000).ConfigureAwait(false);
            if (!BrokerProgramProtocol.TrustedBroker(control)) return 5;
            await BgiQueuePipe.WriteAsync(control, proof, lifetime.Token).ConfigureAwait(false);
            while (true)
            {
                var message = await BgiQueuePipe.ReadAsync<BrokerProgramProtocol.GuardMessage>(control, lifetime.Token)
                    .ConfigureAwait(false);
                if (message.LogonTime != login) return 5;
                string result = attachment.IsCompleted ? "idle" : "busy";
                if (attachment.IsFaulted) await attachment.ConfigureAwait(false);
                if (message.HostPid > 0 && attachment.IsCompleted)
                {
                    if (WtsSessionQuery.ReadIdentity(process.SessionId)?.LogonTime != login ||
                        AgentSecurity.Validate(process.SessionId, message.Nonce) != null) return 5;
                    attachment = Task.Run(() => ServeAttachment(message, lifetime.Token));
                    result = "attached";
                }
                await BgiQueuePipe.WriteAsync(control, result, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            Log("守护连接关闭 · " + e.GetType().Name);
            return 1;
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAny(attachment, Task.Delay(2500)).ConfigureAwait(false);
            ReleaseAllMouseButtons();
            ReleaseAllKeys();
        }
    }

    private static void ServeAttachment(BrokerProgramProtocol.GuardMessage message, CancellationToken ct)
    {
        using var host = Process.GetProcessById(message.HostPid);
        bool Matches(NamedPipeClientStream pipe) =>
            BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) && pid == message.HostPid &&
            !host.HasExited && host.StartTime.ToFileTimeUtc() == message.HostStarted;

        using var events = new NamedPipeClientStream(".", message.Pipe + "_Events", PipeDirection.Out, PipeOptions.Asynchronous);
        using var commands = new NamedPipeClientStream(".", message.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var stop = new ManualResetEventSlim();
        using var registration = ct.Register(() => { stop.Set(); commands.Dispose(); });
        try
        {
            events.Connect(3000);
            commands.Connect(3000);
            if (!Matches(events) || !Matches(commands)) throw new UnauthorizedAccessException();
            ct.ThrowIfCancellationRequested();
            _deploymentNonce = message.Nonce;
            foreach (string key in AttachmentSettings)
                Environment.SetEnvironmentVariable(key, message.Settings != null && message.Settings.TryGetValue(key, out var value)
                    ? value : null);
            ApplicationLog.ConfigureProcess("agent", useHostRoot: true);
            AgentEvents = new(128);
            _eventPipe = events;
            _eventWriter = new StreamWriter(events, new System.Text.UTF8Encoding(false), 4096, true) { AutoFlush = true };
            _eventSender = Task.Run(SendAgentEventsAsync);
            Volatile.Write(ref _verifiedLogReceiver, CanForwardApplicationLog(commands));
            ApplicationLog.AgentLineWrittenOutsideHost += ForwardApplicationLog;
            _hotkeys = new RelayHotkeyReceiver(SendHotkey, Log);
            ApplyStartupUserPolicy();
            StartIdleReleaseWatchdog();
            SessionRecorder.SetRemoteControl(Environment.GetEnvironmentVariable("SOULLINK_REMOTE_CONTROL") == "1");
            StartWebDirect();
            _traceRelaySw = Stopwatch.StartNew();
            Log("已核对守护代理的宿主命令通道和事件通道");
            ServePipe(commands, message.Pipe, stop);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException)
        {
            Log("宿主通道断开 · " + e.GetType().Name);
        }
        finally
        {
            ApplicationLog.AgentLineWrittenOutsideHost -= ForwardApplicationLog;
            Volatile.Write(ref _verifiedLogReceiver, false);
            _deploymentNonce = null;
            _hotkeys?.Dispose();
            _hotkeys = null;
            AgentWebServer.CloseRemoteConnections();
            AgentWebServer.Stop();
            ReleaseAllMouseButtons();
            ReleaseAllKeys();
            SessionRecorder.Shutdown();
            AgentEvents.CompleteAdding();
            events.Dispose();
            if (_eventSender != null && !_eventSender.Wait(1000)) throw new TimeoutException();
            _eventSender = null;
            _eventWriter = null;
            _eventPipe = null;
            foreach (string key in AttachmentSettings) Environment.SetEnvironmentVariable(key, null);
            Log("已释放宿主资源，等待重新认证");
        }
    }
}
