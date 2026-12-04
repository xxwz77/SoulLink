using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq.Expressions;
using System.Reflection;
using SoulLink;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;

internal static class SessionStillCaptureCheck
{
    [STAThread]
    public static void Main()
    {
        _ = new System.Windows.Application();
        var config = new AppConfig();
        config.Settings.OnlyAutomationAccounts = true;
        config.Settings.WebAccessEnabled = false;
        config.Settings.RemoteControlAccountIds = [];
        config.Settings.RecordAccountIds = [];
        config.Accounts.Add(new Account { Id = "local-fixture", UserName = "local-fixture", RdpHost = "localhost" });
        config.Accounts.Add(new Account { Id = "remote-fixture", UserName = "remote-fixture", RdpHost = "remote.invalid" });
        typeof(App).GetProperty("Config", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, config);
        Assert(ModuleMessaging.ScreenshotTargets().Select(target => target.Id).SequenceEqual(["local-fixture"]),
            "a local screenshot target is available when web access, remote control and recording are off");
        Assert(ModuleMessaging.Targets().Length == 0,
            "the screenshot list grants no web control permission");
        RunTransfersAsync(CheckPixels()).GetAwaiter().GetResult();
    }

    private static byte[] CheckPixels()
    {
        const int width = 64, height = 32;
        byte[] rgbNoAlpha = new byte[width * height * 4];
        for (int i = 0; i < rgbNoAlpha.Length; i += 4)
        {
            rgbNoAlpha[i] = 45;
            rgbNoAlpha[i + 1] = 85;
            rgbNoAlpha[i + 2] = 175;
        }
        var colored = new StillCaptureImage.Pixels(rgbNoAlpha, width, height);
        byte[] onlyAlpha = new byte[rgbNoAlpha.Length];
        for (int i = 3; i < onlyAlpha.Length; i += 4) onlyAlpha[i] = 255;
        var blank = new StillCaptureImage.Pixels(onlyAlpha, width, height);
        var queue = new Queue<StillCaptureImage.Pixels>([default, blank, colored]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var recovered = StillCaptureImage.Capture(queue.Dequeue, null, () => true, 75, timeout.Token);
        using var stream = new MemoryStream(recovered.Jpeg!);
        using var image = new Bitmap(stream);
        var center = image.GetPixel(width / 2, height / 2);
        Assert(queue.Count == 0 && recovered.Status == StillCaptureStatus.Ready && image.Width == width && image.Height == height
            && Math.Abs(center.R - 175) < 6 && Math.Abs(center.G - 85) < 6 && Math.Abs(center.B - 45) < 6,
            "raw timeout and alpha-only first frame retry into visible opaque JPEG with unchanged RGB and dimensions");

        int reads = 0;
        var trulyBlank = StillCaptureImage.Capture(() => { reads++; return blank; }, () => blank, () => true, 75, timeout.Token);
        Assert(reads == 3 && trulyBlank is { Status: StillCaptureStatus.Blank, Jpeg: null },
            "truly blank RGB stays distinct from timeout and returns no JPEG after bounded attempts");
        int fallbackReads = 0;
        var unavailable = StillCaptureImage.Capture(() => default, null, () => true, 75, timeout.Token);
        var protectedFrame = StillCaptureImage.Capture(() => new(null, Status: StillCaptureStatus.Protected),
            () => { fallbackReads++; return colored; }, () => true, 75, timeout.Token);
        bool desktop = true;
        var changed = StillCaptureImage.Capture(() => { desktop = false; return colored; },
            () => { fallbackReads++; return colored; }, () => desktop, 75, timeout.Token);
        Assert(unavailable.Status == StillCaptureStatus.NoFrame && protectedFrame.Status == StillCaptureStatus.Protected
            && changed.Status == StillCaptureStatus.DesktopUnavailable && fallbackReads == 0,
            "masked content and desktop changes cannot reach the fallback or produce JPEG");

        byte[] sparse = new byte[rgbNoAlpha.Length];
        sparse[^4] = 1;
        var faint = new StillCaptureImage.Pixels(sparse, width, height);
        var erased = StillCaptureImage.Capture(() => faint, null, () => true, 75, timeout.Token);
        Assert(StillCaptureImage.HasColor(sparse) && erased is { Status: StillCaptureStatus.EncodedBlank, Jpeg: null },
            "a real isolated color discarded by even high-quality JPEG fails distinctly without delivering an all-black image");
        sparse[^4] = 255;
        sparse[^3] = 255;
        sparse[^2] = 255;
        var pixel = StillCaptureImage.Capture(() => faint, null, () => true, 75, timeout.Token);
        var dark = new byte[rgbNoAlpha.Length];
        for (int i = 0; i < dark.Length; i += 4) dark[i] = dark[i + 1] = dark[i + 2] = 5;
        var darkResult = StillCaptureImage.Capture(() => new(dark, width, height), null, () => true, 75, timeout.Token);
        using var darkStream = new MemoryStream(darkResult.Jpeg!);
        using var darkImage = new Bitmap(darkStream);
        Assert(pixel.Status == StillCaptureStatus.Ready && darkImage.GetPixel(10, 10).R is > 0 and < 10,
            "a sparse visible pixel and a genuinely dark image remain valid screenshots");
        return recovered.Jpeg!;
    }

    private static async Task RunTransfersAsync(byte[] syntheticJpeg)
    {
        Type protocol = typeof(ModuleMessaging).Assembly.GetType("SoulLink.Services.SessionStillCapture", true)!;
        Type resultType = typeof(ModuleMessaging).Assembly.GetType("SoulLink.Relay.StillCaptureImage+Result", true)!;
        Type statusType = typeof(ModuleMessaging).Assembly.GetType("SoulLink.Relay.StillCaptureStatus", true)!;
        MethodInfo reply = protocol.GetMethod("RespondAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo read = protocol.GetMethod("ReadFrameAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        Type captureType = typeof(Func<>).MakeGenericType(resultType);
        int frames = 0;
        bool permitted = true;
        bool desktopMatches = true;
        bool revokeAfterCapture = false;
        Action? exitDuringCapture = null;
        StillCaptureStatus captureStatus = StillCaptureStatus.Ready;
        Func<object> factory = () =>
        {
            frames++;
            if (revokeAfterCapture) Volatile.Write(ref permitted, false);
            exitDuringCapture?.Invoke();
            return Activator.CreateInstance(resultType, [Enum.Parse(statusType, captureStatus.ToString()),
                captureStatus == StillCaptureStatus.Ready ? syntheticJpeg : null, 64, 32])!;
        };
        Delegate capture = Expression.Lambda(captureType,
            Expression.Convert(Expression.Invoke(Expression.Constant(factory)), resultType)).Compile();

        async Task<object?> TransferAsync(bool expectRevocation, bool exitBeforeGrant = false, bool exitWhileCapturing = false,
            string? expectedFailure = null)
        {
            string name = "SoulLinkStillCheck-" + Guid.NewGuid().ToString("N");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            exitDuringCapture = exitWhileCapturing ? deadline.Cancel : null;
            using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var agent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var peer = host.WaitForConnectionAsync(deadline.Token);
            await agent.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await peer.ConfigureAwait(false);
            Task agentWork = (Task)reply.Invoke(null, [agent, (Func<bool>)(() => desktopMatches), capture, deadline.Token])!;
            Task hostWork = (Task)read.Invoke(null, [host, (Func<bool>)(() => Volatile.Read(ref permitted)), deadline.Token])!;
            try
            {
                await hostWork.ConfigureAwait(false);
                if (expectRevocation) throw new InvalidOperationException("a revoked grant returned pixels");
                if (expectedFailure != null) throw new InvalidOperationException("a capture failure returned pixels");
                return hostWork.GetType().GetProperty("Result")!.GetValue(hostWork);
            }
            catch (OperationCanceledException) when (expectRevocation)
            {
                host.Dispose();
                await deadline.CancelAsync().ConfigureAwait(false);
                return null;
            }
            catch (InvalidOperationException ex) when (expectedFailure != null && ex.Message.Contains(expectedFailure)) { return null; }
            finally
            {
                if (exitBeforeGrant) await deadline.CancelAsync().ConfigureAwait(false);
                try { await agentWork.ConfigureAwait(false); }
                catch (Exception ex) when (expectRevocation && ex is OperationCanceledException or IOException) { }
            }
        }

        object? result = await TransferAsync(expectRevocation: false).ConfigureAwait(false);
        Assert(result != null && frames == 1, "one request transfers exactly one in-memory JPEG");
        permitted = false;
        await TransferAsync(expectRevocation: true, exitBeforeGrant: true).ConfigureAwait(false);
        Assert(frames == 1, "revocation before the permit does not trigger capture");
        permitted = true;
        desktopMatches = false;
        result = await TransferAsync(expectRevocation: false, expectedFailure: "无法访问目标 Windows 桌面").ConfigureAwait(false);
        Assert(result == null && frames == 1, "a changed Windows desktop cannot provide a screenshot");
        desktopMatches = true;
        revokeAfterCapture = true;
        await TransferAsync(expectRevocation: true).ConfigureAwait(false);
        Assert(frames == 2, "permission is rechecked after the frame arrives and revoked pixels are withheld");
        revokeAfterCapture = false;
        permitted = true;
        await TransferAsync(expectRevocation: true, exitWhileCapturing: true).ConfigureAwait(false);
        Assert(frames == 3, "session lifetime cancellation closes the transfer without returning pixels");
        captureStatus = StillCaptureStatus.EncodedBlank;
        await TransferAsync(expectRevocation: false, expectedFailure: "JPEG 编码未保留").ConfigureAwait(false);
        Assert(frames == 4, "an explicitly empty encoded frame reports its reason through the private pipe without bytes");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
