using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using SoulLink.Services;

if (args is ["--process-probe-fixture"])
{
    Console.ReadLine();
    return;
}

using (var current = Process.GetCurrentProcess())
{
    Check(BgiProcessProbe.TryRead(current, BgiProcessProbe.ReadImage, out string? image) && File.Exists(image),
        "The live process image could not be read");
    await RejectAsync<Win32Exception>(() =>
    {
        BgiProcessProbe.TryRead<bool>(current, _ => throw new Win32Exception(5), out _);
        return Task.CompletedTask;
    });
}

using (var child = StartFixture())
{
    bool observed = BgiProcessProbe.TryRead<int>(child, _ =>
    {
        child.StandardInput.WriteLine();
        Check(child.WaitForExit(5000), "The inert probe fixture did not exit");
        throw new InvalidOperationException("The enumerated process exited before reading its metadata");
    }, out _);
    Check(!observed, "A metadata error from a confirmed exited process blocked the update");
    Check(!BgiProcessProbe.TryRead<int>(child, _ => throw new Exception("An exited process reached inspection"), out _),
        "An already-exited process was returned as live");
}

await CheckAssistantAsync();
await CheckParallelUpdateAsync();
CheckProgress(online: false, targets: 1, backup: false);
CheckProgress(online: true, targets: 3, backup: true);
Console.WriteLine("Assistant shutdown and BGI batch progress checks passed.");

const string original = """
    {"Name":"daily","NextTaskId":"","TaskOrder":["1","2"],"TaskDefinitions":{"1":"first","2":"second"},"TaskEnabledList":{"1":true,"2":true}}
    """;
string path = Path.GetTempFileName();
try
{
    using var source = new MemoryStream(Encoding.UTF8.GetBytes(original));
    var continuation = BgiDragonContinuation.Capture(source, "daily", "second");
    await File.WriteAllTextAsync(path, original + " ");
    int calls = 0;
    Task<(bool Ok, int Pid)> Start()
    {
        calls++;
        Check(File.ReadAllText(path).Contains("\"NextTaskId\":\"2\""), "The continuation was not persisted before launch");
        return Task.FromResult((false, 123));
    }

    await RejectAsync<InvalidDataException>(() => continuation.LaunchOnceAsync(path, Start, result => result.Pid > 0, () => true));
    Check(calls == 0, "A failed continuation write reached the launcher");

    await File.WriteAllTextAsync(path, original);
    var attempt = await continuation.LaunchOnceAsync(path, Start, result => result.Pid > 0, () => true);
    Check(!attempt.Ok && attempt.Pid == 123, "Process creation concealed a failed foreground confirmation");
    Check(File.ReadAllText(path).Contains("\"NextTaskId\":\"2\""), "A started process lost its pending continuation");

    // BetterGI can consume and clear the marker before another retry of the same update.
    await File.WriteAllTextAsync(path, original);
    await RejectAsync<InvalidOperationException>(() => continuation.LaunchOnceAsync(path, Start, result => result.Pid > 0, () => true));
    Check(calls == 1, "Retry dispatched a continuation that could already have been consumed");
    Console.WriteLine("BGI process exit and update continuation checks passed.");
}
finally { File.Delete(path); }

static void Check(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

static Process StartFixture()
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        CreateNoWindow = true,
    };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add("--process-probe-fixture");
    return Process.Start(start) ?? throw new InvalidOperationException("Could not start the inert probe fixture");
}

static async Task RejectAsync<T>(Func<Task> attempt) where T : Exception
{
    try { await attempt(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task CheckAssistantAsync()
{
    var shutdown = new BgiAssistantShutdown();
    int created = 0, disposed = 0, stopped = 0, scans = 0;
    List<Assistant> Found()
    {
        ++created;
        return [new Assistant(() => ++disposed)];
    }
    Task Stop(Assistant assistant, CancellationToken token)
    {
        ++stopped;
        return Task.CompletedTask;
    }

    // BGI is still up. Delay the stability check until after it exits.
    await shutdown.CloseAsync(Found, () => { }, Stop, _ => { }, false, default);
    Check(stopped == 1 && disposed == 1, "The first shutdown did not release its snapshot");
    // Empty once, then relaunched during shutdown. A second click must not be needed.
    await shutdown.CloseAsync(() => ++scans == 2 ? Found() : [], () => { }, Stop, _ => { }, true, default);
    Check(scans >= 4 && stopped == 2 && disposed == 2, "A relaunched assistant escaped the same update");
    // Another launch during backup is found at the pre-copy checkpoint.
    scans = 0;
    await shutdown.CloseAsync(() => ++scans == 1 ? Found() : [], () => { }, Stop, _ => { }, true, default);
    Check(stopped == 3 && disposed == 3 && scans >= 3, "Pre-copy check did not settle");
    await RejectAsync<InvalidOperationException>(() => shutdown.CloseAsync(Found, () => { }, Stop, _ => { }, true, default));
    Check(stopped == 5 && created == disposed, "The per-installation limit or handle cleanup failed");

    int checks = 0;
    await RejectAsync<UnauthorizedAccessException>(() => new BgiAssistantShutdown().CloseAsync(Found, () =>
    {
        if (++checks == 2) throw new UnauthorizedAccessException();
    }, Stop, _ => { }, true, default));
    Check(stopped == 5 && created == disposed, "Permission revocation did not prevent shutdown");
    using var cancel = new CancellationTokenSource();
    await RejectAsync<OperationCanceledException>(() => new BgiAssistantShutdown().CloseAsync(() =>
    {
        cancel.Cancel();
        return Found();
    }, () => { }, Stop, _ => { }, true, cancel.Token));
    Check(stopped == 5 && created == disposed, "A cancelled update acted on a snapshot");
    await new BgiAssistantShutdown().CloseAsync<Assistant>(() => [], () => { }, Stop, _ => { }, true, default);
    Check(stopped == 5, "An empty snapshot should be a no-op");

    int attempts = 0, probes = 0;
    await new BgiAssistantShutdown().CloseAsync(() => ++probes <= 2 ? Found() : [], () => { }, (_, _) =>
    {
        if (++attempts == 1) throw new BgiAssistantShutdown.StopFailed("first stop failed", new Win32Exception(5));
        return Task.CompletedTask;
    }, _ => { }, true, default);
    Check(attempts == 2 && probes >= 4 && created == disposed, "A failed first stop did not re-check and recover");
    attempts = 0;
    await RejectAsync<BgiAssistantShutdown.StopFailed>(() => new BgiAssistantShutdown().CloseAsync(Found,
        () => { }, (_, _) =>
        {
            ++attempts;
            throw new BgiAssistantShutdown.StopFailed("still denied", new Win32Exception(5));
        }, _ => { }, true, default));
    Check(attempts == 2 && created == disposed, "Persistent failure should stop with its original error");
}

static async Task CheckParallelUpdateAsync()
{
    // Two independent installations. One assistant is already gone on the second
    // snapshot, the other's BGI scan sees an unrelated PID in its exit window.
    var progress = new BgiUpdater.BatchProgress(null, online: false);
    progress.Preparing(true);
    Check(progress.Percent == 40, "Unexpected local preparation progress");
    await Task.WhenAll(Task.Run(() => Prepare(1)), Task.Run(() => Prepare(2)));
    progress.StartCopy(1, 2, false);
    progress.FileWritten();
    progress.FileWritten();
    Check(progress.Result(2, 2, false).Percent == 100, "One batch required a second update");

    async Task Prepare(int account)
    {
        int stops = 0, assistantScans = 0, bgiScans = 0, disposed = 0, created = 0;
        Probe New(int id) { created++; return new Probe(id, () => disposed++); }
        List<Probe> Assistants() => BgiUpdateProcessScan.Find("assistant",
            () => ++assistantScans switch
            {
                1 => new[] { New(account) },
                2 when account == 1 => new[] { New(-1) },
                _ => Array.Empty<Probe>()
            }, p => p.Pid, p => p.Pid < 0 ? throw new Win32Exception(5) : (p.Pid == account, null),
            _ => false, default);
        var shutdown = new BgiAssistantShutdown();
        await shutdown.CloseAsync(Assistants, () => { }, (p, _) =>
        {
            Check(p.Pid == account && ++stops == 1, "Repeated stop or crossed account");
            return Task.CompletedTask;
        }, _ => { }, false, default);

        var bgi = BgiUpdateProcessScan.Find("BGI",
            () => ++bgiScans == 1 && account == 2 ? new[] { New(account), New(-2) } : new[] { New(account) },
            p => p.Pid, p => p.Pid < 0 ? throw new InvalidOperationException("other process exiting") : (true, null),
            _ => false, default);
        Check(bgi.Count == 1 && bgi[0].Pid == account && disposed == created - 1, "Stale scan survived");
        bgi[0].Dispose();
        await shutdown.CloseAsync(Assistants, () => { }, (_, _) => throw new Exception("second stop"),
            _ => { }, true, default);
        Check(stops == 1 && created == disposed && bgiScans == account && assistantScans == 5 - account,
            "Incorrect scan count or handle leak");
    }

    int reads = 0;
    void Scan(Func<Probe,(bool, string?)> inspect, CancellationToken ct = default) =>
        BgiUpdateProcessScan.Find("BGI", () => new[] { new Probe(++reads, () => { }) }, p => p.Pid, inspect, _ => false, ct);
    await RejectAsync<InvalidOperationException>(() => { Scan(_ => throw new Win32Exception(5)); return Task.CompletedTask; });
    Check(reads == 4, "Persistent access denial was ignored or retried without bound");
    await RejectAsync<InvalidOperationException>(() => { Scan(_ => (false, "owner conflict")); return Task.CompletedTask; });
    Check(reads == 5, "Ownership conflict was retried");
    using var stop = new CancellationTokenSource();
    await RejectAsync<OperationCanceledException>(() =>
    {
        Scan(_ => { stop.Cancel(); throw new Win32Exception(5); }, stop.Token);
        return Task.CompletedTask;
    });
    Check(reads == 6, "Cancellation allowed another scan");
    Check(BgiUpdateProcessScan.IsOriginalRunning(1, 10, 1, 10, false) &&
        !BgiUpdateProcessScan.IsOriginalRunning(1, 10, 1, 10, true), "Original handle not honored");
    foreach (int id in new[] { 1, 2 })
        await RejectAsync<InvalidOperationException>(() =>
        {
            BgiUpdateProcessScan.IsOriginalRunning(1, 10, id, 20, true);
            return Task.CompletedTask;
        });
    Console.WriteLine("PASS single parallel batch, stale assistant and BGI scans, denied access, owner, cancellation, PID reuse and restart");
}

static void CheckProgress(bool online, int targets, bool backup)
{
    var sink = new ProgressSink();
    var batch = new BgiUpdater.BatchProgress(sink, online);
    Check(batch.Percent == 0, "A new attempt inherited the last progress value");
    if (online)
    {
        foreach (int value in new[] { 0, 50, 99, 100 }) batch.Report(value);
        Check(batch.Percent is > 0 and < 100, "The download completed the entire update");
    }
    batch.Waiting();
    foreach (string line in new[] { "  0M Scan", "  0%", " 42% 128 - photo", "100% 1092 - file" })
        if (BgiUpdater.ReadExtractionPercent(line) is int percent) batch.Extracting(percent);
    Check(BgiUpdater.ReadExtractionPercent(" 42% 128 - photo") == 42 &&
        BgiUpdater.ReadExtractionPercent("  0M Scan") == null &&
        BgiUpdater.ReadExtractionPercent("garbage 99%") == null &&
        BgiUpdater.ReadExtractionPercent("101%") == null, "Invalid 7za progress parsing");
    batch.Preparing(true);
    Check(batch.Result(0, targets, false).Percent < 100, "Preparation failure looked successful");
    if (backup) batch.BackingUp();
    const int files = 1101;
    batch.StartCopy(files, targets, backup);
    int before = batch.Percent;
    Parallel.For(0, files * targets / 2, _ => batch.FileWritten());
    Check(batch.Percent > before && batch.Percent < 100, "Copy progress did not move within an installation");
    Parallel.For(files * targets / 2, files * targets, _ => batch.FileWritten());
    Check(sink.Values.Last().Text.Contains($"{files * targets}/{files * targets}"), "Lost a completed file");
    batch.Restarting();
    batch.CleaningUp();
    Check(sink.Values.Count < 120 && sink.Values.All(p => p.Percent is >= 0 and < 100)
        && sink.Values.Select(p => p.Percent).SequenceEqual(sink.Values.Select(p => p.Percent).Order()),
        "Progress flooded, regressed or reached 100% early");
    Check(batch.Result(targets - 1, targets, false).Percent < 100 &&
        batch.Result(targets, targets, true).Percent < 100 && batch.Result(0, 0, false).Percent < 100 &&
        batch.Result(targets, targets, false).Percent == 100, "Incorrect final update status");
}

sealed class Probe(int pid, Action dispose) : IDisposable
{
    public int Pid => pid;
    public void Dispose() => dispose();
}

sealed class Assistant(Action dispose) : IDisposable
{
    public void Dispose() => dispose();
}

sealed class ProgressSink : IProgress<BgiUpdater.Progress>
{
    public List<BgiUpdater.Progress> Values { get; } = [];
    public void Report(BgiUpdater.Progress value) => Values.Add(value);
}
