using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SoulLink.Relay;

namespace SoulLink.Services;

public static class PrimarySessionRemote
{
    public const string AccountId = "primary-session";

    internal sealed record Target(string AccountId, int SessionId, int Pid, int Port, string Token, string UserName);

    private static readonly Lock Gate = new();
    private static Lease? _active;

    private sealed class Lease(Target target, CancellationToken accountLifetime) : IDisposable
    {
        internal Target Source { get; } = target;
        internal IDisposable? Watchdog { get; set; }
        internal bool DesktopReady { get; set; }

        internal bool Available() => ReferenceEquals(Volatile.Read(ref _active), this) &&
            !accountLifetime.IsCancellationRequested && HasNormalInputDesktop(Source.SessionId);

        internal void RefreshInput()
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_active, this)) return;
                bool available = Available();
                if (DesktopReady != available)
                {
                    DesktopReady = available;
                    SessionRecorder.SetRemoteControl(available);
                    if (!available) Revoke();
                }
                if (available) RelayAgent.ReleaseIdleWebInputs();
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_active, this)) return;
                Volatile.Write(ref _active, null);
                Watchdog?.Dispose();
                AgentWebServer.Stop();
                SessionRecorder.SetRemoteControl(false);
                Revoke();
            }
        }
    }

    public static IDisposable Enable()
    {
        var lifetime = RemoteLink.DesktopPluginAccountLifetime;
        if (lifetime.IsCancellationRequested)
            throw new InvalidOperationException("请先登录 SoulLink 服务器。");

        using var process = Process.GetCurrentProcess();
        int sessionId = process.SessionId;
        if (!Environment.UserInteractive || sessionId <= 0 || (uint)sessionId != WTSGetActiveConsoleSessionId())
            throw new InvalidOperationException("请在本机主会话中运行 SoulLink 后启用此模块。");

        lock (Gate)
        {
            if (_active != null || AgentWebServer.Port != 0)
                throw new InvalidOperationException("本机远控已在运行。");

            var settings = App.Config.Settings;
            SessionRecorder.UpdateCaptureMode(settings.CaptureMode, capturePrimaryDisplay: true);
            SessionRecorder.UpdateVideoParameters(settings.VideoBitrateKbps, settings.NvencPreset,
                settings.VbvBufferIncreasePercent, settings.StreamFps, settings.RecordFps);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            bool ready = HasNormalInputDesktop(sessionId);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int port = ReserveLoopbackPort();
                var lease = new Lease(new(AccountId, sessionId, Environment.ProcessId, port, token, SessionService.CurrentUser),
                    lifetime) { DesktopReady = ready };
                if (!AgentWebServer.StartLoopback(port, token, AccountId,
                    message => LogBus.Info("主会话远控", message), lease.Available)) continue;

                SessionRecorder.SetRemoteControl(ready);
                Volatile.Write(ref _active, lease);
                try
                {
                    lease.Watchdog = TickHub.RegisterBackground("主会话远控状态", 1, lease.RefreshInput);
                    return lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
            throw new InvalidOperationException("无法启动主会话远控本地监听。");
        }
    }

    internal static void UpdateCaptureMode(int mode)
    {
        // The primary desktop runs in this process, outside the account relay list.
        // Keep the selected mode while the input desktop is temporarily unavailable.
        lock (Gate)
        {
            if (_active != null) SessionRecorder.UpdateCaptureMode(mode, capturePrimaryDisplay: true);
        }
    }

    internal static Target? GetTarget()
    {
        var lease = Volatile.Read(ref _active);
        return lease?.Available() == true ? lease.Source : null;
    }

    internal static int? GetLocalScreenshotSession()
    {
        using var process = Process.GetCurrentProcess();
        int session = process.SessionId;
        return Environment.UserInteractive && session > 0 && HasNormalInputDesktop(session) ? session : null;
    }

    private static void Revoke()
    {
        AgentWebServer.RevokeLoopbackConnections();
        CloudSessionVideo.CloseViewers();
    }

    private static int ReserveLoopbackPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static bool HasNormalInputDesktop(int sessionId)
    {
        if ((uint)sessionId != WTSGetActiveConsoleSessionId()) return false;

        const int userObjectName = 2;
        const uint readDesktopObjects = 0x0001;
        IntPtr desktop = OpenInputDesktop(0, false, readDesktopObjects);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(32);
            return GetUserObjectInformationW(desktop, userObjectName, name, name.Capacity * sizeof(char), out _) &&
                string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(IntPtr obj, int index, StringBuilder info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
}
