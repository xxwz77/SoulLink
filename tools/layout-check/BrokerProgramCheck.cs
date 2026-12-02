using System.Diagnostics;
using System.IO.Pipes;
using SoulLink.Services;
using Wire = SoulLink.Services.BrokerProgramProtocol;

static void Check(bool passed, string check)
{
    if (!passed) throw new InvalidOperationException(check);
}

var request = new Wire.Request(Guid.NewGuid(), Wire.StartCommand, 77, "S-1-5-21-1-2-3-1001",
    @"C:\Test Programs\Sample.exe", "--sample", HostPid: 123, Nonce: new string('a', 32));
Check(Wire.IsValidRequest(request), "ordinary executable and explicit slot accepted");
foreach (string path in new[] { @"\share\app.exe", @"\\?\C:\sample.exe", @"C:\app.exe:stream", @"C:\a\..\app.exe",
    @"C:\sample.bat", @"C:\BetterGI.exe", @"C:\PowerShell.exe", @"C:\SoulLink.Agent.exe", @"C:app.exe" })
    Check(!Wire.IsValidRequest(request with { ExePath = path }), "rejected executable " + path);
Check(!Wire.IsValidRequest(request with { OwnerSid = "" }) && !Wire.IsValidRequest(request with { HostPid = 0 })
    && !Wire.IsValidRequest(request with { SessionId = 0 }) && !Wire.IsValidRequest(request with { Operation = "run" }),
    "target, authenticated host and explicit operation are required");
using (var self = Process.GetCurrentProcess())
    Check(!Wire.MatchesProtectedImage(self.SafeHandle, request.ExePath), "the harness process cannot impersonate a fixed image");

var journal = new BrokerProgramJournal();
int dispatched = 0;
Wire.Reply Launch(Wire.Request incoming)
    => new(incoming.Id, Wire.Launched, Pid: ++dispatched);

var status = request with { Operation = Wire.StatusCommand, ExePath = "", Arguments = "" };
string pipeName = "SoulLink.BrokerProgramCheck." + Guid.NewGuid().ToString("N");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

async Task ServeLostReplyAsync()
{
    await server.WaitForConnectionAsync(deadline.Token);
    var payload = await BgiQueuePipe.ReadAsync<Wire.Request>(server, deadline.Token);
    var launched = journal.Dispatch(42, 5, payload, () => Launch(payload));
    Check(launched.Pid == 1, "model creates one process");
    server.Disconnect();
    await server.WaitForConnectionAsync(deadline.Token);
    var query = await BgiQueuePipe.ReadAsync<Wire.Request>(server, deadline.Token);
    var known = journal.Dispatch(42, 5, query, () => throw new Exception("status must not start"));
    await BgiQueuePipe.WriteAsync(server, known, deadline.Token);
}

var simulatedBroker = ServeLostReplyAsync();
using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
{
    await client.ConnectAsync(deadline.Token);
    await BgiQueuePipe.WriteAsync(client, request, deadline.Token);
    try { await BgiQueuePipe.ReadAsync<Wire.Reply>(client, deadline.Token); throw new Exception("reply should be dropped"); }
    catch (EndOfStreamException) { }
}
using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
{
    await client.ConnectAsync(deadline.Token);
    await BgiQueuePipe.WriteAsync(client, status, deadline.Token);
    var known = await BgiQueuePipe.ReadAsync<Wire.Reply>(client, deadline.Token);
    Check(known.Recorded && known.Code == Wire.Launched && known.Id == request.Id && known.Pid == 1, "lost reply recovered by request ID");
}
await simulatedBroker;
Check(journal.Dispatch(42, 5, request, () => Launch(request)).Pid == 1 && dispatched == 1, "duplicate start does not re-run");
Check(journal.Dispatch(42, 5, request with { Arguments = "--changed" }, () => Launch(request)).Code == Wire.Denied,
    "request ID cannot be rebound to another command");
Check(journal.Dispatch(42, 5, status with { OwnerSid = "S-1-5-21-1-2-3-1002" }, () => Launch(request)).Code == Wire.Denied,
    "status is bound to the exact target SID");
var untrusted = journal.Dispatch(42, 6, status, () => Launch(request));
Check(untrusted.Code == Wire.Unknown && !untrusted.Recorded && !untrusted.CanFallback, "same numeric PID with a new start time cannot read old launch");
var uncertain = request with { Id = Guid.NewGuid() };
var failed = journal.Dispatch(42, 5, uncertain, () => throw new IOException("simulated ambiguous failure"));
Check(failed.Code == Wire.Unknown && !failed.CanFallback &&
    journal.Dispatch(42, 5, uncertain, () => Launch(uncertain)).Code == Wire.Unknown && dispatched == 1,
    "ambiguous launch result blocks recovery by rerun");

var samples = new double[200];
for (int i = -100; i < samples.Length; i++)
{
    var sample = request with { Id = Guid.NewGuid() };
    long start = Stopwatch.GetTimestamp();
    journal.Dispatch(42, 5, sample, () => Launch(sample));
    journal.Dispatch(42, 5, sample with { Operation = Wire.StatusCommand }, () => throw new Exception("status must not start"));
    if (i >= 0) samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
Array.Sort(samples);
Console.WriteLine($"Broker request journal passed. In-process synthetic start + lookup P50 {samples[99]:F4} ms, P95 {samples[189]:F4} ms.");
