using OpenCvSharp;
using System.Reflection;
using System.Text.Json;
using SoulLink.CoopSeat;
using SoulLink.Services;
using System.Runtime.InteropServices;

var shortcut = new StartupDesktopShortcut();
if (shortcut.ShouldTry(1, false) || shortcut.ShouldTry(1, true) || shortcut.ShouldTry(2, true) ||
    shortcut.ShouldTry(2, false) || shortcut.ShouldTry(2, true) || !shortcut.ShouldTry(2, true) ||
    shortcut.ShouldTry(2, true) || shortcut.ShouldTry(3, true) || shortcut.ShouldTry(3, true))
    throw new InvalidDataException("Win+D must require consecutive failures on one window and never toggle twice.");
if (Marshal.OffsetOf<StartupDesktopShortcut.Input>("Key").ToInt32() != IntPtr.Size ||
    Marshal.OffsetOf<StartupDesktopShortcut.Input>("Time").ToInt32() != IntPtr.Size + 8)
    throw new InvalidDataException("Incorrect native keyboard layout.");
for (uint sent = 0; sent <= 4; sent++)
{
    var delivered = new List<(ushort Key, uint Flags)>();
    int calls = 0;
    bool ok = StartupDesktopShortcut.SendChord(123, (count, keys, size) =>
    {
        if (size != (IntPtr.Size == 8 ? 40 : 28) || keys.Length != count ||
            keys.Any(key => key.Type != 1 || key.Time != 123))
            throw new InvalidDataException("Invalid keyboard input batch.");
        uint accepted = calls++ == 0 ? sent : count;
        delivered.AddRange(keys.Take((int)accepted).Select(x => (x.Key, x.Flags)));
        return accepted;
    });
    (ushort, uint)[] expected = sent switch
    {
        0 => [],
        1 => [(0x5B, 1), (0x5B, 3)],
        _ => [(0x5B, 1), (0x44, 0), (0x44, 2), (0x5B, 3)]
    };
    if (ok != (sent == 4) || !delivered.SequenceEqual(expected))
        throw new InvalidDataException("Partial shortcut input left a key pressed.");
}
Console.WriteLine("PASS Win+D fallback gating, keyboard ABI and partial-send cleanup.");

var startup = new GameWindow.StartupActivation(() => true, () => true, _ => { });
if (startup.MayAttempt(1, false, true, true) || startup.MayAttempt(1, false, false, false) ||
    !startup.MayAttempt(2, true, true, true) || !startup.MayAttempt(2, false, false, true) ||
    startup.MayAttempt(3, false, false, true))
    throw new InvalidDataException("Unsafe startup activation policy.");
var blocked = new GameWindow.StartupActivation(() => true, () => true, _ => { });
if (Enumerable.Range(0, 20).Count(_ => blocked.MayAttempt(2, false, false, true)) != 6)
    throw new InvalidDataException("Unbounded foreground requests.");
Console.WriteLine("PASS startup restore, foreground, owner, user input and retry bounds.");

// Simulate window state changes without querying a real desktop or starting a game.
var events = new List<string>();
GameWindow.StartupActivation? activation = null;
int bindings = 0;
var ready = await WorldPreflight.BindAsync(policy =>
{
    activation ??= policy;
    if (activation != policy) throw new InvalidDataException("Activation budget was reset.");
    return ++bindings switch
    {
        1 => throw new NavigationFailure("minimized") { ReasonCode = "window-minimized" },
        2 => throw new NavigationFailure("background") { ReasonCode = "window-focus-lost" },
        _ => "ready"
    };
}, () => true, events.Add, default);
if (ready != "ready" || bindings != 3 || !events.SequenceEqual(["正在还原原神窗口", "等待原神前台窗口"]))
    throw new InvalidDataException("Restore and activation did not finish before the probe.");
if (await WorldPreflight.ProbeAsync(() => true, () => false, events.Add, default) != "absent")
    throw new InvalidDataException("A missing game must be left to BetterGI.");
bindings = 0;
try
{
    await WorldPreflight.BindAsync<bool>(_ =>
    {
        bindings++;
        throw new NavigationFailure("background") { ReasonCode = "window-focus-lost" };
    }, () => true, events.Add, default);
    throw new InvalidDataException("Background window accepted.");
}
catch (NavigationFailure error) when (error.ReasonCode == "window-background" && bindings == 7) { }
bindings = 0;
try
{
    await WorldPreflight.BindAsync<bool>(_ => { bindings++; throw new WindowBindingFailure(); },
        () => bindings == 0, events.Add, default);
    throw new InvalidDataException("Binding continued after BetterGI restarted.");
}
catch (NavigationFailure error) when (error.ReasonCode == "bettergi-running" && bindings == 1) { }
using (var stop = new CancellationTokenSource())
{
    try
    {
        await WorldPreflight.BindAsync<bool>(_ => throw new WindowBindingFailure(),
            () => true, _ => stop.Cancel(), stop.Token);
        throw new InvalidDataException("Cancelled window probe continued.");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}
using (var frame = new Mat(108, 192, MatType.CV_8UC3, Scalar.Black))
{
    if (!WorldPreflight.IsBlack(frame)) throw new InvalidDataException("Black transition frame not detected.");
    frame.SetTo(Scalar.White);
    if (WorldPreflight.IsBlack(frame)) throw new InvalidDataException("Normal frame classified as black.");
}
foreach (string code in new[] { "window-unverified", "window-minimized", "window-background", "window-focus-lost",
    "bettergi-running", "window-geometry", "capture-failed", "frame-timeout", "loading-timeout", "ocr-unavailable" })
{
    var failure = new Exception();
    failure.Data[ExecutionDiagnostics.ProbeFailureKey] = code;
    if (ExecutionDiagnostics.ProbeFailure(failure, false) != ExecutionDiagnostics.Reason(code))
        throw new InvalidDataException("Lost preflight reason: " + code);
}
var legacyError = new Exception();
legacyError.Data["SoulLink.GameAutomation.UserMessage"] = "发车前检查游戏主界面 · 绑定的原神窗口已关闭或不在前台";
if (!ExecutionDiagnostics.ProbeFailure(legacyError, false).Contains("前台") ||
    !ExecutionDiagnostics.ProbeFailure(legacyError, true).Contains("超时"))
    throw new InvalidDataException("Missing legacy or timeout detail.");
legacyError.Data[ExecutionDiagnostics.ProbeFailureKey] = "unreviewed";
legacyError.Data["SoulLink.GameAutomation.UserMessage"] = "unreviewed";
if (ExecutionDiagnostics.ProbeFailure(legacyError, false).Contains("unreviewed"))
    throw new InvalidDataException("Untrusted diagnostic text leaked.");
Console.WriteLine("PASS world probe restore, focus, timeout, absent, cancellation, BetterGI, black frames and reason compatibility.");

// Execute the co-op module's embedded resource in the worker's real V8 runtime.
// The simulated clock and UI never access a game, account, network or desktop.
using (var region = new Mat(55, 475, MatType.CV_8UC1, Scalar.All(215)))
{
    Cv2.PutText(region, "Example", new Point(12, 34), HersheyFonts.HersheySimplex, 1, Scalar.All(45), 2);
    using var glyph = region[new Rect(5, 5, 150, 42)];
    using var scaled = glyph.Resize(new Size(225, 63));
    Cv2.BitwiseNot(scaled, scaled);
    if (TextTemplate.Score(region, scaled.ToBytes(".png"), 12, 46) < 0.72) throw new InvalidDataException("Scale or polarity mismatch.");
    using var partial = scaled[new Rect(0, 0, 120, 63)];
    if (TextTemplate.Score(region, partial.ToBytes(".png"), 12, 46) >= 0.72) throw new InvalidDataException("Partial name accepted.");
}
var module = Assembly.LoadFrom(Path.GetFullPath(args.Single()));
using var source = new StreamReader(module.GetManifestResourceStream("GuestTask.js")!);
var script = "let now = 0; Date.now = () => now;\n" +
    "const call = api.run; globalThis.api = {...api, run: async (op,...args) => {" +
    "if(op==='wait') now+=args[0]; return call(op,...args); }};\n" +
    source.ReadToEnd();
var settings = GuestScript.BuildSettings("""{"p1UID":"100000001","usingCharacter":"2"}""", 2, true, true);
foreach (int index in new[] { 2, 3, 4 })
    await Test(index, index == 2 ? 5 : 1);
await Test(2, 1, "retry");
await Test(3, 1, "offline");
await Test(4, 2, "denied");
await Test(3, 1, "blackout");
await Test(2, 1, "late-entry");
await Test(4, 1, "wrong-name");
await Test(1, 1, "guest-seat-invalid");
await Test(3, 1, "guest-panel-missing");
await Test(4, 1, "guest-endpoint-invalid");
await Test(2, int.MaxValue, "guest-join-timeout");
await Test(2, 2, "cancel");

async Task Test(int seat, int admit, string scenario = "")
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    int requests = 0, routes = 0, panels = 0, probes = 0, frames = 0, statues = 0, elapsed = 0;
    int queries = 0, resultFrames = 0;
    bool paused = false, search = false, panel = false;
    string? error = null;
    List<string> signals = [], observations = [];
    int missing = 0, transitions = 0;
    WorldPoint end = default;
    static string Json(object value) => JsonSerializer.Serialize(value);
    static void Check(bool valid) { if (!valid) throw new InvalidDataException("Unexpected guest action."); }
    string Sync(string op, string json)
    {
        using var input = JsonDocument.Parse(json);
        var items = input.RootElement;
        switch (op)
        {
            case "capture":
                if (scenario == "blackout" && requests > 0 && routes == 0 && ++missing <= 6) return "null";
                return Json(++frames);
            case "move": Check(items.GetRawText() == "[1555,860]"); break;
            case "matchImage":
                Check(search && items[1].GetRawText() == "[322,181,475,55]");
                return scenario == "wrong-name" && queries == 1 ? "0.25" : "0.91";
            case "dispose": Check(--frames == 0); break;
            case "progress":
                Check(ExecutionDiagnostics.Phase(items[0].GetString()!) != null);
                break;
            case "fail": error = items[0].GetString(); throw new InvalidOperationException(error);
            case "press":
                if (items[0].GetString() == "2") break;
                Check(items[0].GetString() == "F2");
                if (requests < admit) search = true;
                else { Check(routes > 0 && !panel); panel = true; }
                break;
            case "text": case "hasQuery":
                Check(search && items[0].GetString() == "100000001");
                return "true";
            case "path": return "[]";
            case "meanGray":
                Check(search && frames == 1);
                int row = (items[1][1].GetInt32() - 164) / 128;
                bool card = scenario != "offline" ? row == 0 : queries switch
                {
                    2 => row < 2, // Second player's button is disabled.
                    3 => false,   // Empty list.
                    _ => row == 0
                };
                return card && items[1][3].GetInt32() == 70 ? "193" : "85";
            case "ocr":
                if (items[1].GetRawText() == "[720,470,480,115]") return Json(new[] { "没有搜索到该玩家" });
                Check(items[1].GetRawText() == "[770,180,385,85]");
                if (!search && scenario == "denied" && requests == 1) return Json(new[] { "无法进入该玩家的世界" });
                return scenario == "offline" && queries == 4 ? Json(new[] { "无法查找 到对应玩家" }) : "[]";
            case "find":
                string name = Path.GetFileNameWithoutExtension(items[1].GetString())!;
                if (name.Length == 2 && name[1] == 'P')
                {
                    Check(items[2].GetRawText() == "[200,10,400,70]" && items[3].GetDouble() == 0.95);
                    if (scenario == "blackout" && requests > 0 && missing < 26) return "null";
                    return name[0] - '0' == (requests >= admit ? seat : 0) ? "[300,30,25,25,0]" : "null";
                }
                if (!search) return scenario == "denied" && requests == 1 && name == "search" ? "[1500,80,60,20,0]" : "null";
                if (items[2].ValueKind != JsonValueKind.Null)
                {
                    Check(items[1].GetString()!.EndsWith("/requestEnter.png"));
                    resultFrames++;
                    return scenario == "offline" && queries == 1 ? "[1580,871,106,26,3]" : "null";
                }
                int hit = Path.GetFileNameWithoutExtension(items[1].GetString()) switch
                {
                    "enterUID" => requests == 1 ? -1 : 0, "search" => 1, "requestEnter" => 2, _ => -1
                };
                return hit < 0 ? "null" : Json(new[] { 1500, 200, 10, 10, hit });
            case "hit":
                if (items[1].GetInt32() == 1) queries++;
                if (items[1].GetInt32() == 2)
                {
                    Check(resultFrames == queries && (scenario != "offline" || queries == 5) &&
                        (scenario != "wrong-name" || queries == 2));
                    requests++;
                    search = false;
                }
                break;
            case "panel": Check(panel); return Json(++panels > 3 && scenario != "guest-panel-missing");
            case "pause": Check(frames == 0 && panels >= 5); paused = true; break;
            case "signal":
                string value = items[0].GetString()!;
                if (GuestDispatch.IsJoinObservation(value)) { Check(!paused); observations.Add(value); }
                else { Check(paused); signals.Add(value); }
                break;
            default: throw new InvalidDataException(op); // No host card lookup allowed.
        }
        return "null";
    }
    async Task<string> Run(string op, string json)
    {
        await Task.Yield();
        // The release receipt may revoke the job immediately after the solo signal.
        Check(!signals.Any(s => s.StartsWith("left:", StringComparison.Ordinal)));
        using var input = JsonDocument.Parse(json);
        var items = input.RootElement;
        switch (op)
        {
            case "wait":
                elapsed += items[0].GetInt32();
                if (scenario == "cancel" && requests == 1) limit.Cancel();
                limit.Token.ThrowIfCancellationRequested();
                break;
            case "tryMain":
                search = false;
                if (scenario == "blackout" && requests > 0 && ++transitions <= 2) return "false";
                if (scenario == "late-entry" && requests > 0 && elapsed < 601000) return "false";
                return "true";
            case "main": search = false; break;
            case "statue":
                Check(requests == 0 && !paused);
                statues++;
                break;
            case "runFile":
                Check(requests == admit && !panel && items[1].GetInt32() == seat);
                var name = items[0].GetString()!;
                Check(name.Contains(seat switch { 2 => "度假村", 3 => "智障厅", 4 => "踏鞴砂", _ => throw new InvalidDataException() }));
                using (var stream = module.GetManifestResourceStream("Route/" + name)!)
                using (var data = new MemoryStream())
                {
                    stream.CopyTo(data);
                    end = SeatRoute.ReadFileRoute(data.ToArray(), "", out _)[^1].Point;
                }
                routes++;
                return Json(new { x = end.X, y = end.Y });
            case "position":
                if (scenario == "retry" && routes == 1) return Json(new { x = 2297, y = -824 });
                return Json(new { x = end.X + (scenario == "guest-endpoint-invalid" ? 100 : 0), y = end.Y });
            case "observe":
                Check(paused && signals.Count > 0);
                return Json(++probes switch { 1 => "Unknown", 2 => "Holding", _ => "Solo" });
            default: throw new InvalidDataException(op);
        }
        return "null";
    }
    try
    {
        await GuestScript.ExecuteAsync(script, settings, Sync, Run, limit.Token, module: true);
        Check(observations.Last() == "guest-entered");
        if (scenario == "denied") Check(observations[0] == "guest-entry-denied");
        if (scenario == "offline") Check(observations.Count(o => o == "guest-not-found") == 4);
        if (scenario == "wrong-name") Check(observations[0] == "guest-name-mismatch");
        if (scenario == "late-entry") Check(queries == 1 && observations.SequenceEqual(new[] { "guest-entered" }));
        if (scenario == "blackout") Check(queries == 1 && observations.Count == 1 && missing >= 26);
        Check((scenario is "" or "retry" or "offline" or "denied" or "wrong-name" or "blackout" or "late-entry") && requests == admit && statues == 1 &&
            routes == (scenario == "retry" ? 2 : 1) && probes == 3 &&
            signals.SequenceEqual(new[] { $"positioned:{seat}", $"watch:{seat}:1", $"left:{seat}" }));
    }
    catch (OperationCanceledException) when (scenario == "cancel" && requests == 1 && routes == 0) { }
    catch (Exception) when (error == scenario && ExecutionDiagnostics.Reason(scenario) != null && signals.Count == 0)
    {
        if (scenario == "guest-join-timeout") Check(routes == 0 && requests > 1 && elapsed >= 600000 && observations.Last() == scenario);
    }
    Check(frames == 0);
    Console.WriteLine($"{seat}P {scenario} searches={queries}, requests={requests}, routes={routes}, signals={string.Join(",", signals)}");
}
