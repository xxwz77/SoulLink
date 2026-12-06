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
