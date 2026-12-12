using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SoulLink.Services;
using Reply = SoulLink.Services.RelayClient.RelayResponse;

// Exercise the real JSON commands and recorder without opening a desktop, service or live relay.
const BindingFlags S = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
const BindingFlags I = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
var assembly = args.Length == 1 ? Assembly.LoadFrom(args[0]) : typeof(RelayClient).Assembly;
var recorder = assembly.GetType("SoulLink.Relay.SessionRecorder", true)!;
var frameType = recorder.GetNestedType("VideoFrame", I)!;
var agent = assembly.GetType("SoulLink.Relay.RelayAgent", true)!;
var request = agent.GetNestedType("Request", I)!;
var jobType = agent.GetNestedType("RecordingJobs", I)!;
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
using var jobs = (IDisposable)Activator.CreateInstance(jobType, I, null, [lifetime.Token], null)!;
using var process = Process.GetCurrentProcess();
int sid = process.SessionId;
var dir = Directory.CreateTempSubdirectory("sl-recording-");
Environment.SetEnvironmentVariable("SOULLINK_CAPTURE_DIR", dir.FullName);
void Check(bool ok, string test)
{
    if (!ok) throw new InvalidOperationException(test);
    Console.WriteLine("PASS  " + test);
}
object? Invoke(string name, params object[] args) => recorder.GetMethod(name, S)!.Invoke(null, args);
void Set(string name, object value) => recorder.GetField(name, S)!.SetValue(null, value);
void Add(DateTime at, byte[] data, int keep = 5, bool key = true)
{
    var frame = Activator.CreateInstance(frameType)!;
    frameType.GetField("At")!.SetValue(frame, at);
    frameType.GetField("KeyFrame")!.SetValue(frame, key);
    frameType.GetField("Nal")!.SetValue(frame, data);
    lock (recorder.GetField("Gate", S)!.GetValue(null)!)
        Invoke("PublishHistory", frame, 5, keep, 0, 0L);
}
Reply Dispatch(object payload)
{
    var req = JsonSerializer.Deserialize(JsonSerializer.Serialize(payload), request);
    object response = jobType.GetMethod("Handle", I)!.Invoke(jobs, [req])!;
    return JsonSerializer.Deserialize<Reply>(JsonSerializer.Serialize(response))!;
}
bool cancelled = false;
Task<Reply?> Send(object payload, int timeout, CancellationToken ct, Func<bool>? authorize)
{
    ct.ThrowIfCancellationRequested();
    if (authorize?.Invoke() == false) return Task.FromResult<Reply?>(null);
    if (JsonSerializer.SerializeToElement(payload).GetProperty("Cmd").GetString() == "saveCancelV1") cancelled = true;
    return Task.FromResult<Reply?>(Dispatch(payload));
}
Task<Reply?> Run(int after, CancellationToken ct, bool modern = true,
    Func<object, int, CancellationToken, Func<bool>?, Task<Reply?>>? send = null, Func<bool>? allowed = null)
    => (Task<Reply?>)typeof(RelayClient).GetMethod("RequestRecordingAsync", S)!.Invoke(null,
        ["sample", "test", 1, after, sid, modern, send ?? Send, (Func<bool>)(() => true), allowed ?? (() => true), ct])!;

try
{
    // Alternate local writable GDI buffers and foreign snapshots without opening a display.
    var gdiType = assembly.GetType("SoulLink.Relay.BitBltCapture", true)!;
    using var gdi = (IDisposable)Activator.CreateInstance(gdiType, I, null, [true], null)!;
    byte[] NextBuffer() => (byte[])gdiType.GetMethod("GetWriteBuffer", I)!.Invoke(gdi, [16])!;
    var compare = assembly.GetType("SoulLink.Relay.CloudSessionVideo", true)!.GetMethod("IsRepeatedFrame", S)!;
    var local = NextBuffer();
    byte[] borrowed = Enumerable.Repeat((byte)42, 16).ToArray();
    compare.Invoke(null, [local, null, gdi, false]);
    compare.Invoke(null, [borrowed, local, gdi, false]);
    var own = NextBuffer();
    compare.Invoke(null, [own, borrowed, gdi, true]);
    var fresh = NextBuffer();
    Check(!ReferenceEquals(fresh, borrowed) && !ReferenceEquals(fresh, own) && ReferenceEquals(own, local),
        "GDI never recycles a shared frame or the current comparison buffer");

    Set("_recordRequested", true);
    Set("_sessionId", sid);
    Set("_width", 32);
    Set("_height", 32);
    DateTime now = DateTime.UtcNow;
    for (int i = 0; i <= 1000; i++) Add(now.AddMilliseconds(i * 10), [1, 2], 1);
    Check(((string)Invoke("StatusText")!).Contains("|frames=101|bytes=202|"), "rolling frame and byte totals");
    Invoke("ResetHistory", "test");
    Check(((string)Invoke("StatusText")!).Contains("|frames=0|bytes=0|"), "reset counters");
    Add(now, [1]);
    Add(now.AddSeconds(2), [2], key: false);
    Check((bool)Invoke("ConsumeKeyFrameRequest")!, "recording refreshes IDR even for infinite GOP encoders");
    Set("_recordRequested", false);
    Add(now.AddSeconds(4), [3], key: false);
    Check(!(bool)Invoke("ConsumeKeyFrameRequest")!, "viewer-only mode never requests periodic IDR");
    Set("_recordRequested", true);
    Invoke("ResetHistory", "test");
    var seed = Path.Combine(dir.FullName, "frame.h264");
    var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, CreateNoWindow = true };
    foreach (string arg in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=size=32x32",
        "-frames:v", "1", "-c:v", "libx264", "-f", "h264", seed }) start.ArgumentList.Add(arg);
    using (var ffmpeg = Process.Start(start)!) await ffmpeg.WaitForExitAsync(lifetime.Token);
    byte[] nal = File.ReadAllBytes(seed);
    now = DateTime.UtcNow;
    Add(now.AddSeconds(-3), nal);
    Add(now.AddMilliseconds(-1300), nal);
    Add(now.AddMilliseconds(-500), nal);
    var one = Run(1, lifetime.Token);
    var two = Run(1, lifetime.Token);
    Check(!one.IsCompleted && !two.IsCompleted && ((string)Invoke("StatusText")!).Contains("|frames=3|"),
        "acceptance returns immediately and status stays available");
    Add(now.AddMilliseconds(600), nal, 1);
    Add(now.AddSeconds(2), nal, 1);
    var results = await Task.WhenAll(one, two);
    Check(results.All(x => x is { Ok: true, RecordingPending: false, Count: 3 } &&
        File.Exists(Path.Combine(x.Info, "replay.mp4"))), "trigger-relative pre/post window survives eviction and skips late frames");
    Check(results[0]!.Info != results[1]!.Info, "concurrent exports never overwrite");
    var meta = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(results[0]!.Info, "meta.json")));
    Check(meta.GetProperty("firstFrameAt").GetDateTime() == now.AddMilliseconds(-1300) &&
        meta.GetProperty("lastFrameAt").GetDateTime() == now.AddMilliseconds(600), "IDR aligned start and fixed end");
    Invoke("ResetHistory", "test");
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    int checks = 0;
    var revoked = await Run(0, lifetime.Token, allowed: () => ++checks <= 2);
    Check(revoked?.Ok == false && cancelled && Directory.GetFiles(dir.FullName, "meta.json",
        SearchOption.AllDirectories).Length == 2, "revoked authorization before export cancels without disk writes");
    cancelled = false;
    var badId = await Run(0, lifetime.Token, send: (payload, timeout, ct, authorize) =>
        Task.FromResult<Reply?>(new() { Ok = true, RecordingId = Guid.NewGuid(), SessionId = sid }));
    Check(badId?.Ok == false, "mismatched receipt rejected");
    var interrupted = Guid.NewGuid();
    Dispatch(new { Cmd = "saveStartV1", X = 1, Delta = 300, RecordingId = interrupted });
    Add(DateTime.UtcNow, nal);
    Invoke("ResetHistory", "采集后端已切换");
    Reply switched;
    do
    {
        await Task.Delay(20, lifetime.Token);
        switched = Dispatch(new { Cmd = "saveStatusV1", RecordingId = interrupted });
    } while (switched.RecordingPending);
    Check(!switched.Ok && switched.Message.Contains("切换"), "capture generation change interrupts window");
    Add(DateTime.UtcNow.AddMilliseconds(-100), [0, 0, 0, 1, 0x65]);
    var failed = await Run(0, lifetime.Token);
    Check(failed is { Ok: false, Count: 1 } && File.Exists(Path.Combine(failed.Info, "replay.h264")) &&
        !File.Exists(Path.Combine(failed.Info, "replay.mp4")), "mux failure retains raw stream and reports failure");
    using (var stop = new CancellationTokenSource())
    {
        var pending = Run(300, stop.Token);
        stop.Cancel();
        try { await pending; throw new Exception("missing cancellation"); } catch (OperationCanceledException) { }
        Check(cancelled, "300 second request can be cancelled without waiting");
    }
    var job = Guid.NewGuid();
    var begin = Dispatch(new { Cmd = "saveStartV1", X = 1, Delta = 60, RecordingId = job });
    Invoke("Stop");
    Reply stopped;
    do
    {
        await Task.Delay(20, lifetime.Token);
        stopped = Dispatch(new { Cmd = "saveStatusV1", RecordingId = job });
    } while (stopped.RecordingPending);
    Check(begin.RecordingPending && !stopped.Ok && stopped.Message.Contains("停止"), "stop interrupts post-roll");
    bool legacySent = false;
    var legacy = Run(1, lifetime.Token, false, (payload, timeout, ct, authorized) =>
    {
        var req = JsonSerializer.SerializeToElement(payload);
        legacySent = req.GetProperty("X").GetInt32() == 2 && req.GetProperty("Delta").GetInt32() == 0;
        return Task.FromResult<Reply?>(new() { Ok = true });
    });
    Check(!legacySent && (await legacy)!.Ok && legacySent, "old agent receives combined window after host wait");
    Check((await Run(0, lifetime.Token, allowed: () => false))?.Ok == false, "authorization denied before dispatch");
}
finally
{
    lifetime.Cancel();
    dir.Delete(recursive: true);
}
