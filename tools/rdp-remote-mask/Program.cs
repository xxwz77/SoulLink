using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.RdpRemoteMask;

internal static class Program
{
    internal const int LeaseMilliseconds = 4500;
    private const string PipeV2Prefix = "SoulLink.Rdp.RemoteMask.v2.";
    private const byte Stop = 0, Renew = 1, Visible = 1, Unavailable = 2, Hidden = 3, Hello = 4, RenewFrontend = 5;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is not ["--pipe", var pipeName, "--host-pid", var host] ||
            !ValidPipeName(pipeName) ||
            !uint.TryParse(host, NumberStyles.None, CultureInfo.InvariantCulture, out uint hostPid) ||
            hostPid == 0)
            return 2;

        string directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (Path.GetFileName(directory).Equals("tools", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(directory) is { } installation)
            ApplicationLog.Configure(installation);
        else if (Path.GetDirectoryName(directory) is { } moduleDirectory &&
                 Path.GetFileName(moduleDirectory).Equals("FreeRdp", StringComparison.OrdinalIgnoreCase))
            ApplicationLog.Configure(moduleDirectory);
        ApplicationLog.ConfigureProcess("rdp");
        ApplicationConfiguration.Initialize();
        using var lifetime = new CancellationTokenSource();
        using var context = new ApplicationContext();
        using var window = new MaskWindow();
        if (!window.Ready)
        {
            ApplicationLog.Write("remote-mask", "Windows 窗口追踪初始化失败");
            return 1;
        }

        var connection = Task.Run(() => RunAsync(pipeName, hostPid, window, context, lifetime.Token));
        Application.Run(context);
        lifetime.Cancel();
        return connection.GetAwaiter().GetResult();
    }

    private static bool ValidPipeName(string name)
    {
        if (name.Length is < 16 or > 128) return false;
        foreach (char character in name)
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))
                return false;
        return true;
    }

    internal static async Task<int> RunAsync(string pipeName, uint hostPid, MaskWindow window,
        ApplicationContext context, CancellationToken lifetime)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName,
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(LeaseMilliseconds, lifetime).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actualHost) || actualHost != hostPid)
            {
                ApplicationLog.Write("remote-mask", "宿主管道身份不匹配");
                return 5;
            }

            bool version2 = pipeName.StartsWith(PipeV2Prefix, StringComparison.Ordinal);
            if (version2) UseHostLogDirectory(actualHost);
            bool negotiated = !version2;
            bool styleAllowed = version2;
            byte[] buffer = new byte[10];
            var command = buffer.AsMemory(0, 1);
            long expiresAt = Environment.TickCount64 + LeaseMilliseconds;
            while (!lifetime.IsCancellationRequested)
            {
                int received;
                using (var read = Until(expiresAt, lifetime))
                    received = await pipe.ReadAsync(command, read.Token).ConfigureAwait(false);
                if (received == 0) return 0;
                if (buffer[0] == Stop)
                {
                    if (version2)
                    {
                        using var stop = Until(Environment.TickCount64 + 2000, lifetime);
                        bool hidden = await window.InvokeAsync(window.Stop, stop.Token).ConfigureAwait(false);
                        buffer[0] = hidden ? Hidden : Unavailable;
                        await pipe.WriteAsync(command, stop.Token).ConfigureAwait(false);
                    }
                    return 0;
                }
                if (buffer[0] == Hello && !negotiated)
                {
                    using var hello = Until(expiresAt, lifetime);
                    await pipe.WriteAsync(command, hello.Token).ConfigureAwait(false);
                    negotiated = true;
                    continue;
                }
                if (buffer[0] is (RdpMaskAppearance.Configure or RdpMaskAppearance.LegacyConfigure) && negotiated && styleAllowed)
                {
                    using var styleTimeout = Until(expiresAt, lifetime);
                    var style = await RdpMaskAppearance.ReadAsync(pipe, styleTimeout.Token,
                        legacy: buffer[0] == RdpMaskAppearance.LegacyConfigure).ConfigureAwait(false);
                    await window.InvokeAsync(() => window.ApplyAppearance(style), styleTimeout.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(command, styleTimeout.Token).ConfigureAwait(false);
                    styleAllowed = false;
                    continue;
                }
                if (buffer[0] is not (Renew or RenewFrontend) || !negotiated)
                {
                    ApplicationLog.Write("remote-mask", "收到不支持的遮罩指令，结束");
                    return 2;
                }

                expiresAt = Environment.TickCount64 + LeaseMilliseconds;
                styleAllowed = false;
                long lease = expiresAt;
                using var update = Until(lease, lifetime);
                bool frontendOnly = buffer[0] == RenewFrontend;
                var marker = await window.InvokeAsync(() => window.Renew(lease, frontendOnly), update.Token).ConfigureAwait(false);
                buffer[0] = marker is null ? Unavailable : Visible;
                int responseSize = 1;
                if (version2 && marker is { } visible)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), visible.X);
                    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(5), visible.Y);
                    buffer[9] = visible.Nonce;
                    responseSize = buffer.Length;
                }
                await pipe.WriteAsync(buffer.AsMemory(0, responseSize), update.Token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested)
                ApplicationLog.Write("remote-mask", "宿主租约未续期，结束");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            ApplicationLog.Write("remote-mask", "宿主连接已结束（" + ex.GetType().Name + "）");
            return 1;
        }
        finally
        {
            try
            {
                window.BeginInvoke(() =>
                {
                    window.Stop();
                    context.ExitThread();
                });
            }
            catch (InvalidOperationException)
            {
                // The desktop message loop has already closed.
            }
        }
    }

    private static void UseHostLogDirectory(uint pid)
    {
        const uint queryLimitedInformation = 0x1000;
        using var host = OpenProcess(queryLimitedInformation, false, pid);
        if (host.IsInvalid) return;
        var image = new StringBuilder(32768);
        int length = image.Capacity;
        if (QueryFullProcessImageNameW(host, 0, image, ref length)
            && Path.GetDirectoryName(image.ToString()) is { } directory
            && File.Exists(Path.Combine(directory, ".soullink-dev")))
            ApplicationLog.Configure(directory);
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags,
        StringBuilder image, ref int length);

    private static CancellationTokenSource Until(long deadline, CancellationToken lifetime)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter((int)Math.Max(0, deadline - Environment.TickCount64));
        return timeout;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
