using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using SoulLink.Services;

internal static class MfSyntheticWorkerCheck
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Assembly Agent = typeof(MfFrameEncoder).Assembly;
    private static readonly Type CaptureType = Agent.GetType("SoulLink.Relay.IScreenCapture", true)!;
    private static readonly Type Recorder = Agent.GetType("SoulLink.Relay.SessionRecorder", true)!;
    private static readonly Type Cloud = Agent.GetType("SoulLink.Relay.CloudSessionVideo", true)!;

    internal static async Task RunAsync()
    {
        CheckIgnoredKeyFrameRequest();
        Environment.SetEnvironmentVariable("SOULLINK_ENCODER_MODE", "2");
        Call(Recorder, "UpdateVideoParameters", 4000, 3, 0, 2, 2);
        Call(Recorder, "SetRemoteControl", true);
        await CheckCloudAsync();
        Call(Recorder, "SetRemoteControl", true);
        await CheckDirectAsync();
    }

    private static void CheckIgnoredKeyFrameRequest()
    {
        using var encoder = new MfFrameEncoder(softwareOnly: true);
        Require(encoder.TryInitialize(640, 480, 30, 4000, 0, 0), "software fixture encoder failed to initialize");
        var pixels = new byte[640 * 480 * 3 / 2];
        pixels.AsSpan().Fill(128);
        byte[]? earlierIdr = encoder.EncodeNv12(pixels, 0);
        pixels[640 * 240] = 220;
        byte[]? following = encoder.EncodeNv12(pixels, 33333);
        Require(IsKey(earlierIdr) && following is { Length: > 0 } && !IsKey(following), "software fixture lacks an IDR/P pair");

        Type type = typeof(MfFrameEncoder);
        Field(type, "_keyFrameRequestedAt").SetValue(encoder, Stopwatch.GetTimestamp());
        Field(type, "_outputsBeforeRequestedKeyFrame").SetValue(encoder, 1);
        CallInstance(type, encoder, "PrepareOutput", new object?[] { earlierIdr });
        Require((bool)type.GetProperty("KeyFrameRequestPending", Members)!.GetValue(encoder)!, "a queued old IDR fulfilled a later request");
        for (int index = 0; index < 3; index++)
        {
            Require(ReferenceEquals(following, CallInstance(type, encoder, "PrepareOutput", new object?[] { following })),
                "a driver that ignored the IDR request interrupted existing viewers' P chain");
        }
        var expired = type.GetProperty("KeyFrameRequestExpired", Members)!;
        Require((bool)expired.GetValue(encoder)!, "a driver that ignored the IDR request did not hit the three-frame deadline");
        Field(type, "_outputsWithoutRequestedKeyFrame").SetValue(encoder, 0);
        Field(type, "_keyFrameRequestedAt").SetValue(encoder, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        Require((bool)expired.GetValue(encoder)!, "a driver that returned no frame did not hit the wall-clock deadline");
        Console.WriteLine("PASS ignored native IDR request, old output, and bounded rebuild thresholds");
    }

    private static async Task CheckCloudAsync()
    {
        var source = NewCapture();
        Delegate factory = Expression.Lambda(typeof(Func<>).MakeGenericType(CaptureType),
            Expression.Constant(source, CaptureType)).Compile();
        object gate = Get(Cloud, "Gate");
        object viewers = Get(Cloud, "Viewers");
        object viewer = NewViewer();
        lock (gate)
        {
            CallInstance(viewers.GetType(), viewers, "Add", new[] { viewer });
            Set(Cloud, "_bitrate", 4000);
            Set(Cloud, "_requestedBitrate", 4000);
            Call(Cloud, "StartWorkerLocked", factory, false);
        }
        try
        {
            Require(IsKey(await ReadCloud(viewer)), "Cloud startup did not begin at an IDR");
            Require(Get(Cloud, "_diagnosticEncoder").Equals("MF-Frame-H264-HW"), "Cloud did not activate the hardware MFT");
            source.SetShade(170);
            Require(await ReadCloud(viewer) is { Length: > 0 } following && !IsKey(following), "Cloud did not continue with the following P frame");
            source.SetShade(184);
            Require((bool)Call(Cloud, "RequestKeyFrame")!, "Cloud rejected an active viewer's IDR request");
            Require(IsKey(await ReadCloud(viewer)), "Cloud did not publish the requested IDR");
            source.SetShade(200);
            Require((bool)Call(Cloud, "SetBitrate", 3500)!, "Cloud bitrate revision rejected");
            Require(IsKey(await ReadCloud(viewer)), "old Cloud output followed the bitrate reset");

            Thread beforeSwitch = (Thread)Get(Cloud, "_worker");
            source.SetShade(205);
            Call(Cloud, "CaptureModeChanged");
            Require(IsKey(await ReadCloud(viewer)), "a capture change must restart the same viewer on an IDR");
            Require(!ReferenceEquals(beforeSwitch, Get(Cloud, "_worker")), "capture mode change retained the old worker");
            Console.WriteLine("PASS Cloud capture switch retains viewer and restarts on IDR");

            object successor = NewViewer();
            Thread oldWorker;
            lock (gate)
            {
                oldWorker = (Thread)Get(Cloud, "_worker");
                Call(Cloud, "CloseViewers");
                CallInstance(viewers.GetType(), viewers, "Add", new[] { successor });
                source.SetShade(222);
            }
            Require(await ReadCloud(viewer) == null, "paused Cloud viewer still has output");
            Require(IsKey(await ReadCloud(successor)), "resumed Cloud viewer received previous-generation output");
            Require(!ReferenceEquals(oldWorker, Get(Cloud, "_worker")), "Cloud reused the paused worker generation");
            Console.WriteLine("PASS Cloud hardware IDR/P, bitrate revision, pause and rapid resume");
        }
        finally
        {
            var worker = Field(Cloud, "_worker").GetValue(null) as Thread;
            Call(Cloud, "CloseViewers");
            Require(worker == null || worker.Join(4000), "Cloud worker did not stop");
        }

        static object NewViewer() => Activator.CreateInstance(Cloud.GetNestedType("Viewer", Members)!, nonPublic: true)!;
        static async Task<byte[]?> ReadCloud(object viewer)
        {
            using var deadline = new CancellationTokenSource(4000);
            return await (Task<byte[]?>)CallInstance(viewer.GetType(), viewer, "ReadAsync", new object?[] { deadline.Token })!;
        }
    }

    private static async Task CheckDirectAsync()
    {
        var source = NewCapture();
        var worker = new Thread(() => Call(Recorder, "Loop")) { IsBackground = true };
        Set(Recorder, "_capture", source);
        Set(Recorder, "_captureMode", 1);     // Explicit backend keeps every capture on the supplied synthetic source.
        Set(Recorder, "_stopRequested", false);
        Set(Recorder, "_recordRequested", true);
        Set(Recorder, "_worker", worker);
        worker.Start();
        try
        {
            object?[] args = [0, null, null];
            Require((bool)Call(Recorder, "TrySubscribe", args)!, "direct subscription failed");
            int viewer = (int)args[0]!;
            byte[] first = args[1] as byte[] ?? await ReadDirect(viewer);
            Require(IsKey(first), "direct startup did not begin at an IDR");
            Require(Get(Recorder, "_healthEncoder").Equals("MF-Frame-H264-HW"), "direct did not activate the hardware MFT");
            source.SetShade(170);
            Set(Recorder, "_inputTriggerArmed", true);
            Type relay = Agent.GetType("SoulLink.Relay.RelayAgent", true)!;
            Type requestType = relay.GetNestedType("Request", BindingFlags.NonPublic)!;
            var release = Activator.CreateInstance(requestType)!;
            requestType.GetProperty("Cmd")!.SetValue(release, "releaseall");
            long beforeInput = Stopwatch.GetTimestamp();
            var reply = Call(relay, "ExecuteWeb", release)!;
            Require((bool)reply.GetType().GetProperty("Ok")!.GetValue(reply)!, "empty web input release failed");
            Require(!IsKey(await ReadDirect(viewer)), "direct had no P output after input");
            double inputMs = Stopwatch.GetElapsedTime(beforeInput).TotalMilliseconds;
            Require(inputMs < 490, $"urgent direct input waited for the 2 fps slot ({inputMs:F1} ms)");
            source.SetShade(184);
            Require((bool)Call(Recorder, "RequestKeyFrame")!, "direct rejected an active viewer's IDR request");
            Require(IsKey(await ReadDirect(viewer)), "direct did not publish the requested IDR");
            source.SetShade(222);
            Call(Recorder, "UpdateVideoParameters", 3500, 3, 0, 2, 2);
            Require(IsKey(await ReadDirect(viewer)), "old direct output followed the parameter update");
            Call(Recorder, "SetRemoteControl", false);
            Require(Call(Recorder, "ReadViewerFrame", viewer) == null, "paused direct viewer still has output");
            Console.WriteLine($"PASS direct hardware IDR/P, urgent input at 2 fps ({inputMs:F1} ms), parameter revision and pause");
        }
        finally
        {
            Call(Recorder, "Shutdown", 4000);
            Require(worker.Join(1000), "direct worker did not stop");
        }

        static async Task<byte[]> ReadDirect(int viewer)
        {
            long began = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(began).TotalSeconds < 4)
            {
                if (Call(Recorder, "ReadViewerFrame", viewer) is byte[] packet) return packet;
                await Task.Delay(2);
            }
            throw new TimeoutException("Direct hardware worker produced no synthetic packet");
        }
    }

    private static MfSyntheticCapture NewCapture() => (MfSyntheticCapture)DispatchProxy.Create(CaptureType, typeof(MfSyntheticCapture));
    private static bool IsKey(byte[]? packet) => packet is { Length: > 0 } && (bool)Call(Recorder, "IsKeyFrame", packet)!;
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Members)!;
    private static object Get(Type type, string name) => Field(type, name).GetValue(null)!;
    private static void Set(Type type, string name, object value) => Field(type, name).SetValue(null, value);
    private static object? Call(Type type, string name, params object?[] args) => CallInstance(type, null, name, args);
    private static object? CallInstance(Type type, object? instance, string name, object?[] args) => type.GetMethod(name, Members)!.Invoke(instance, args);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

public class MfSyntheticCapture : DispatchProxy
{
    private const int Width = 1280;
    private const int Height = 720;
    private byte[] _pixels = MakePixels(28);
    internal void SetShade(byte value) => Volatile.Write(ref _pixels, MakePixels(value));

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "CaptureBgra": args![0] = Width; args[1] = Height; return Volatile.Read(ref _pixels);
            case "get_Name": return "Synthetic";
            case "get_FrameSequence": return 0L;
            case "Dispose": return null;
            default: throw new InvalidOperationException("Unexpected capture call: " + method.Name);
        }
    }

    private static byte[] MakePixels(byte value)
    {
        var pixels = new byte[Width * Height * 4];
        pixels.AsSpan().Fill(value);
        return pixels;
    }
}
