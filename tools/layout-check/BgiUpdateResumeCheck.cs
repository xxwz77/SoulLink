using System.Text;
using SoulLink.Services;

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
    Console.WriteLine("BGI update continuation dispatch checks passed.");
}
finally { File.Delete(path); }

static void Check(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

static async Task RejectAsync<T>(Func<Task> attempt) where T : Exception
{
    try { await attempt(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
