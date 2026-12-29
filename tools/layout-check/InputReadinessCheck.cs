using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SoulLink.Services;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
}
// Both pipe endpoints run in this process. Use its actual login for the
// handshake; the mismatched reply below still tests rejection independently.
int session = Process.GetCurrentProcess().SessionId;
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(12));
var ct = lifetime.Token;
var commands = new ConcurrentQueue<string>();
var moves = new ConcurrentQueue<(int X, int Y)>();
var programs = new ConcurrentQueue<string>();
var claimedSession = session;
string startCode = "UNCONFIRMED";
using var relay = new RelayClient(Environment.UserName, session);
using var input = new SessionInput(relay);
var listening = relay.ListenAsync(timeoutMs: 3000);
using var device = new NamedPipeClientStream(".", relay.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
using var events = new NamedPipeClientStream(".", relay.PipeName + "_Events", PipeDirection.Out, PipeOptions.Asynchronous);
await Task.WhenAll(device.ConnectAsync(ct), events.ConnectAsync(ct));

async Task MockAgent()
{
    using var reader = new StreamReader(device, new UTF8Encoding(false), leaveOpen: true);
    using var writer = new StreamWriter(device, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    while (await reader.ReadLineAsync(ct) is { } raw)
    {
        using var json = JsonDocument.Parse(raw);
        string command = json.RootElement.GetProperty("Cmd").GetString()!;
        commands.Enqueue(command);
        if (command is "moverel" or "lookrel")
        {
            Check(json.RootElement.GetProperty("NoReply").GetBoolean(), "relative moves are one-way");
            moves.Enqueue((json.RootElement.GetProperty("Dx").GetInt32(), json.RootElement.GetProperty("Dy").GetInt32()));
            continue;
        }
        if (command == "launchProgram")
        {
            var item = json.RootElement.GetProperty("Program");
            var id = item.GetProperty("Id").GetGuid();
            string method = item.GetProperty("Operation").GetString()!;
            programs.Enqueue(method);
            bool query = method == "status";
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { ProgramResult = new
            {
                Id = id, Code = query ? "LAUNCHED" : startCode, Pid = query ? 812 : 0,
                Message = "synthetic", Recorded = query
            }}));
        }
        else
        {
            bool ready = command is "inputready" or "ping";
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
                { Ok = true, DesktopOk = ready, SessionId = claimedSession, ScreenWidth = 1920, ScreenHeight = 1080,
                    SoftwareLookSupported = command == "ping" }));
        }
    }
}
var agent = MockAgent();
Check((await listening).ok, "synthetic agent handshake");

for (int i = 0; i < 24; i++)
    Check((await input.CheckUsableAsync()).usable, "new agent ready");
while (commands.TryDequeue(out _)) { }
claimedSession++;
Check(!(await input.CheckUsableAsync()).usable && commands.SequenceEqual(new[] { "inputready" }), "mismatched session fails, no movement or secondary probes");
claimedSession--;
while (commands.TryDequeue(out _)) { }

// Wait for an opposite-direction movement on the other side of the actual
// pipe. The peer only records commands; it never submits input to Windows.
using (var queue = new LookInputQueue(() => input, () => 1.0))
{
    for (int n = 1; n <= 32; n++)
    {
        queue.EnqueueMove(n, -n);
        while (moves.Count < n) await Task.Delay(1, ct);
    }
    Check(moves.SequenceEqual(Enumerable.Range(1,32).Select(n => (n,-n))), "relative motion arrived in order");
    Check((await input.CheckUsableAsync()).usable, "one-way moves do not displace the following reply");
    var software = typeof(LookInputQueue).GetMethod("EnqueueSoftwareMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
    software.Invoke(queue,[37,-12]);
    while (moves.Count < 33) await Task.Delay(1, ct);
    Check(moves.Last() == (37,-12) && commands.Last() == "lookrel", "software motion uses cursor-aware command");
    Check((await input.CheckUsableAsync()).usable, "software movement does not consume a reply");
    Check(!commands.Any(c=>c is "move" or "click" or "down" or "up"), "motion never replays pointer clicks");
    Console.WriteLine("Verified cursor-aware motion without additional click or positioning commands.");
}
Console.WriteLine("32 relative movements verified at the receiving end of the isolated named pipe.");
while (commands.TryDequeue(out _)) { }

var one = new double[200];
var four = new double[200];
for (int i = 0; i < one.Length; i++)
{
    long started = Stopwatch.GetTimestamp();
    Check((await input.CheckUsableAsync()).usable, "new agent ready");
    one[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
Check(commands.Count == one.Length && commands.All(c => c == "inputready"), "new readiness is exactly one read-only command per attempt");

for (int i = 0; i < four.Length; i++)
{
    long started = Stopwatch.GetTimestamp();
    await relay.CursorAsync();
    await relay.CursorAsync();
    await relay.MoveAsync(960,540);
    await relay.CursorAsync();
    four[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
Array.Sort(one); Array.Sort(four);

var support = typeof(RelayClient).GetField("_brokerProgramSupported", BindingFlags.Instance | BindingFlags.NonPublic)!;
var launch = typeof(RelayClient).GetMethod("TryLaunchOrdinaryProgramAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
async Task<object?> TryProgram(Func<bool>? authorize = null)
{
    var job = (Task)launch.Invoke(relay, ["S-1-5-21-1-2-3-1001", @"C:\Synthetic\App.exe", "", ct, authorize])!;
    await job;
    return job.GetType().GetProperty("Result")!.GetValue(job);
}
Check(await TryProgram() == null && programs.IsEmpty, "old broker/agent compatibility skips the endpoint");
support.SetValue(relay, true);
var recovery = await TryProgram();
Check(recovery?.GetType().GetProperty("Pid")!.GetValue(recovery) is 812 && programs.SequenceEqual(new[] { "start", "status" }),
    "client recovers lost launch confirmation via status without a second start");
while (programs.TryDequeue(out _)) { }
var denied = await TryProgram(() => false);
Check(denied?.GetType().GetProperty("Code")!.GetValue(denied) is "DENIED" && programs.IsEmpty,
    "authorization rechecked at the actual write, with no request dispatched");
startCode = "UNAVAILABLE";
Check(await TryProgram() == null && programs.SequenceEqual(new[] { "start" }), "authenticated unavailable result permits legacy before dispatch");
Console.WriteLine($"Synthetic local named-pipe I/O 200 samples: 1 read-only P50 {one[99]:F3} ms P95 {one[189]:F3} ms, old 4 exchanges P50 {four[99]:F3} ms P95 {four[189]:F3} ms.");
Console.WriteLine("Input and launch compatibility and ambiguous result checks passed. No input or process creation was issued.");
lifetime.Cancel();
try { await agent; }
catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
