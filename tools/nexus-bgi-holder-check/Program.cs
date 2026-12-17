using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

// Drive one poll at a time. No live network, Windows session or launcher.
var temp = Directory.CreateTempSubdirectory("SoulLink-HolderCheck-");
try
{
    string file = Path.Combine(temp.FullName, "receiver.json");
    var transport = new PollTransport();
    var target = new HostedLaunchTarget("local_account", "local_revision");
    int calls = 0;
    var entered = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource<HostedLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<HostedLaunchResult> Launch(HostedLaunchTarget selected, Func<bool> allowed, CancellationToken ct)
    {
        Check(selected == target && allowed(), "local binding");
        calls++;
        entered.TrySetResult(allowed);
        return finish.Task.WaitAsync(ct);
    }

    using var agent = new HostLaunchAgent(file, transport, null, Launch);
    await agent.PairAsync("https://room.invalid", new string('0', 32), "test", default);
    var pair = agent.Settings.Pairings.Single();
    var action = new LocalHostAction("act", "sample", "", "", false, Uid: "123",
        AllowedDeviceIds: [pair.DeviceId], HostedTarget: target);
    agent.SaveAction(action);
    var job = new HostLaunchJob("start", action.Id, Uid: action.Uid, RoomCode: pair.RoomCode, LeaseId: "lease");
    async Task Poll(HostLaunchJob next)
    {
        transport.Job = next;
        await agent.PollAsync(pair, default);
    }

    await Poll(job with { RequestId = "wrong_uid", Uid = "456" });
    await Poll(job with { RequestId = "wrong_room", RoomCode = "other" });
    await Poll(job with { RequestId = "close", Operation = "close" });
    Check(calls == 0 && agent.TrySuspendHosted(), "invalid requests rejected");
    await Poll(job);
    Check(calls == 0 && agent.Settings.Pairings.Single().Receipt?.Deferred == true, "suspension");
    agent.ResumeHosted();
    var running = Poll(job);
    var authorized = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(!agent.TrySuspendHosted(), "busy update deferred");
    var run = agent.Settings.Runs[action.Id];
    Reject(() => agent.ConfirmIdleExit(action.Id, run));
    Reject(() => agent.RemoveIdleAction(action.Id));
    agent.Paused = true;
    Check(!authorized(), "authorization revoked");
    finish.SetResult(new(HostedLaunchOutcome.Unknown, "unknown"));
    await running;
    agent.Paused = false;
    Check(agent.TrySuspendHosted(), "idle update allowed");
    await agent.StopHostedAsync();

    var after = new PollTransport { Job = job with { RequestId = "again", LeaseId = "new_lease" } };
    using var restarted = new HostLaunchAgent(file, after, null, Launch);
    await restarted.PollAsync(pair, default);
    Check(calls == 1 && restarted.Settings.Runs[action.Id] == run, "unknown launch survives restart without replay");
    restarted.ConfirmIdleExit(action.Id, run);
    restarted.RemoveIdleAction(action.Id);
    Check(restarted.Settings.Actions.Count == 0, "confirmed removal");
}
finally { temp.Delete(recursive: true); }

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

static void Reject(Action edit)
{
    try { edit(); }
    catch (InvalidOperationException) { return; }
    throw new Exception("In-flight reservation was removed");
}

sealed class PollTransport : HttpMessageHandler
{
    public HostLaunchJob? Job { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Job == null)
            return new() { Content = JsonContent.Create(new HostLaunchPairReply("device", "fixture", "room")) };
        string body = await request.Content!.ReadAsStringAsync(ct);
        if (body.Contains("local_account") || body.Contains("local_revision"))
            throw new Exception("Local binding escaped into poll");
        return new() { Content = JsonContent.Create(new HostLaunchNext(Job, "room")) };
    }
}
