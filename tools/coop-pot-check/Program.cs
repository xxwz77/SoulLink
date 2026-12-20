using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SoulLink.CoopSeat;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

static void Check(bool valid, string phase)
{
    if (!valid) throw new InvalidOperationException(phase);
}

// Derive expected meetings from the reviewed route nodes independently
// of the compatibility adapter, including runs of co-located actions.
static string[] Points(string route, bool compact)
{
    using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, route + ".slroute.json")));
    var nodes = json.RootElement.GetProperty("steps").EnumerateArray().ToArray();
    bool Same(int i, int j) => j >= 0 && j < nodes.Length &&
        nodes[j].GetProperty("sync").GetString()!.StartsWith("fight_", StringComparison.Ordinal) &&
        JsonElement.DeepEquals(nodes[i].GetProperty("at"), nodes[j].GetProperty("at"));
    var points = new List<string>();
    for (int i = 0; i < nodes.Length; i++)
    {
        var node = nodes[i];
        if (!compact && node.GetProperty("kind").GetString() == "teleport")
            points.Add(route + "/tp_" + node.GetProperty("id").GetInt32());
        if (node.GetProperty("sync").GetString() is not { Length: > 0 } fight) continue;
        if (!compact || !Same(i, i - 1)) points.Add(route + "/" + fight);
        if (!Same(i, i + 1)) points.Add(route + "/loot_" + fight[6..]);
    }
    points.Add(route + "/end");
    return points.ToArray();
}

foreach (var route in PotRoutes.Hashes.Keys)
{
    var full = Points(route, false);
    foreach (bool compact in new[] { false, true })
    {
        var input = Points(route, compact);
        var plan = new PotSyncPlan(route);
        Check(input.SelectMany(plan.Accept).SequenceEqual(full), "barriers " + route);
        for (int skip = 0; skip < input.Length - 1; skip++)
        {
            // An initial fight is also the legitimate compact format.
            if (skip == 0 && !compact) continue;
            plan = new PotSyncPlan(route);
            foreach (string next in input.Take(skip)) plan.Accept(next);
            try { plan.Accept(input[skip + 1]); throw new InvalidOperationException("accepted skipped point"); }
            catch (InvalidDataException) { }
        }
    }
    var replay = new PotSyncPlan(route);
    foreach (string point in full)
    {
        Check(replay.Accept(point).Single() == point, "full");
        if (point.Contains("/tp_")) Check(replay.Accept(point).Length == 0, "replay");
    }
}

foreach (string mode in new[] { "legacy", "compact", "login", "stale-poll", "stale-report",
                               "peer-abort", "worker-error", "poll-lost", "report-lost", "pickup-timeout", "cancel" })
    await Scenario(mode);
// Exercise the actual heartbeat twice while the slower seat is still
// recovering. Each scenario uses an independent in-memory transport.
await Task.WhenAll(Scenario("double-login"), Scenario("login-abort"), Scenario("login-roster"),
    Scenario("login-failed"), Scenario("login-cancel"));
Console.WriteLine("PASS full and compact pot routes, checkpoint order, replay, rotation, concurrent re-login and failure attribution");

static async Task Scenario(string mode)
{
    using var cancel = new CancellationTokenSource();
    bool concurrent = mode == "double-login" || mode.StartsWith("login-", StringComparison.Ordinal);
    var reasons = new List<string>();
    int heartbeatCount = 0;
    var secondHeartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    string team = Guid.NewGuid().ToString("N");
    string[] members = ["100000001", "100000002", "100000003", "100000004"];
    string[] routes = ["07", "08", "09", "10"];
    int round = 1, generation = 0, skip = 0, passed = 0, attempts = 0, reports = 0, leaves = 0;
    object Status() => new { state = "matched", count = 4, team, members, hosts = members,
        round, host = members[round - 1], passed, generation = mode == "legacy" ? (int?)null : generation, skipRoutes = skip };
    void Regroup() { generation = 1; skip = 1; passed = 0; }
    string[] Expected() => ["ready", "party", .. routes.Skip(skip).SelectMany(route => Points(route, false))];
    object Reply(JsonElement body)
    {
        switch (body.GetProperty("op").GetString())
        {
            case "join":
                Check(body.GetProperty("avatar").GetString() == "未知角色", "blank avatar on join");
                return Status();
            case "poll":
                if (mode == "poll-lost") throw new HttpRequestException();
                if (concurrent && attempts == 1 && generation == 1 && ++heartbeatCount >= 2)
                {
                    secondHeartbeat.TrySetResult();
                    if (mode == "login-abort") return new { state = "aborted" };
                    if (mode == "login-roster") return new { state = "matched", count = 4, team, round, host = members[0],
                        hosts = members, members = members.Reverse().ToArray(), generation, skipRoutes = skip };
                }
                return Status();
            case "meet":
                if (mode == "peer-abort") return new { state = "aborted" };
                Check(body.GetProperty("round").GetInt32() == round && body.GetProperty("generation").GetInt32() == generation &&
                      body.GetProperty("step").GetInt32() == passed + 1 &&
                      body.GetProperty("point").GetString() == Expected()[passed], "unexpected checkpoint");
                ++passed;
                return Status();
            case "report":
                ++reports;
                reasons.Add(body.GetProperty("reason").GetString()!);
                if (mode == "report-lost") throw new HttpRequestException();
                if (mode == "pickup-timeout")
                {
                    Check(body.GetProperty("items")[0].GetProperty("count").GetInt32() == 1, "pickup count");
                    if (reports == 1) throw new TaskCanceledException();
                }
                if (mode is "login" or "stale-report") Regroup();
                return new { state = "reported", generation, skipRoutes = skip };
            case "done":
                Check(passed == Expected().Length, "incomplete round");
                if (round == 4) return new { state = "done", team, round };
                ++round;
                passed = generation = skip = 0;
                return Status();
            case "leave": ++leaves; return new { state = "aborted" };
            default: throw new InvalidOperationException();
        }
    }
    using var http = new HttpClient(new LocalTransport(Reply));
    var api = new CoopRoomSettingsApi(http);
    var job = new Job("", 0, "", members[0], "", [], "", routes, null, Rotation: true);
    async Task Run(string id, string request, Action<string> progress, Func<CancellationToken, Task<IDisposable>> dispatch,
        Func<bool> current, Func<string, CancellationToken, Task> meet, CancellationToken ct)
    {
        ++attempts;
        var task = JsonSerializer.Deserialize<Job>(request)!;
        Check(task.Avatar == "" && task.Members[0] == members[round - 1] && task.Routes.SequenceEqual(routes.Skip(skip)) &&
            task.RideEvents == (mode != "legacy") && task.ReloginUsed == (mode is "login" or "double-login" && attempts > 1), "assignment");
        await meet("ready", ct);
        await meet("party", ct);
        if (mode == "cancel")
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        }
        if (mode == "pickup-timeout" && attempts == 1) progress("ride:item:教官");
        foreach (var route in task.Routes)
        {
            foreach (string point in Points(route, mode == "compact")) await meet(point, ct);
            if (attempts != 1 || route != "07") continue;
            if (mode == "login" || concurrent)
            {
                progress("ride:login-start");
                if (concurrent)
                {
                    Regroup(); // Another seat finished re-login and triggered a new generation.
                    await secondHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(28), ct);
                    if (mode == "login-failed") throw new IOException("worker");
                    if (mode == "login-cancel")
                    {
                        cancel.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    if (mode != "double-login")
                    {
                        await Task.Delay(2000, ct);
                        throw new InvalidOperationException("ignored team change during recovery");
                    }
                }
                await meet("ride:recovered", ct);
                return;
            }
            if (mode == "stale-poll") Regroup();
            if (mode is "stale-poll" or "stale-report" or "worker-error" or "poll-lost" or "report-lost")
                throw new IOException("worker");
        }
    }
    try
    {
        await api.MatchAsync(RemoteLink.CoopOwnerSession, "local", job, null, null, Run,
            _ => throw new InvalidOperationException(), () => true, _ => { }, cancel.Token);
        Check(round == 4 && attempts == (mode is "login" or "double-login" or "stale-poll" or "stale-report" ? 5 : 4), "rotation");
    }
    catch (InvalidDataException ex) when (mode is "peer-abort" or "login-abort" or "login-roster" &&
        ex.Data["SoulLink.GameAutomation.UserMessage"] is string) { }
    catch (IOException ex) when (mode is "worker-error" or "poll-lost" or "report-lost" or "login-failed" && ex.Message == "worker") { }
    catch (OperationCanceledException) when (mode is "cancel" or "login-cancel") { }
    string[] expected = mode switch
    {
        "login" or "double-login" => ["login-retry"],
        "login-failed" => ["login-failed"],
        "stale-report" or "worker-error" or "poll-lost" or "report-lost" => ["execution"],
        "cancel" or "login-cancel" => ["cancelled"],
        "pickup-timeout" => ["", ""],
        _ => []
    };
    if (concurrent) Check(heartbeatCount >= 2 && (mode == "double-login" || attempts == 1), mode + " heartbeat");
    Check(leaves == (mode is "cancel" or "login-cancel" ? 1 : 0) && reasons.SequenceEqual(expected), mode);
}

sealed class LocalTransport(Func<JsonElement, object> reply) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var data = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply(data)) };
    }
}

namespace SoulLink.Services
{
    internal static class RemoteLink { internal static readonly object CoopOwnerSession = new(); }
}

namespace SoulLink.Plugins.CoopDogfood
{
    internal sealed record PotRoom(string? Id, int Capacity, string[] Hosts, string[] Roster);
    internal sealed partial class CoopRoomSettingsApi(HttpClient http)
    {
        private const string RoomPath = "https://example.invalid";
        private readonly HttpClient _http = http;
        private static HttpRequestMessage Request(object session, string path, HttpMethod method) => new(method, path);
        private static void RequireCurrentSession(object session)
        {
            if (session != RemoteLink.CoopOwnerSession) throw new OperationCanceledException();
        }
    }
}
