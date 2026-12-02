using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using SoulLink.Services;
using Vortice.MediaFoundation;

const int Width = 1280;
const int Height = 720;
const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
string outputDirectory = Path.GetFullPath(args.FirstOrDefault(arg => !arg.StartsWith('-')) ??
    Path.Combine(Path.GetTempPath(), "SoulLink-MfFrameLatencyCheck"));
bool forceSoftware = args.Contains("--software");
bool baseline = args.Contains("--baseline");
Directory.CreateDirectory(outputDirectory);
if (args.Contains("--workers"))
{
    await MfSyntheticWorkerCheck.RunAsync();
    return;
}
if (args.Contains("--release-compare"))
{
    CompareReleaseFrames();
    return;
}
if (args.Contains("--continuous"))
{
    CheckContinuousMotion();
    return;
}
if (args.Contains("--periodic-idr"))
{
    CheckContinuousMotion(periodicIdr: true);
    CheckContinuousMotion(periodicIdr: true, rebuild: true);
    return;
}

byte[] frame = new byte[Width * Height * 3 / 2];
frame.AsSpan(Width * Height).Fill(128);
foreach (int fps in new[] { 2, 15, 30 })
{
    using var encoder = new MfFrameEncoder(forceSoftware);
    Check(encoder.TryInitialize(Width, Height, fps, 4000, 0, 0), encoder.LastError);
    Check(baseline || encoder.Name.EndsWith(forceSoftware ? "-SW" : "-HW"), $"unexpected backend: {encoder.Name} {encoder.LastError}");
    var type = typeof(MfFrameEncoder);
    var take = type.GetMethod("TryTakeReadyOutput", Members)?.CreateDelegate<Func<byte[]?>>(encoder);
    var wait = type.GetMethod("WaitForOutputOrChange", Members)?.CreateDelegate<Func<WaitHandle, int, bool>>(encoder);
    var pending = type.GetProperty("HasPendingOutput", Members)?.GetMethod?.CreateDelegate<Func<bool>>(encoder);
    var packetTimestamp = type.GetProperty("LastOutputTimestampUs", Members)?.GetMethod?.CreateDelegate<Func<long>>(encoder);
    Check(baseline || (take != null && wait != null && pending != null), "tail output API is missing");

    string streamPath = Path.Combine(outputDirectory, $"capture-{fps}.h264");
    using var lifecycle = new AutoResetEvent(false);
    using var output = File.Create(streamPath);
    var clock = Stopwatch.StartNew();
    var submitTimings = new List<double>();
    var outputAges = new List<double>();
    var submitted = new Dictionary<long, double>();
    var timestamps = new List<long>();
    int packetCount = 0;
    int drained = 0;
    string vendor = "";
    var transform = (IMFTransform)type.GetField("_transform", Members)!.GetValue(encoder)!;
    using (var attributes = transform.Attributes)
    {
        try { vendor = attributes.GetString(TransformAttributeKeys.MftEnumHardwareVendorIdAttribute); }
        catch (SharpGen.Runtime.SharpGenException) { }
    }
    Console.WriteLine($"fps={fps} codec={encoder.Name} vendor={vendor} {encoder.HardwareStatus}");

    double warmAt = clock.Elapsed.TotalMilliseconds;
    for (int index = 0; index < 8; index++)
    {
        Submit((byte)(38 + index), $"warm-{index}");
        PumpUntil(warmAt + (index + 1) * 1000d / fps);
    }
    PumpUntil(clock.Elapsed.TotalMilliseconds + 700);
    Submit(162, "first-change-after-idle");
    PumpUntil(clock.Elapsed.TotalMilliseconds + 650);
    Console.WriteLine($"first-change-idle packets={packetCount} pending={pending?.Invoke()} status={encoder.HardwareStatus}");
    if (!baseline) Check(packetCount == 9 && pending?.Invoke() == false, "the first change needs another input");
    Submit(222, "final-input");
    PumpUntil(clock.Elapsed.TotalMilliseconds + 650);
    Console.WriteLine($"final-idle packets={packetCount} pending={pending?.Invoke()} status={encoder.HardwareStatus}");
    output.Dispose();

    byte[] decoded = DecodeFrameCrop(streamPath);
    byte[] luminance = Enumerable.Range(0, decoded.Length / 256).Select(i => decoded[i * 256 + 128]).ToArray();
    string[] pictureTypes = Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
        "frame=pict_type", "-of", "csv=p=0", streamPath).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim().Split(',')[0]).ToArray();
    Console.WriteLine($"SUMMARY fps={fps} packets={packetCount}/10 drained={drained} pending={pending?.Invoke()} " +
        $"submit-ms-p50={Percentile(submitTimings, .50):F3} p95={Percentile(submitTimings, .95):F3} " +
        $"output-age-ms-p50={Percentile(outputAges, .50):F3} p95={Percentile(outputAges, .95):F3} " +
        $"pictures={string.Concat(pictureTypes)} luminance={string.Join(',', luminance)}");
    if (!baseline)
    {
        Check(packetCount == 10 && pending?.Invoke() == false, "a tail packet remained after final submission");
        Check(timestamps.SequenceEqual(submitted.Keys), "packet timestamps do not follow the inputs which produced them");
        Check(pictureTypes.Length == 10 && pictureTypes[0] == "I" && pictureTypes.Contains("P") && !pictureTypes.Contains("B"), "invalid IDR/P order");
        Check(luminance.Length == 10 && luminance[8] is > 140 and < 200 && luminance[9] > 215, "decoded tail frames do not match the two submitted changes");
        Check(encoder.Name.EndsWith(forceSoftware ? "-SW" : "-HW"), $"backend changed while idle: {encoder.LastError}");
    }

    void Submit(byte signal, string stage)
    {
        frame.AsSpan(0, Width * Height).Fill(signal);
        int bar = signal * 7 % (Width - 123);
        for (int row = 0; row < Height; row++)
            frame.AsSpan(row * Width + bar, 90).Fill((byte)(255 - signal));
        double at = clock.Elapsed.TotalMilliseconds;
        long timestampUs = (long)(at * 1000);
        submitted.Add(timestampUs, at);
        byte[]? packet = encoder.EncodeNv12(frame, timestampUs);
        double elapsed = clock.Elapsed.TotalMilliseconds - at;
        submitTimings.Add(elapsed);
        Console.WriteLine($"submit={stage} expected={signal} packet={packet != null} ms={elapsed:F3}");
        if (packet != null) Publish(packet);
    }

    void PumpUntil(double deadline)
    {
        while (clock.Elapsed.TotalMilliseconds < deadline)
        {
            if (take?.Invoke() is { } packet)
            {
                drained++;
                Publish(packet);
                continue;
            }
            int remaining = Math.Max(1, (int)Math.Ceiling(deadline - clock.Elapsed.TotalMilliseconds));
            if (wait != null) wait(lifecycle, remaining);
            else lifecycle.WaitOne(remaining);
        }
    }

    void Publish(byte[] packet)
    {
        output.Write(packet);
        packetCount++;
        if (packetTimestamp == null) return;
        long timestamp = packetTimestamp();
        timestamps.Add(timestamp);
        if (submitted.TryGetValue(timestamp, out double at)) outputAges.Add(clock.Elapsed.TotalMilliseconds - at);
    }
}

static byte[] DecodeFrameCrop(string streamPath)
{
    string rawPath = Path.ChangeExtension(streamPath, ".gray");
    Run("ffmpeg", "-v", "error", "-threads", "1", "-f", "h264", "-i", streamPath, "-vf",
        "crop=16:16:8:8,format=gray", "-f", "rawvideo", "-y", rawPath);
    return File.ReadAllBytes(rawPath);
}

void CompareReleaseFrames()
{
    const int fps = 30;
    const int y = 112, size = 48;
    int[] positions = [80, 244, 408, 572, 736, 900];
    foreach (bool rebuild in new[] { false, true })
    {
        string mode = rebuild ? "rebuild" : "reuse";
        string streamPath = Path.Combine(outputDirectory, $"release-{mode}.h264");
        var data = new byte[Width * Height * 3 / 2];
        data.AsSpan(Width * Height).Fill(128);
        using var lifecycle = new AutoResetEvent(false);
        var clock = Stopwatch.StartNew();
        var timings = new List<double>();
        var encoder = CreateHardwareEncoder();
        try
        {
            using var output = File.Create(streamPath);
            foreach (int position in positions)
            {
                bool release = position != positions[0];
                data.AsSpan(0, Width * Height).Fill(38);
                for (int row = y; row < y + size; row++) data.AsSpan(row * Width + position, size).Fill(218);
                long began = Stopwatch.GetTimestamp();
                if (release && rebuild)
                {
                    encoder.Dispose();
                    encoder = CreateHardwareEncoder();
                }
                var take = typeof(MfFrameEncoder).GetMethod("TryTakeReadyOutput", Members)!.CreateDelegate<Func<byte[]?>>(encoder);
                var wait = typeof(MfFrameEncoder).GetMethod("WaitForOutputOrChange", Members)!.CreateDelegate<Func<WaitHandle, int, bool>>(encoder);
                byte[]? packet = encoder.EncodeNv12(data, (long)clock.Elapsed.TotalMicroseconds);
                while (packet == null && Stopwatch.GetElapsedTime(began).TotalMilliseconds < 3000)
                {
                    packet = take();
                    if (packet == null) wait(lifecycle, 300);
                }
                Check(packet != null, $"{mode} did not emit a decodable release frame");
                Check(encoder.Name.EndsWith("-HW"), $"{mode} unexpectedly left hardware encoding: {encoder.LastError}");
                if (release) timings.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                output.Write(packet!);
                Thread.Sleep(125);
            }
        }
        finally { encoder.Dispose(); }

        string rawPath = Path.ChangeExtension(streamPath, ".gray");
        Run("ffmpeg", "-v", "error", "-threads", "1", "-f", "h264", "-i", streamPath, "-vf",
            $"crop={Width}:16:0:{y + 16},format=gray", "-f", "rawvideo", "-y", rawPath);
        byte[] decoded = File.ReadAllBytes(rawPath);
        Check(decoded.Length == positions.Length * Width * 16, $"{mode} did not decode all icon positions");
        int[] decodedPositions = Enumerable.Range(0, positions.Length)
            .Select(frameIndex => Array.FindIndex(decoded, frameIndex * Width * 16 + 8 * Width, Width, level => level >= 190))
            .Select((index, frameIndex) => index - frameIndex * Width * 16 - 8 * Width).ToArray();
        Check(decodedPositions.Zip(positions).All(pair => Math.Abs(pair.First - pair.Second) <= 2), $"{mode} displayed a wrong icon position");
        string kinds = Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "frame=pict_type",
            "-of", "csv=p=0", streamPath).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Split(',')[0]).Aggregate(string.Concat);
        Check(kinds == (rebuild ? "IIIIII" : "IPPPPP"), $"unexpected {mode} frame sequence: {kinds}");
        Console.WriteLine($"RELEASE {mode} positions={string.Join(',', decodedPositions)} pictures={kinds} " +
            $"frame-ms={string.Join(',', timings.Select(ms => ms.ToString("F2", CultureInfo.InvariantCulture)))} " +
            $"median={Percentile(timings, .50):F2} max={timings.Max():F2}");
    }

    static MfFrameEncoder CreateHardwareEncoder()
    {
        var encoder = new MfFrameEncoder();
        if (encoder.TryInitialize(Width, Height, fps, 4000, 0, 0) && encoder.Name.EndsWith("-HW")) return encoder;
        string error = encoder.LastError;
        encoder.Dispose();
        throw new InvalidOperationException("Hardware MFT unavailable: " + error);
    }
}

void CheckContinuousMotion(bool periodicIdr = false, bool rebuild = false)
{
    const int fps = 30, warmFrames = 12, steadyFrames = 150;
    const int iconTop = 112, iconSize = 40, cropHeight = 16;
    using var initialEncoder = CreateEncoder();
    var encoder = initialEncoder;
    var encoderType = typeof(MfFrameEncoder);
    Func<byte[]?> take = null!;
    Func<WaitHandle, int, bool> wait = null!;
    Func<long> outputTimestamp = null!;
    Func<bool> accepted = null!;
    Func<bool> requestIdr = null!;
    BindEncoder();
    string mode = !periodicIdr ? "unrequested" : rebuild ? "rebuild" : "in-place";
    string streamPath = Path.Combine(outputDirectory, $"continuous-motion-{mode}.h264");
    using var lifecycle = new AutoResetEvent(false);
    using var output = File.Create(streamPath);
    var pixels = new byte[Width * Height * 3 / 2];
    pixels.AsSpan(Width * Height).Fill(128);
    var clock = Stopwatch.StartNew();
    var inputs = new Dictionary<long, int>();
    var inputTimes = new List<double>();
    var outputTimes = new List<double>();
    var outputOrder = new List<int>();
    var expectedPositions = new List<int>();
    var requestedAt = new Dictionary<int, double>();
    var requestedIdrMs = new List<double>();
    int steadyAccepted = 0;
    double current = 0;
    int frameCount = warmFrames + steadyFrames;

    for (int index = 0; index < frameCount; index++)
    {
        // Warm up the driver before starting the five-second, 30 Hz absolute schedule.
        if (index <= warmFrames) current = clock.Elapsed.TotalMilliseconds;
        Pump(current);
        if (periodicIdr && index - warmFrames is 51 or 111)
        {
            requestedAt.Add(index, clock.Elapsed.TotalMilliseconds);
            if (rebuild)
            {
                encoder.Dispose();
                encoder = CreateEncoder();
                BindEncoder();
            }
            else Check(requestIdr(), $"{encoder.Name} refused a native force-IDR request");
        }
        for (int row = 0; row < Height; row++)
            for (int column = 0; column < Width; column += 16)
                pixels.AsSpan(row * Width + column, 16).Fill((byte)(34 + (((row / 16) ^ (column / 16)) & 1) * 34));
        int pos = 64 + index * 7 % 1096;
        expectedPositions.Add(pos);
        for (int row = iconTop; row < iconTop + iconSize; row++)
            pixels.AsSpan(row * Width + pos, iconSize).Fill(218);

        double at = clock.Elapsed.TotalMilliseconds;
        long timestamp = (long)(at * 1000);
        inputs.Add(timestamp, index);
        var packet = encoder.EncodeNv12(pixels, timestamp);
        if (index >= warmFrames)
        {
            inputTimes.Add(at);
            if (accepted()) steadyAccepted++;
        }
        if (packet != null) Publish(packet);
        if (index < warmFrames) Pump(at + 1000d / fps);
        if (clock.Elapsed.TotalMilliseconds - current > 1000d / fps)
            current = clock.Elapsed.TotalMilliseconds;
        current += 1000d / fps;
    }
    Pump(clock.Elapsed.TotalMilliseconds + 500);
    output.Dispose();

    string rawPath = Path.ChangeExtension(streamPath, ".gray");
    Run("ffmpeg", "-v", "error", "-threads", "1", "-f", "h264", "-i", streamPath, "-vf",
        $"crop={Width}:{cropHeight}:0:{iconTop + 12},format=gray", "-f", "rawvideo", "-y", rawPath);
    byte[] decoded = File.ReadAllBytes(rawPath);
    int decodedCount = decoded.Length / (Width * cropHeight);
    int[] decodedPositions = Enumerable.Range(0, decodedCount)
        .Select(frameIndex => Array.FindIndex(decoded, frameIndex * Width * cropHeight + 8 * Width, Width, level => level >= 190))
        .Select((index, frameIndex) => index - frameIndex * Width * cropHeight - 8 * Width).ToArray();
    Check(decodedPositions.Length == frameCount && decodedPositions.Zip(expectedPositions).All(pair => Math.Abs(pair.First - pair.Second) <= 2),
        $"continuous motion had missing or reordered decoded frames ({decodedCount}/{frameCount})");
    Check(steadyAccepted == steadyFrames && outputOrder.SequenceEqual(Enumerable.Range(0, frameCount)),
        $"continuous motion lost a submitted frame ({steadyAccepted}/{steadyFrames})");
    Check(encoder.Name.EndsWith(forceSoftware ? "-SW" : "-HW"), $"continuous motion changed backend: {encoder.LastError}");
    if (periodicIdr)
        Check(requestedIdrMs.Count == requestedAt.Count, "a requested SPS/PPS/IDR did not arrive");
    var outputGaps = outputTimes.Skip(1).Zip(outputTimes, (next, previous) => next - previous).ToList();
    var inputGaps = inputTimes.Skip(1).Zip(inputTimes, (next, previous) => next - previous).ToList();
    double stableDuration = inputTimes[^1] - inputTimes[0];
    Console.WriteLine($"CONTINUOUS {mode} {encoder.HardwareStatus} stable-span-ms={stableDuration:F2} " +
        $"inputs={inputTimes.Count} accepted={steadyAccepted} packets={outputTimes.Count} decoded={decodedCount - warmFrames}");
    Console.WriteLine($"CONTINUOUS input-gap-ms p50={Percentile(inputGaps, .50):F2} p95={Percentile(inputGaps, .95):F2} max={inputGaps.Max():F2} " +
        $"output-gap-ms p50={Percentile(outputGaps, .50):F2} p95={Percentile(outputGaps, .95):F2} max={outputGaps.Max():F2} " +
        $"output-gaps-over-two-periods={outputGaps.Count(gap => gap > 2000d / fps)}");
    if (periodicIdr)
        Console.WriteLine($"CONTINUOUS {mode} requested SPS/PPS/IDR latency=" +
            string.Join(',', requestedIdrMs.Select(value => value.ToString("F2", CultureInfo.InvariantCulture))) + " ms");
    encoder.Dispose();

    MfFrameEncoder CreateEncoder()
    {
        var mft = new MfFrameEncoder(forceSoftware);
        if (mft.TryInitialize(Width, Height, fps, 4000, 0, 0) && mft.Name.EndsWith(forceSoftware ? "-SW" : "-HW")) return mft;
        string error = mft.LastError;
        mft.Dispose();
        throw new InvalidOperationException($"continuous MFT unavailable: {error}");
    }

    void BindEncoder()
    {
        take = encoderType.GetMethod("TryTakeReadyOutput", Members)!.CreateDelegate<Func<byte[]?>>(encoder);
        wait = encoderType.GetMethod("WaitForOutputOrChange", Members)!.CreateDelegate<Func<WaitHandle, int, bool>>(encoder);
        outputTimestamp = encoderType.GetProperty("LastOutputTimestampUs", Members)!.GetMethod!.CreateDelegate<Func<long>>(encoder);
        accepted = encoderType.GetProperty("LastInputWasAccepted", Members)!.GetMethod!.CreateDelegate<Func<bool>>(encoder);
        requestIdr = encoderType.GetMethod("TryRequestKeyFrame", Members)!.CreateDelegate<Func<bool>>(encoder);
    }

    void Pump(double deadline)
    {
        while (clock.Elapsed.TotalMilliseconds < deadline)
        {
            if (take() is { } packet)
            {
                Publish(packet);
                continue;
            }
            wait(lifecycle, Math.Max(1, (int)Math.Ceiling(deadline - clock.Elapsed.TotalMilliseconds)));
        }
    }

    void Publish(byte[] packet)
    {
        double now = clock.Elapsed.TotalMilliseconds;
        int index = inputs[outputTimestamp()];
        if (index >= warmFrames) outputTimes.Add(now);
        if (requestedAt.TryGetValue(index, out double request))
        {
            var recorder = encoderType.Assembly.GetType("SoulLink.Relay.SessionRecorder")!;
            var nals = (IEnumerable<(int Offset, int Length)>)recorder.GetMethod("Nals", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { packet })!;
            var types = nals.Where(nal => nal.Length > 0).Select(nal => packet[nal.Offset] & 0x1f).ToHashSet();
            Check(types.Contains(7) && types.Contains(8) && types.Contains(5), $"{encoder.Name} emitted no requested SPS/PPS/IDR on input {index}");
            requestedIdrMs.Add(now - request);
        }
        outputOrder.Add(index);
        output.Write(packet);
    }
}

static string Run(string fileName, params string[] arguments)
{
    var start = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true };
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Check(process.ExitCode == 0, $"{fileName} exited with {process.ExitCode.ToString(CultureInfo.InvariantCulture)}");
    return output;
}

static double Percentile(List<double> values, double fraction)
    => values.Count == 0 ? 0 : values.Order().ElementAt((int)Math.Ceiling(values.Count * fraction) - 1);

static void Check(bool condition, string failure)
{
    if (!condition) throw new InvalidOperationException(failure);
}
