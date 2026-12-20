using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SoulLink.Models;
using SoulLink.Services;
using RecordingSnapshot = SoulLink.Relay.RecordingSnapshot;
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
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
using var jobs = (IDisposable)Activator.CreateInstance(jobType, I, null, [lifetime.Token], null)!;
using var process = Process.GetCurrentProcess();
int sid = process.SessionId;
var dir = Directory.CreateTempSubdirectory("sl-recording-");
Environment.SetEnvironmentVariable("SOULLINK_CAPTURE_DIR", dir.FullName);
Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", Path.Combine(dir.FullName, "data"));
Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(dir.FullName, "data", "config.json"));
Environment.SetEnvironmentVariable("SOULLINK_INPUT_TRACE", null);
void Check(bool ok, string test)
{
    if (!ok) throw new InvalidOperationException(test);
    Console.WriteLine("PASS  " + test);
}
object? Invoke(string name, params object[] args) => recorder.GetMethod(name, S)!.Invoke(null, args);
void Set(string name, object value) => recorder.GetField(name, S)!.SetValue(null, value);
object gate = recorder.GetField("Gate", S)!.GetValue(null)!;
void Reset(string reason = "test")
{
    lock (gate) Invoke("ResetHistory", reason);
}
async Task WaitForWriters(CancellationToken ct)
{
    var pending = (System.Collections.ICollection)recorder.GetField("PendingRecordings", S)!.GetValue(null)!;
    while (true)
    {
        lock (gate) if (pending.Count == 0) return;
        await Task.Delay(25, ct);
    }
}
void Add(DateTime at, byte[] data, int keep = 5, bool key = true)
{
    var frame = Activator.CreateInstance(frameType)!;
    frameType.GetField("At")!.SetValue(frame, at);
    frameType.GetField("KeyFrame")!.SetValue(frame, key);
    frameType.GetField("Nal")!.SetValue(frame, data);
    lock (gate)
        Invoke("PublishHistory", frame, 5, keep, 0, 0L);
}
Reply Dispatch(object payload)
{
    var req = JsonSerializer.Deserialize(JsonSerializer.Serialize(payload), request);
    lock (jobs) // The real command channel has one reader, even with multiple pending exports.
    {
        object response = jobType.GetMethod("Handle", I)!.Invoke(jobs, [req])!;
        return JsonSerializer.Deserialize<Reply>(JsonSerializer.Serialize(response))!;
    }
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
    Func<object, int, CancellationToken, Func<bool>?, Task<Reply?>>? send = null, Func<bool>? allowed = null,
    int before = 1)
    => (Task<Reply?>)typeof(RelayClient).GetMethod("RequestRecordingAsync", S)!.Invoke(null,
        ["sample", "test", before, after, sid, modern, send ?? Send, (Func<bool>)(() => true), allowed ?? (() => true), ct])!;

// The standalone agent and the desktop assembly each contain the wire contract.
// Round-trip through JSON so a different CLR type identity cannot mask a protocol change.
RecordingSnapshot Snapshot(string method, params object[] values)
    => JsonSerializer.Deserialize<RecordingSnapshot>(JsonSerializer.Serialize(Invoke(method, values)))!;
const string owner = "flow-fixture";
RecordingSnapshot Start(Guid id, int before = 0, int max = 60, string who = owner, int? session = null)
    => Snapshot("StartContinuous", id, who, "sample", "automatic", before, max, session ?? sid);
RecordingSnapshot Stop(Guid id, int delay = 0, string who = owner, int? session = null)
    => Snapshot("StopContinuous", id, who, delay, session ?? sid);
RecordingSnapshot Status() => Snapshot("RecordingStatus", sid);
Task<RecordingSnapshot> WaitForSave(RecordingSnapshot reply, Guid id, Func<CancellationToken, Task<RecordingSnapshot>> poll)
    => (Task<RecordingSnapshot>)typeof(RelayClient).GetMethod("WaitForContinuousSaveAsync", S)!
        .Invoke(null, [reply, id, owner, poll, lifetime.Token])!;
async Task<RecordingSnapshot> Finished(Guid id)
{
    while (true)
    {
        var status = Status();
        if (status.RecordingId != id || status.Owner != owner) throw new InvalidOperationException("recording identity changed");
        if (!status.Active) return status;
        await Task.Delay(25, lifetime.Token);
    }
}
JsonElement Metadata(string folder)
    => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(folder, "meta.json")));

async Task<string> Ffmpeg(params string[] arguments)
{
    var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, CreateNoWindow = true,
        WorkingDirectory = dir.FullName, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string arg in new[] { "-nostdin", "-loglevel", "error", "-xerror" }.Concat(arguments))
        start.ArgumentList.Add(arg);
    using var ffmpeg = Process.Start(start)!;
    var output = ffmpeg.StandardOutput.ReadToEndAsync(lifetime.Token);
    var error = ffmpeg.StandardError.ReadToEndAsync(lifetime.Token);
    await ffmpeg.WaitForExitAsync(lifetime.Token);
    if (ffmpeg.ExitCode != 0) throw new InvalidOperationException("ffmpeg: " + await error);
    return await output;
}
async Task<int> DecodedFrames(string folder, string file)
{
    string report = await Ffmpeg("-i", Path.Combine(folder, file), "-map", "0:v:0", "-fps_mode", "passthrough",
        "-f", "framemd5", "pipe:1");
    return report.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Count(line => !line.StartsWith('#'));
}

try
{
    Check((string)recorder.GetProperty("CaptureRoot", S)!.GetValue(null)! == dir.FullName,
        "exports use only the isolated fixture folder");
    var config = new AppConfig();
    var account = new Account { UserName = "recording-fixture", RdpHost = "localhost" };
    config.Accounts.Add(account);
    var action = new FlowNode { Kind = FlowNodeKind.Action, Type = FlowNodeType.ActSaveRecording };
    var contact = new FlowNode { Kind = FlowNodeKind.Condition, Type = FlowNodeType.TrigManual };
    var flow = new AutomationFlow { AccountId = account.Id, Nodes = [contact, action] };
    Check(flow.NeedsManualTrigger, "manual contact requires run once");
    contact.Type = FlowNodeType.TrigSchedule;
    action.Set("trigger", "手动");
    Check(!flow.NeedsManualTrigger, "folder label does not turn a scheduled recording into a manual trigger");
    Check(FlowNodeCatalog.Get(action.Type)!.Desc.Contains(@"capture\录制回放"), "recording library shows capture folder");
    string SetupError() => (string)typeof(FlowRunner).GetMethod("RecordingSetupError", S)!
        .Invoke(null, [action, account.Id, config, null])!;
    int MaxSeconds() => (int)typeof(FlowRunner).GetMethod("RecordingMaxSeconds", S)!.Invoke(null, [config])!;
    string Receipt(Reply? reply) => (string)typeof(FlowRunner).GetMethod("RecordingReceipt", S)!.Invoke(null, [reply])!;
    Check(SetupError().Contains("屏幕录制"), "disabled recording points to per-account opt-in");
    config.Settings.RecordAccountIds.Add(account.Id);
    Check(SetupError().Length == 0, "opted-in local session is eligible");
    action.Set("user", "invalid-recording-target");
    Check(SetupError().Length > 0, "unknown recording target never falls back");
    action.Set("user", "");
    config.Settings.RecordKeepSeconds = 31;
    Check(MaxSeconds() == 15, "pre/post limit rounds down");
    (int Before, int After) Window(FlowNode node)
        => ((int, int))typeof(FlowRunner).GetMethod("RecordingWindow", S)!.Invoke(null, [node, config])!;
    bool Valid(FlowNode node) => typeof(FlowNodeCatalog).GetMethod("RecordingIssue", S)!
        .Invoke(null, [node, config.Settings.RecordKeepSeconds]) == null;
    FlowNode NewNode(FlowNodeType type)
    {
        var node = new FlowNode { Kind = FlowNodeKind.Action };
        typeof(FlowNodeDef).GetMethod("Apply", I)!.Invoke(FlowNodeCatalog.Get(type), [node]);
        return node;
    }
    var old = JsonSerializer.Deserialize<FlowNode>("""{"Type":46,"Params":{"seconds":"27"}}""")!;
    Check(old.Type == action.Type && Window(action) == (10, 10) && Valid(old) && Window(old) == (15, 15) &&
        old.Params.Count == 1 && old.Get("seconds") == "27", "legacy defaults and clipped symmetric windows do not mutate saved nodes");
    var replay = NewNode(FlowNodeType.ActSaveRecording);
    Check(Valid(replay) && Window(replay) == (31, 0), "new replay defaults to all retained history and no post-roll");
    replay.Set("seconds", "7");
    replay.Set("beforeSeconds", "19");
    replay.Set("afterSeconds", "600");
    Check(Valid(replay) && Window(replay) == (19, 600), "explicit asymmetric replay overrides legacy seconds");
    replay.Set("afterSeconds", "601");
    Check(!Valid(replay), "post-roll above ten minutes is rejected");
    replay.Set("afterSeconds", "0");
    replay.Set("beforeSeconds", "32");
    Check(!Valid(replay), "pre-roll cannot exceed retention");
    var startNode = NewNode(FlowNodeType.ActStartRecording);
    var stopNode = NewNode(FlowNodeType.ActStopRecording);
    Check((int)startNode.Type == 60 && (int)stopNode.Type == 61 && Valid(startNode) && Valid(stopNode) &&
        startNode.Get("stopMode") == "manual" && startNode.GetBool("saveOnError", false) &&
        stopNode.GetBool("waitForSave", false), "continuous action identities and defaults");
    startNode.Set("stopMode", "timed");
    startNode.Set("durationSeconds", "0");
    stopNode.Set("delaySeconds", "-1");
    Check(!Valid(startNode) && !Valid(stopNode), "timer and stop delay minimums are enforced");
    startNode.Set("durationSeconds", "86400");
    stopNode.Set("delaySeconds", "600");
    Check(Valid(startNode) && Valid(stopNode), "timer and stop delay maximums are accepted");
    startNode.Set("maxMinutes", "1441");
    stopNode.Set("waitForSave", "unknown");
    Check(!Valid(startNode) && !Valid(stopNode), "unbounded and malformed continuous actions are rejected");
    var desktop = typeof(FlowRunner).Assembly.GetType("SoulLink.Services.DesktopRecording", true)!;
    int Safety(FlowNode? node) => (int)desktop.GetMethod("SafetySeconds", S)!.Invoke(null, [node])!;
    startNode.Set("maxMinutes", "2");
    Check(Safety(null) == 7200 && Safety(startNode) == 120, "manual and timed recording respect the safety limit");
    startNode.Set("durationSeconds", "9");
    Check(Safety(startNode) == 9, "a shorter timer wins over the safety limit");
    // Simulate changes after a toolbar click. Neither relay enters the live registry.
    const int fixtureSession = 2_000_000_100;
    var toolbarAccount = new Account { UserName = "toolbar-fixture", RdpHost = "localhost" };
    using (var original = new RelayClient(toolbarAccount.UserName, fixtureSession, toolbarAccount.Id))
    using (var replacement = new RelayClient(toolbarAccount.UserName, fixtureSession, toolbarAccount.Id))
    {
        var ownerSid = typeof(RelayClient).GetProperty("DeliveryOwnerSid", I)!;
        var loginTime = typeof(RelayClient).GetField("_agentSessionLogon", I)!;
        foreach (var client in new[] { original, replacement })
        {
            ownerSid.SetValue(client, "fixture-owner");
            loginTime.SetValue(client, 11L);
        }
        var bindingType = desktop.GetNestedType("ConsoleBinding", I)!;
        var bindingCtor = bindingType.GetConstructors(I).Single(c => c.GetParameters().Length == 5);
        var parameters = bindingCtor.GetParameters();
        var address = parameters[1].ParameterType.GetMethod("From", S)!.Invoke(null, [toolbarAccount]);
        var login = Activator.CreateInstance(parameters[3].ParameterType, I, null,
            [fixtureSession, "fixture-owner", 11L, (short)2, "RDP-fixture", "Active"], null);
        var binding = bindingCtor.Invoke([toolbarAccount, address, toolbarAccount.RdpBackend, login, original]);
        bool Matches(RelayClient? current, int session = fixtureSession) =>
            (bool)bindingType.GetMethod("Matches", I)!.Invoke(binding, [toolbarAccount, session, current])!;
        Check(Matches(original), "toolbar accepts the displayed login and relay");
        Check(!Matches(null) && !Matches(replacement), "toolbar rejects a replacement agent on the same login");
        Check(!Matches(original, fixtureSession + 1), "toolbar rejects a changed account session");
        loginTime.SetValue(original, 12L);
        Check(!Matches(original), "toolbar rejects a recycled session ID");
        loginTime.SetValue(original, 11L);
        ownerSid.SetValue(original, "new-owner");
        Check(!Matches(original), "toolbar rejects a changed Windows owner");
        ownerSid.SetValue(original, "fixture-owner");
        toolbarAccount.RdpHost = "changed.invalid";
        Check(!Matches(original), "toolbar rejects an edited RDP address");
        toolbarAccount.RdpHost = "localhost";
        typeof(RelayClient).GetProperty("RetiringForEngineUpdate", I)!.SetValue(original, true);
        Check(!Matches(original), "toolbar rejects an agent retiring for update");
    }
    // Exercise the actual flow ownership and branch predicates. This client is never registered or connected.
    using (var offline = new RelayClient(account.UserName, -1, account.Id))
    {
        var capture = desktop.GetNestedType("Capture", I)!;
        object Handle() => Activator.CreateInstance(capture, I, null, [offline, account, config, flow, startNode], null)!;
        bool Ends(object handle, AutomationFlow source, HashSet<string> path, bool error)
            => (bool)capture.GetMethod("EndsWith", I)!.Invoke(handle, [source, path, error])!;
        var path = new HashSet<string> { startNode.Id };
        var timedHandle = Handle();
        Check(!Ends(timedHandle, flow, path, false) && Ends(timedHandle, flow, path, true) &&
            !Ends(timedHandle, flow, [contact.Id], true) && !Ends(timedHandle, new AutomationFlow(), path, true),
            "error cleanup is scoped to the originating flow and branch");
        startNode.Set("stopMode", "flow");
        startNode.Set("saveOnError", "false");
        var branchHandle = Handle();
        Check(Ends(branchHandle, flow, path, false) && !Ends(branchHandle, flow, path, true) &&
            !Ends(branchHandle, flow, [contact.Id], false),
            "branch-end cleanup follows the selected stop mode and error opt-out");
    }
    config.Settings.RecordKeepSeconds = int.MaxValue;
    Check(MaxSeconds() == 300, "invalid retention cannot exceed maximum window");
    Check(Receipt(null).Contains("未收到"), "absent reply never claims a saved path");

    // Alternate local writable GDI buffers and foreign snapshots without opening a display.
    var gdiType = assembly.GetType("SoulLink.Relay.BitBltCapture", true)!;
    var cloud = assembly.GetType("SoulLink.Relay.CloudSessionVideo", true)!;
    var viewerType = cloud.GetNestedType("Viewer", I)!;
    using (var viewer = (IDisposable)Activator.CreateInstance(viewerType, true)!)
    {
        // Insert a synthetic viewer without subscribing, starting a worker or reading a desktop.
        var viewers = cloud.GetField("Viewers", S)!.GetValue(null)!;
        viewers.GetType().GetMethod("Add", I)!.Invoke(viewers, [viewer]);
        long Generation() => (long)cloud.GetField("_viewerGeneration", S)!.GetValue(null)!;
        long before = Generation();
        int original = (int)recorder.GetField("_captureMode", S)!.GetValue(null)!;
        Set("_captureMode", 0);
        Invoke("UpdateCaptureMode", 3, true);
        Invoke("UpdateCaptureMode", 3, true);
        Check(Generation() == before + 1 && (bool)cloud.GetField("_requestIdr", S)!.GetValue(null)! &&
            (bool)viewers.GetType().GetMethod("Contains", I)!.Invoke(viewers, [viewer])!,
            "one cloud generation reset, same viewer and a fresh IDR on capture change");
        foreach (int mode in new[] { 3, 1, 2, 0 })
        {
            Invoke("UpdateCaptureMode", mode, true);
            using var backend = (IDisposable)cloud.GetMethod("CreateCapture", S)!.Invoke(null, null)!;
            var expected = mode == 1 ? "DxgiDdaCapture" : mode == 3 || assembly.GetType("SoulLink.Relay.WgcCapture") == null
                ? "BitBltCapture" : "WgcCapture";
            Check(backend.GetType().Name == expected, $"cloud capture mode {mode} selects {expected}");
        }
        Invoke("UpdateCaptureMode", original, false);
        Set("_captureSwitchRequested", false);
    }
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

    Set("_sessionId", sid);
    Set("_recordRequested", false);
    Check(!Start(Guid.NewGuid()).Ok && Status() is { Active: false, BufferEnabled: false },
        "continuous recording requires explicit opt-in");
    Check(await Run(0, lifetime.Token) is { Ok: false, Info: "", Count: 0 } disabled &&
        disabled.Message.Contains("未开启"), "recorder refuses export without an active buffer");
    Set("_recordRequested", true);
    Check(!Start(Guid.NewGuid()).Ok && Status() is { BufferEnabled: true, BufferedSeconds: 0 },
        "continuous recording requires an initialized buffer");
    Check(await Run(0, lifetime.Token) is { Ok: false, Info: "", Count: 0 } warming &&
        warming.Message.Contains("首帧"), "recorder reports startup before first frame");
    Set("_width", 32);
    Set("_height", 32);
    DateTime now = DateTime.UtcNow;
    for (int i = 0; i <= 1000; i++) Add(now.AddMilliseconds(i * 10), [1, 2], 1);
    Check(((string)Invoke("StatusText")!).Contains("|frames=101|bytes=202|"), "rolling frame and byte totals");
    Reset();
    Check(((string)Invoke("StatusText")!).Contains("|frames=0|bytes=0|"), "reset counters");
    // Reuse the same packet to exercise the accounting limit without allocating 512 MiB.
    byte[] packet = new byte[1024 * 1024];
    for (int i = 0; i < 513; i++) Add(now.AddMilliseconds(i), packet, 600);
    Check(((string)Invoke("StatusText")!).Contains("|frames=512|bytes=536870912|"),
        "history evicts the oldest data at the per-session byte limit");
    Reset();
    Add(now, [1]);
    Add(now.AddSeconds(2), [2], key: false);
    Check((bool)Invoke("ConsumeKeyFrameRequest")!, "recording refreshes IDR even for infinite GOP encoders");
    Set("_recordRequested", false);
    Add(now.AddSeconds(4), [3], key: false);
    Check(!(bool)Invoke("ConsumeKeyFrameRequest")!, "viewer-only mode never requests periodic IDR");
    Set("_recordRequested", true);
    Reset();
    var seed = Path.Combine(dir.FullName, "frame.h264");
    await Ffmpeg("-f", "lavfi", "-i", "color=size=32x32", "-frames:v", "1", "-c:v", "libx264", "-f", "h264", seed);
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
    Check(results.All(x => Path.GetDirectoryName(x!.Info) == Path.Combine(dir.FullName, "录制回放", "sample")
        && x.Info.EndsWith("-test") && Receipt(x).Contains(x.Info)), "actual account and label folder reaches automation result");
    var meta = Metadata(results[0]!.Info);
    Check(meta.GetProperty("firstFrameAt").GetDateTime() == now.AddMilliseconds(-1300) &&
        meta.GetProperty("lastFrameAt").GetDateTime() == now.AddMilliseconds(600), "IDR aligned start and fixed end");
    Reset();
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    int checks = 0;
    var revoked = await Run(0, lifetime.Token, allowed: () => ++checks <= 2);
    Check(revoked?.Ok == false && cancelled && Directory.GetFiles(dir.FullName, "meta.json",
        SearchOption.AllDirectories).Length == 2, "revoked authorization before export cancels without disk writes");
    cancelled = false;
    var badId = await Run(0, lifetime.Token, send: (payload, timeout, ct, authorize) =>
        Task.FromResult<Reply?>(new() { Ok = true, RecordingId = Guid.NewGuid(), SessionId = sid }));
    Check(badId?.Ok == false, "mismatched receipt rejected");
    await WaitForWriters(lifetime.Token);
    string WindowError(int before, int after, bool modern) => (string)typeof(RelayClient)
        .GetMethod("RecordingWindowError", S)!.Invoke(null, [before, after, 5, modern])!;
    Check(WindowError(5, 600, true) == "" && WindowError(5, 601, true) != "" &&
        WindowError(6, 0, true) != "" && WindowError(3, 2, false) == "" && WindowError(3, 3, false) != "",
        "modern relay can span retention, legacy relay must fit the combined window");
    const long reserve = 5L * 1024 * 1024 * 1024;
    Check(!(bool)Invoke("HasRecordingSpace", reserve - 1)! && (bool)Invoke("HasRecordingSpace", reserve)!,
        "disk reserve boundary is enforced at exactly five GiB");
    Check(!(bool)Invoke("CanWriteRecording", 6L << 30, 4L << 30)! &&
        (bool)Invoke("CanWriteRecording", 9L << 30, 4L << 30)! &&
        !(bool)Invoke("CanWriteRecording", long.MaxValue, long.MaxValue)!,
        "MP4 and fallback copies respect the five GiB reserve while raw segments still exist");
    Check(!Dispatch(new { Cmd = "saveStartV1", RecordingId = Guid.NewGuid(), X = 5, Delta = 601 }).Ok &&
        !Dispatch(new { Cmd = "saveStartV1", RecordingId = Guid.NewGuid(), X = 5, WebInput = true }).Ok &&
        !Dispatch(new { Cmd = "saveStartV1", RecordingId = Guid.NewGuid(), X = 5, NoReply = true }).Ok,
        "invalid or unacknowledged replay commands cannot open a job");
    Reset();
    Set("_keepSeconds", 5);
    now = DateTime.UtcNow;
    Add(now.AddSeconds(-4), nal);
    Add(now.AddMilliseconds(-200), nal);
    Check(Status() is { Active: false, State: "idle", BufferEnabled: true, KeepSeconds: 5, BufferedSeconds: 3 },
        "buffering alone never starts a continuous recording");
    Check(!Start(Guid.Empty).Ok && !Start(Guid.NewGuid(), who: " ").Ok &&
        !Start(Guid.NewGuid(), before: 6).Ok && !Start(Guid.NewGuid(), max: 0).Ok &&
        !Start(Guid.NewGuid(), max: 86401).Ok && !Start(Guid.NewGuid(), session: sid + 1).Ok,
        "invalid identity, pre-roll, deadline or session cannot start a recording");
    // A regular file cannot serve as a capture directory. Keep all failed writes in the fixture.
    var unwritable = Guid.NewGuid();
    Environment.SetEnvironmentVariable("SOULLINK_CAPTURE_DIR", seed);
    try
    {
        Check(Start(unwritable, 5) is { Ok: false, Active: false, Directory: "" } && !Status().Active,
            "an unwritable folder cannot report start success or consume the active slot");
    }
    finally { Environment.SetEnvironmentVariable("SOULLINK_CAPTURE_DIR", dir.FullName); }
    var continuous = Guid.NewGuid();
    foreach (string cmd in new[] { "continuousStartV2", "continuousStopV2", "continuousStatusV2" })
    {
        var denied = Dispatch(new { Cmd = cmd, RecordingId = continuous, RecordingOwner = owner,
            RecordingKey = Guid.NewGuid(), Button = "sample", Hotkey = "automatic", X = 0, Delta = 60 });
        Check(!denied.Ok && denied.Recording == null && denied.Info.Length == 0,
            cmd + " rejects an unauthenticated channel without disclosing state");
    }
    var active = Start(continuous);
    Check(active is { Ok: true, Active: true, State: "recording", Owner: owner, Name: "automatic" } &&
        active.RecordingId == continuous && active.StartedUtc >= now && active.StartedUtc.Kind == DateTimeKind.Utc,
        "continuous recording is bound to the originating flow and start time");
    Check(!Start(Guid.NewGuid()).Ok && !Stop(continuous, who: "manual").Ok && !Stop(Guid.NewGuid()).Ok &&
        !Stop(continuous, session: sid + 1).Ok && !Stop(continuous, delay: 601).Ok &&
        Status() is { Active: true, State: "recording" }, "wrong flow, ID, session and duration leave the active job unchanged");
    Invoke("EndContinuousOnDisconnect", sid + 1);
    var immediate = await Run(0, lifetime.Token, before: 5);
    Check(immediate is { Ok: true, Count: 2 } && Status().State == "recording" &&
        Metadata(immediate.Info).GetProperty("actualAfterSeconds").GetDouble() == 0 &&
        await DecodedFrames(immediate.Info, "replay.mp4") == 2,
        "zero post-roll exports the entire cache without interrupting a parallel recording");

    // Simulate a window longer than the ring and publish an out-of-window frame to evict the history.
    now = DateTime.UtcNow;
    var longReplay = Run(6, lifetime.Token, before: 5);
    Add(now.AddMilliseconds(100), nal);
    var delayed = Stop(continuous, 1);
    Check(delayed is { Ok: true, Active: true, State: "stopping" } && Stop(continuous, 600).State == "stopping",
        "delayed stop stays pending and cannot be extended by retrying");
    Add(now.AddMilliseconds(600), nal);
    Add(now.AddSeconds(3), nal);
    Add(now.AddSeconds(5.5), nal);
    Add(now.AddSeconds(8), nal);
    var saved = await WaitForSave(delayed, continuous, _ => Task.FromResult(Status())).WaitAsync(TimeSpan.FromSeconds(10));
    Check(saved is { Ok: true, Active: false, State: "completed" } && saved.RecordingId == continuous &&
        Path.GetDirectoryName(saved.Directory) == Path.Combine(dir.FullName, "持续录制", "sample") &&
        saved.Directory.EndsWith("-automatic") && Metadata(saved.Directory).GetProperty("actualBeforeSeconds").GetDouble() == 0 &&
        await DecodedFrames(saved.Directory, "recording.mp4") == 2,
        "stop waits for a playable file, includes delay frames and omits history when pre-roll is zero");
    var longResult = await longReplay.WaitAsync(TimeSpan.FromSeconds(12));
    Check(longResult is { Ok: true, Count: 6 } &&
        Metadata(longResult.Info).GetProperty("lastFrameAt").GetDateTime() == now.AddSeconds(5.5) &&
        await DecodedFrames(longResult.Info, "replay.mp4") == 6,
        "long post-roll survives eviction and a parallel continuous stop");
    Check(!(await WaitForSave(delayed, continuous, _ => Task.FromResult(saved with { Owner = "manual" }))).Ok &&
        !(await WaitForSave(delayed, continuous, _ => Task.FromResult(saved with { RecordingId = Guid.NewGuid() }))).Ok,
        "a terminal receipt for a different ID or owner never completes a stop");

    Reset();
    Set("_keepSeconds", 600);
    now = DateTime.UtcNow;
    Add(now.AddSeconds(-330), nal, 600);
    Add(now.AddSeconds(-20), nal, 600);
    Add(now.AddMilliseconds(-100), nal, 600);
    var timed = Guid.NewGuid();
    Check(Start(timed, 600, 1).Active, "timer starts with retained history");
    Add(DateTime.UtcNow, nal, 600);
    var expired = await Finished(timed).WaitAsync(TimeSpan.FromSeconds(10));
    Check(expired is { Ok: true, State: "completed" } && Status().BufferEnabled,
        "timer auto-finalizes without further input and leaves the ring running");
    var joined = Metadata(expired.Directory);
    Check(joined.GetProperty("segments").GetInt32() == 2 &&
        joined.GetProperty("durationSeconds").GetDouble() >= 330 &&
        joined.GetProperty("actualBeforeSeconds").GetDouble() >= 330 &&
        joined.GetProperty("stopReason").GetString()!.Length > 0 &&
        await DecodedFrames(expired.Directory, "recording.mp4") == 4 &&
        !Directory.EnumerateFiles(expired.Directory, "part-*").Any(),
        "two IDR-aligned segments merge into one playable recording before raw and index cleanup");

    Reset();
    Set("_keepSeconds", 5);
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    var lost = Guid.NewGuid();
    Check(Start(lost, 5).Active, "recording can restart after timer completion");
    Invoke("EndContinuousOnDisconnect", sid);
    var disconnected = await Finished(lost);
    Check(disconnected is { Ok: false, State: "failed" } &&
        Metadata(disconnected.Directory).GetProperty("interrupted").GetBoolean() &&
        await DecodedFrames(disconnected.Directory, "recording.mp4") == 1,
        "disconnect reports interruption but preserves decodable footage");
    var damaged = Guid.NewGuid();
    Check(Start(damaged).Active, "new recording after disconnect uses a fresh ID");
    Add(DateTime.UtcNow, [0, 0, 0, 1, 0x65]);
    var broken = await WaitForSave(Stop(damaged), damaged, _ => Task.FromResult(Status()));
    Check(broken is { Ok: false, State: "failed" } &&
        File.Exists(Path.Combine(broken.Directory, "part-0001.h264")) &&
        File.Exists(Path.Combine(broken.Directory, "part-0001.idx")) &&
        !File.Exists(Path.Combine(broken.Directory, "recording.mp4")),
        "failed continuous mux preserves recoverable stream and timing without claiming success");
    Reset();
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    // Exercise the command handler after its identity check. The untrusted entry point
    // was separately checked above, without impersonating a user or opening a pipe.
    Reply Verified(string cmd, Guid id, string who = owner)
    {
        var input = JsonSerializer.Deserialize(JsonSerializer.Serialize(new { Cmd = cmd, RecordingId = id,
            RecordingOwner = who, Button = "sample", Hotkey = "chain", X = 1,
            Delta = cmd == "continuousStartV2" ? 30 : 0 }), request);
        var response = jobType.GetMethod("HandleAuthorizedContinuous", I)!.Invoke(jobs, [input, sid]);
        return JsonSerializer.Deserialize<Reply>(JsonSerializer.Serialize(response))!;
    }
    var first = Guid.NewGuid();
    var second = Guid.NewGuid();
    Check(Verified("continuousStartV2", first).Ok && Verified("continuousStopV2", first).Ok,
        "authorized protocol starts and stops the requested recording");
    var initial = await Finished(first);
    Check(initial.Ok && Verified("continuousStartV2", second).Ok &&
        Verified("continuousStatusV2", first).Recording is { State: "completed" } previous &&
        previous.RecordingId == first && previous.Directory == initial.Directory,
        "a new recording cannot overwrite a previous terminal receipt during polling");
    Check(!Verified("continuousStatusV2", first, "other").Ok &&
        !Verified("continuousStopV2", first).Ok && Status().RecordingId == second && Status().Active,
        "historical receipts are owner-only and cannot stop the newer recording");
    Check(Verified("continuousStopV2", second).Ok && (await Finished(second)).Ok,
        "the new recording can still be stopped with its exact ID");
    // Simulate backpressure on a revoked flow. The host must not forget the stop
    // just because the initial request and its one immediate retry both timed out.
    int subscriptions = TickHub.SubscriberCount;
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int attempts = 0;
    Task<Reply?> SendStop(CancellationToken token) => Task.FromResult<Reply?>(Interlocked.Increment(ref attempts) <= 2
        ? null : new Reply { SessionId = sid, RecordingId = second, Recording = Status(), Ok = true });
    var retryStop = typeof(RelayClient).GetMethod("RetryRecordingStopAsync", S)!;
    await (Task)retryStop.Invoke(null, [second, owner, sid, (Func<bool>)(() => true),
        (Func<CancellationToken, Task<Reply?>>)SendStop, (Action)(() => finished.TrySetResult())])!;
    Check(attempts == 2 && !finished.Task.IsCompleted && TickHub.SubscriberCount == subscriptions + 1,
        "an overloaded command queue keeps a pending revocation without blocking other requests");
    await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Check(attempts == 3 && TickHub.SubscriberCount == subscriptions,
        "revocation retries on the original connection and unsubscribes once the matching receipt arrives");
    await (Task)retryStop.Invoke(null, [first, owner, sid, (Func<bool>)(() => false),
        (Func<CancellationToken, Task<Reply?>>)SendStop, (Action)(() => { })])!;
    Check(attempts == 3 && TickHub.SubscriberCount == subscriptions, "a replacement login receives no stale stop");
    Reset();
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    var interrupted = Guid.NewGuid();
    Dispatch(new { Cmd = "saveStartV1", X = 1, Delta = 300, RecordingId = interrupted });
    Add(DateTime.UtcNow, nal);
    Reset("采集后端已切换");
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
    Check(Receipt(failed).Contains(failed!.Info) && Receipt(failed).Contains("失败"),
        "failed export keeps actual directory and failure status");
    Reset();
    Add(DateTime.UtcNow.AddMilliseconds(-100), nal);
    cancelled = false;
    using (var stop = new CancellationTokenSource())
    {
        var pending = Run(300, stop.Token);
        while (!Directory.EnumerateDirectories(dir.FullName, ".replay-*").Any())
        {
            if (pending.IsCompleted) throw new InvalidOperationException("expected a pending disk-backed replay");
            await Task.Delay(25, lifetime.Token);
        }
        stop.Cancel();
        try { await pending; throw new Exception("missing cancellation"); } catch (OperationCanceledException) { }
        Check(cancelled, "300 second request can be cancelled without waiting");
    }
    await WaitForWriters(lifetime.Token);
    Check(!Directory.EnumerateDirectories(dir.FullName, ".replay-*").Any(),
        "cancelled post-roll closes and removes its temporary stream and index");
    var job = Guid.NewGuid();
    var shutdown = Guid.NewGuid();
    Check(Start(shutdown, 5).Active, "continuous recording runs alongside pending replay");
    var begin = Dispatch(new { Cmd = "saveStartV1", X = 1, Delta = 60, RecordingId = job });
    Invoke("Stop");
    Reply stopped;
    do
    {
        await Task.Delay(20, lifetime.Token);
        stopped = Dispatch(new { Cmd = "saveStatusV1", RecordingId = job });
    } while (stopped.RecordingPending);
    Check(begin.RecordingPending && !stopped.Ok && stopped.Message.Contains("停止"), "stop interrupts post-roll");
    var ended = await Finished(shutdown);
    Check(ended is { Ok: false, State: "failed", Active: false, BufferEnabled: false } &&
        Metadata(ended.Directory).GetProperty("interrupted").GetBoolean() &&
        await DecodedFrames(ended.Directory, "recording.mp4") == 1,
        "stopping the buffer interrupts continuous recording and preserves its material");
    Check(!Directory.EnumerateDirectories(dir.FullName, ".replay-*").Any() &&
        !Directory.EnumerateFiles(dir.FullName, "*.tmp", SearchOption.AllDirectories).Any(),
        "completed, failed and interrupted exports leave no temporary output");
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
    Invoke("EndContinuousOnDisconnect", sid);
    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await WaitForWriters(cleanup.Token);
    dir.Delete(recursive: true);
}
