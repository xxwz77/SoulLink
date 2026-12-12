using System.IO;
using System.Reflection;
using System.Text.Json;
using SoulLink.Models;
using SoulLink.Services;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
var folder = Directory.CreateTempSubdirectory("SoulLink-Offline-");
Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(folder.FullName, "settings.json"));
ApplicationLog.Configure(folder.FullName);
try
{
    var paint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var ui = new Thread(() =>
    {
        try
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var assembly = typeof(FlowRunner).Assembly;
            Type Resolve(string name) => assembly.GetType("SoulLink.Services." + name, true)!;
            object New(Type type, params object?[] args) => Activator.CreateInstance(type, instance, null, args, null)!;
            var presenterType = assembly.GetType("SoulLink.Rdp.ViewerProof.WpfFramePresenter", true)!;
            var image = new System.Windows.Controls.Image();
            using var presenter = (IDisposable)New(presenterType, image, null, null, null, null, null, null, null);
            var scope = presenterType.GetMethod("BindPresentation", instance)!.Invoke(presenter, [new object(), 1L]);
            presenterType.GetMethod("SetBitmapCoalescing", instance)!.Invoke(presenter, [scope, true]);
            const int bytes = 128 * 128 * 4;
            using var pool = (IDisposable)New(Resolve("DevSustainFrameBuffers"), bytes + 48);
            var mode = Enum.ToObject(Resolve("DevCopyMode"), 0);
            var attempt = New(Resolve("EnduranceAttempt"), Enum.ToObject(Resolve("EnduranceSlot"), 0), Guid.NewGuid());
            byte[] check = new byte[bytes];
            for (long revision = 1; revision <= 512; revision++)
            {
                var lease = pool.GetType().GetMethod("Rent", instance)!.Invoke(pool, [null, mode])!;
                var data = (byte[])lease.GetType().GetProperty("Data", instance)!.GetValue(lease)!;
                data.AsSpan(0, 48).Fill(0xfa);
                data.AsSpan(48).Fill((byte)revision);
                using var frame = (IDisposable)New(Resolve("EnduranceFrame"), attempt, revision, 128, 128, lease, 48, mode, null);
                if (!(bool)presenterType.GetMethod("PostLeased", instance)!.Invoke(presenter, [scope, frame])!)
                    throw new Exception("lease rejected");
                frame.Dispose();
                if (revision % 4 != 0) continue;
                presenterType.GetMethod("Drain", instance)!.Invoke(presenter, null);
                ((System.Windows.Media.Imaging.BitmapSource)image.Source).CopyPixels(check, 512, 0);
                if (check.AsSpan().IndexOfAnyExcept((byte)revision) >= 0) throw new Exception("mixed bitmap");
            }
            Require((long)presenterType.GetProperty("StagingAllocations", instance)!.GetValue(presenter)! == 0,
                "WPF latest frame: 512 decoder leases, 128 pixel checks, no staging allocation");
            paint.SetResult();
        }
        catch (Exception ex) { paint.SetException(ex); }
    });
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    await paint.Task.WaitAsync(TimeSpan.FromSeconds(10));
    var config = new AppConfig();
    var original = new AutomationFlow { Id = "test", AccountId = "local", Name = "original" };
    config.Automations.Add(original);
    var save = typeof(FlowRunner).GetMethod("SaveEditAsync", Hidden)!;
    Task<bool> Edit(string name) => (Task<bool>)save.Invoke(null, [config, original.Id, Array.Empty<string>(),
        (Action)(() => config.Automations[0] = new AutomationFlow { Id = original.Id, AccountId = "local", Name = name })])!;
    Directory.CreateDirectory(ConfigStore.ConfigPath + ".tmp");
    try { await Edit("failure"); throw new Exception("write was expected to fail"); }
    catch (UnauthorizedAccessException) { }
    catch (IOException) { }
    Require(config.Automations.Single() == original, "disk failure restores previously scheduled definition");
    Directory.Delete(ConfigStore.ConfigPath + ".tmp");
    Require(await Edit("saved") && File.ReadAllText(ConfigStore.ConfigPath).Contains("saved"), "success follows durable write");

    var server = typeof(WebServer);
    var queue = server.GetMethod("QueueWorkbenchJob", Hidden)!;
    var requestType = queue.GetParameters()[0].ParameterType;
    var operation = Guid.NewGuid().ToString("N");
    int count = 0;
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Func<object, Task> execute = job =>
    {
        Interlocked.Increment(ref count);
        var finish = server.GetMethod("FinishWorkbenchJob", Hidden)!;
        finish.Invoke(null, [job, Activator.CreateInstance(finish.GetParameters()[1].ParameterType, true, "ok", Array.Empty<string>())]);
        finished.TrySetResult();
        return Task.CompletedTask;
    };
    JsonElement Run(string target, string? revision = null)
    {
        var request = JsonSerializer.Deserialize(JsonSerializer.Serialize(new
        {
            kind = "automation", id = target, revision, accountId = "local", operationId = operation
        }), requestType, JsonSerializerOptions.Web);
        return JsonSerializer.SerializeToElement(queue.Invoke(null, [request, execute, null]));
    }
    var runJob = execute;
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    execute = async job => { await release.Task; await runJob(job); };
    var id = Run("test").GetProperty("runId").GetString();
    var firstOperation = operation;
    operation = Guid.NewGuid().ToString("N");
    Require(!Run("test", "different").GetProperty("ok").GetBoolean(), "pending job rejects conflicting revision");
    Require(Run("test").GetProperty("runId").GetString() == id, "duplicate pending job shares receipt");
    operation = firstOperation;
    release.SetResult();
    await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Require(Run("test").GetProperty("runId").GetString() == id && count == 1, "lost acknowledgement reuses completed job");
    Require(!Run("changed").GetProperty("ok").GetBoolean(), "reused operation cannot select another target");
    for (int i = 0; i < 500; i++) ApplicationLog.Write("RDP", "same message", "session-7");
    ApplicationLog.Write("RDP", "same message", "session-8");
    ApplicationLog.Write("RDP", "recovered", "session-7");
    typeof(ApplicationLog).GetMethod("Flush", Hidden)!.Invoke(null, null);
    var lines = Directory.EnumerateFiles(folder.FullName, "*.log", SearchOption.AllDirectories).SelectMany(File.ReadLines).ToList();
    Require(lines.Count(s => s.Contains("same message")) == 2 && lines.Any(s => s.Contains("共 500 次")) &&
        lines.Any(s => s.Contains("recovered")), "500 duplicate logs summarized and sessions isolated");
}
finally
{
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", null);
    folder.Delete(recursive: true);
}
