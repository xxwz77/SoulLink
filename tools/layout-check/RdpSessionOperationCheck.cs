using SoulLink.Services;
using System.Net;
using System.Net.Sockets;

const string expectedSid = "S-1-5-21-123-456-789-1001";
const string anotherSid = "S-1-5-21-123-456-789-1002";
const uint consoleId = 1;
var expected = new RdpSessionOperation.Session(7, expectedSid, 123456, 2, "rdp-tcp#7", "Active");
var disconnected = expected with { State = "Disc", Station = "" };
var detached = disconnected with { Protocol = 0 };
var physical = expected with { Id = (int)consoleId, Station = "Console", Protocol = 0 };
var otherUser = expected with { Id = 8, OwnerSid = anotherSid };

Check(RdpSessionOperation.IsLocalHost(null) && RdpSessionOperation.IsLocalHost("127.0.0.7") &&
    RdpSessionOperation.IsLocalHost("[::ffff:127.0.0.9]") && !RdpSessionOperation.IsLocalHost("192.0.2.5") &&
    !RdpSessionOperation.IsLocalHost("another-computer.local"), "only expressly local host settings are eligible for local operations");
var adapterAddress = IPAddress.Parse("192.0.2.25");
var otherAddress = IPAddress.Parse("192.0.2.26");
Task<IPAddress[]> NeverResolve(string _, CancellationToken ct) => throw new InvalidOperationException("unexpected lookup");
Check(await RdpSessionOperation.IsVerifiedFileDropHostAsync("127.0.0.7", NeverResolve)
    && await RdpSessionOperation.IsVerifiedFileDropHostAsync("[::ffff:127.0.0.9]", NeverResolve)
    && await RdpSessionOperation.IsVerifiedFileDropHostAsync("[::1]", NeverResolve)
    && await RdpSessionOperation.IsVerifiedFileDropHostAsync("localhost.", NeverResolve),
    "file drop accepts explicit loopback names and literals without a lookup");
Check(!await RdpSessionOperation.IsVerifiedFileDropHostAsync("", NeverResolve)
    && !await RdpSessionOperation.IsVerifiedFileDropHostAsync("another-computer.local", NeverResolve)
    && !await RdpSessionOperation.IsVerifiedFileDropHostAsync(adapterAddress.ToString(), NeverResolve),
    "file drop does not resolve other names or allow explicit LAN addresses");
Check(await RdpSessionOperation.IsVerifiedFileDropHostAsync(Environment.MachineName,
        (_, _) => Task.FromResult(new[] { adapterAddress.MapToIPv6(), IPAddress.Loopback }), () => [adapterAddress]),
    "local Windows computer name binds only when all answers are on this device");
Check(!await RdpSessionOperation.IsVerifiedFileDropHostAsync(Environment.MachineName,
        (_, _) => Task.FromResult(new[] { adapterAddress, otherAddress }), () => [adapterAddress])
    && !await RdpSessionOperation.IsVerifiedFileDropHostAsync(Environment.MachineName,
        (_, _) => Task.FromResult(Array.Empty<IPAddress>()), () => [adapterAddress])
    && !await RdpSessionOperation.IsVerifiedFileDropHostAsync(Environment.MachineName,
        (_, _) => Task.FromException<IPAddress[]>(new SocketException()), () => [adapterAddress]),
    "conflicting, empty and failed computer-name answers do not bind a file drop");
foreach (var (host, paired, local) in new (string?, bool, bool)[]
{
    (null, false, true), (" ", false, true), ("localhost", false, true), ("127.0.0.7", false, true),
    ("[::1]", false, true), ("[::ffff:127.0.0.9]", false, true), (Environment.MachineName, false, true),
    ("192.0.2.5", false, false), ("another-computer.local", false, false), (".", false, false),
    ("[]", false, false), ("192.0.2.5", true, false),
    ("127.0.0.7", true, false), (null, true, false)
})
{
    // The local Windows account deliberately matches the configured RDP login in every case.
    var sameName = RdpSessionOperation.UsesLocalSession(host, paired)
        ? RdpSessionOperation.Select([expected], expectedSid, 7, consoleId).session : null;
    Check((sameName == expected) == local, $"host {host ?? "<auto>"}, paired {paired}, same-name local session {local}");
}
Check(RdpSessionOperation.Select([disconnected, otherUser], expectedSid, 0, consoleId).session == disconnected,
    "a disconnected RDP session is selected by its exact Windows SID");
Check(RdpSessionOperation.Select([detached], expectedSid, 7, consoleId, forConnection: true).session == detached
    && RdpSessionOperation.Select([detached], expectedSid, 7, consoleId).error != null
    && RdpSessionOperation.Select([detached], expectedSid, 7, 7, forConnection: true).error != null,
    "an off-console login with a cleared protocol and station is eligible for reconnect only");
Check(RdpSessionOperation.Select([physical], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected with { Id = (int)consoleId }], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected], expectedSid, 0, uint.MaxValue).error != null,
    "physical console, inconsistent protocol, and unknown physical-console ID are rejected");
Check(RdpSessionOperation.Select([expected, expected with { Id = 12 }], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected, expected with { Id = 12 }], expectedSid, 7, consoleId).session == expected,
    "an ambiguous user must have an exact configured session ID");
Check(RdpSessionOperation.Select([null], expectedSid, 0, consoleId).error != null,
    "an unverified session cannot be used as a logoff target");

(RdpSessionOperation.Session? session, string? error) FindForConnection(string user, string login, int configuredId)
{
    if (user != "fixture" || login != @"FIXTURE\fixture") return (null, "the two Windows principals do not agree");
    return RdpSessionOperation.Select([expected, expected with { Id = 12 }], expectedSid, configuredId, consoleId);
}
Check(RdpSessionOperation.FindConnectionTarget("fixture", @"FIXTURE\fixture", 7, 12, null, FindForConnection).session == expected,
    "preconnect uses a unique configured session even when the legacy discovery hint points elsewhere");
Check(RdpSessionOperation.FindConnectionTarget("fixture", @"FIXTURE\fixture", 0, 7, null, FindForConnection).error != null,
    "preconnect does not use an opportunistic ID to select between two logins of an unpinned account");
Check(RdpSessionOperation.FindConnectionTarget("fixture", "another-user", 7, 7, null, FindForConnection).error != null,
    "preconnect requires the configured account and the RDP login to agree");
Check(RdpSessionOperation.FindConnectionTarget("fixture", "fixture", 0, 7, null,
        (_, _, _) => (expected with { Id = 12 }, null)).error != null,
    "preconnect rejects a changed session ID for an unpinned account");
Check(RdpSessionOperation.FindConnectionTarget("fixture", @"FIXTURE\fixture", 7, 7, expected,
        (_, _, _) => (disconnected, null)).session == disconnected,
    "the same authorized login can change from active to disconnected without reauthorizing another login");
Check(RdpSessionOperation.FindConnectionTarget("fixture", @"FIXTURE\fixture", 7, 7, expected,
        (_, _, _) => (expected with { LogonTime = expected.LogonTime + 1 }, null)).error != null,
    "preconnect rejects a new login at the same session ID before preparing the connection");
Check(RdpSessionOperation.FindConnectionTarget("fixture", @"FIXTURE\fixture", 7, 7, expected,
        (_, _, _) => RdpSessionOperation.Select([expected with { State = "Unknown" }], expectedSid, 7, consoleId)).error != null,
    "unknown RDP connection state cannot become the preconnect target");

int applications = 0;
bool StubApply(int id)
{
    Check(id == expected.Id, "the native boundary receives only the verified session ID");
    applications++;
    return true;
}

var result = RdpSessionOperation.Commit(expected, () => true, _ => disconnected, () => consoleId, StubApply, disconnect: true);
Check(result.ok && applications == 0, "startup reuses a disconnected session without requesting a second disconnect");
result = RdpSessionOperation.Commit(expected, () => true, _ => detached, () => consoleId, StubApply, disconnect: true);
Check(result.ok && applications == 0, "a disconnected login with cleared RDP metadata makes no call to Windows");
result = RdpSessionOperation.Commit(expected, () => true, _ => detached with { State = "Active" }, () => consoleId,
    StubApply, disconnect: true);
Check(!result.ok && applications == 0, "an active session with cleared RDP metadata is never disconnected");
result = RdpSessionOperation.Commit(expected, () => true, _ => expected, () => consoleId, StubApply, disconnect: true);
Check(result.ok && applications == 1, "an active session is disconnected only after verification");
result = RdpSessionOperation.Commit(expected, () => true, _ => expected with { LogonTime = expected.LogonTime + 1 },
    () => consoleId, StubApply, disconnect: true);
Check(!result.ok && applications == 1, "after the host probe, a reused session ID cannot be disconnected");

foreach (var changed in new[] { expected with { OwnerSid = anotherSid }, expected with { LogonTime = 123457 },
    expected with { Protocol = 0 }, expected with { State = "Down" } })
{
    result = RdpSessionOperation.Commit(expected, () => true, _ => changed, () => consoleId, StubApply);
    Check(!result.ok && applications == 1, "the destructive boundary rejects changed evidence: " + changed);
}
result = RdpSessionOperation.Commit(expected, () => true, _ => expected, () => (uint)expected.Id, StubApply);
Check(!result.ok && applications == 1, "a session that became the physical console is protected");
bool authorized = true;
result = RdpSessionOperation.Commit(expected, () => authorized, _ => { authorized = false; return expected; }, () => consoleId, StubApply);
Check(!result.ok && applications == 1, "permission is rechecked immediately before application");
result = RdpSessionOperation.Commit(expected, () => true, _ => disconnected, () => consoleId, StubApply);
Check(result.ok && applications == 2, "a verified off-console logoff calls only the injected test boundary");
result = RdpSessionOperation.Commit(detached, () => true, _ => detached, () => consoleId,
    StubApply, allowDisconnectedLogin: true);
Check(result.ok && applications == 3, "an explicit command can log off the same verified WTSDisconnected login after the RDP transport clears");
foreach (var changed in new[] { detached with { State = "Conn" }, detached with { State = "Active" },
    detached with { OwnerSid = anotherSid }, detached with { LogonTime = detached.LogonTime + 1 },
    detached with { Station = "Console" } })
{
    result = RdpSessionOperation.Commit(detached, () => true, _ => changed, () => consoleId,
        StubApply, allowDisconnectedLogin: true);
    Check(!result.ok && applications == 3, "command logoff rejects a changed or unverified disconnected login: " + changed);
}

var replacement = expected with { Id = 9, LogonTime = expected.LogonTime + 1 };
var stages = new List<string>();
Task<(bool ok, string reason)> CompletedLogoff() { stages.Add("logoff complete"); return Task.FromResult((true, "")); }
Task<(bool ok, string reason)> Connect() { stages.Add("connect"); return Task.FromResult((true, "")); }
(RdpSessionOperation.Session? session, string? error) Inspect(bool beforeConnect)
{
    stages.Add(beforeConnect ? "check remaining login" : "confirm new login");
    return (beforeConnect ? null : replacement, null);
}
var restarted = await RdpSessionOperation.RestartLocalAsync(expected, () => true, CompletedLogoff, Inspect, Connect, "fixture");
Check(restarted.ok && stages.SequenceEqual(["logoff complete", "check remaining login", "connect", "confirm new login"]),
    "restart waits for confirmed logoff and a distinct login of the same owner under the original operation");
stages.Clear();
restarted = await RdpSessionOperation.RestartLocalAsync(expected, () => true,
    () => Task.FromResult((false, "Windows 已接受注销请求，会话尚未确认退出。")), Inspect, Connect, "fixture");
Check(!restarted.ok && restarted.reason.Contains("注销阶段") && stages.Count == 0,
    "a logoff request is insufficient to start a new login");
authorized = true;
restarted = await RdpSessionOperation.RestartLocalAsync(expected, () => authorized, CompletedLogoff,
    _ => { authorized = false; return (null, null); }, Connect, "fixture");
Check(!restarted.ok && restarted.reason.Contains("授权") && stages.SequenceEqual(["logoff complete"]),
    "revocation after logoff and immediately before login prevents a connection");
stages.Clear();
restarted = await RdpSessionOperation.RestartLocalAsync(expected, () => true, CompletedLogoff,
    _ => (replacement, null), Connect, "fixture");
Check(!restarted.ok && stages.SequenceEqual(["logoff complete"]),
    "restart never attaches to a replacement login observed before its own connection");
stages.Clear();
restarted = await RdpSessionOperation.RestartLocalAsync(expected, () => true, CompletedLogoff,
    before => before ? (null, null) : (replacement with { OwnerSid = anotherSid }, null), Connect, "fixture", () => Task.CompletedTask);
Check(!restarted.ok && restarted.reason.Contains("尚未确认") && stages.SequenceEqual(["logoff complete", "connect"]),
    "an RDP socket connection without a new login of the same Windows owner is not restart success");

var capture = RdpReconnectSession.Stage.Capture;
var waitDisconnect = RdpReconnectSession.Stage.Disconnected;
var verifyActive = RdpReconnectSession.Stage.Active;
RdpReconnectSession.Review Reconnect(IEnumerable<RdpSessionOperation.Session?>? candidates,
    RdpReconnectSession.Stage stage, uint console = consoleId)
    => RdpReconnectSession.Evaluate(candidates, expectedSid, expected.Id, console, stage,
        stage == capture ? null : expected);

Check(Reconnect([expected, otherUser], capture).Session == expected,
    "reconnect captures the unique original SID and session even among other confirmed Windows users");
Check(Reconnect([detached], waitDisconnect).Session == detached
    && Reconnect([expected], waitDisconnect) == default
    && Reconnect([expected with { State = "Conn" }], waitDisconnect) == default,
    "the original must reach actual WTSDisconnected, allowing cleared RDP metadata but not WTSConnected");
Check(Reconnect([expected], verifyActive).Session == expected
    && Reconnect([detached], verifyActive) == default,
    "only the original active Windows login can confirm successful reconnect");
Check(Reconnect([expected, expected with { Id = 12 }], capture).Refusal != null
    && Reconnect([expected, expected with { Id = 12 }], waitDisconnect).Refusal != null,
    "even a configured session ID cannot choose between several logins of the same SID");
Check(Reconnect([expected], capture, (uint)expected.Id).Refusal != null
    && Reconnect([expected with { Station = "Console" }], capture).Refusal != null
    && Reconnect([expected], capture, uint.MaxValue).Refusal != null,
    "console by ID, console by station and unknown physical console all fail closed");
Check(Reconnect([detached with { LogonTime = detached.LogonTime + 1 }], waitDisconnect).Refusal != null
    && Reconnect([detached with { Id = 12 }], waitDisconnect).Refusal != null
    && Reconnect([detached with { OwnerSid = anotherSid }], waitDisconnect).Refusal != null,
    "a reused ID, switched ID or changed SID prevents opening a replacement");
Check(Reconnect(null, waitDisconnect) == default && Reconnect([detached, null], waitDisconnect) == default,
    "missing query data or a temporarily unverified candidate remains pending");
Check(Reconnect([], capture).Refusal != null
    && Reconnect([], RdpReconnectSession.Stage.Automatic).Refusal != null
    && RdpReconnectSession.Evaluate([], expectedSid, expected.Id, consoleId, capture, expected) == default
    && RdpReconnectSession.Evaluate([], expectedSid, 0, consoleId, capture, expected).Refusal != null
    && RdpReconnectSession.Evaluate([], anotherSid, expected.Id, consoleId, capture, expected).Refusal != null
    && RdpReconnectSession.Evaluate([], expectedSid, expected.Id, consoleId, capture, expected with { LogonTime = 0 }).Refusal != null,
    "only a previously verified and pinned login can wait through a missing row during explicit reconnect");

int samples = 0;
var reviewed = await RdpReconnectSession.WaitAsync(
    () => Reconnect([Interlocked.Increment(ref samples) == 1 ? expected : detached], waitDisconnect),
    () => true, "timeout", CancellationToken.None, TimeSpan.FromSeconds(1));
Check(reviewed.Session == detached && samples == 2, "short recheck tolerates the original transport closing");
foreach (var stage in new[] { waitDisconnect, verifyActive })
{
    var recovered = stage == waitDisconnect ? detached : expected;
    samples = 0;
    reviewed = await RdpReconnectSession.WaitAsync(
        () => Reconnect(++samples == 1 ? [] : [recovered], stage),
        () => true, "timeout", CancellationToken.None, TimeSpan.FromSeconds(1));
    Check(reviewed.Session == recovered && samples == 2,
        $"{stage} waits for the same login to reappear after a missing Windows username");
}
samples = 0;
reviewed = await RdpReconnectSession.WaitAsync(
    () => Reconnect(++samples == 1 ? [] : [detached with { LogonTime = detached.LogonTime + 1 }], waitDisconnect),
    () => true, "timeout", CancellationToken.None, TimeSpan.FromSeconds(1));
Check(reviewed.Session == null && reviewed.Refusal is not (null or "timeout") && samples == 2,
    "a replacement login after a missing row immediately stops reconnect");
reviewed = await RdpReconnectSession.WaitAsync(() => Reconnect([], waitDisconnect), () => true,
    "fixture timeout", CancellationToken.None, TimeSpan.FromMilliseconds(40));
Check(reviewed.Session == null && reviewed.Refusal == "fixture timeout",
    "a vanished login cannot become a new login after the bounded deadline");
using (var revoked = new CancellationTokenSource())
{
    reviewed = await RdpReconnectSession.WaitAsync(() =>
    {
        revoked.Cancel();
        return new(detached);
    }, () => true, "timeout", revoked.Token);
    Check(reviewed.Session == null && reviewed.Refusal == RdpReconnectSession.Cancelled,
        "cancellation racing a successful Windows check wins and prevents a connection");
}

await NativeTabReconnectCheck.RunAsync();

Check(RdpSessionOperation.IsAuthorized(null) && RdpSessionOperation.IsAuthorized(() => true),
    "manual and explicitly authorized connections can proceed before desktop exit");
using var connecting = CancellationTokenSource.CreateLinkedTokenSource(RdpSessionOperation.DesktopExitToken);
var logoffPending = new TaskCompletionSource<(bool ok, string reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
stages.Clear();
var restartPending = RdpSessionOperation.RestartLocalAsync(expected, () => true, () => logoffPending.Task,
    Inspect, Connect, "fixture");
Task? exit = null;
result = RdpSessionOperation.Commit(expected, () => true, _ => expected, () =>
{
    exit = RdpSessionOperation.BeginDesktopExit();
    return consoleId;
}, StubApply, disconnect: true);
Check(!result.ok && applications == 3, "desktop exit during the last session identity check prevents the Windows disconnect");
Check(!RdpSessionOperation.IsAuthorized(null) && !RdpSessionOperation.IsAuthorized(() => true),
    "manual and explicitly authorized connections are refused as soon as desktop exit begins");
logoffPending.SetResult((true, ""));
restarted = await restartPending;
Check(!restarted.ok && stages.Count == 0, "a logoff completion during desktop exit cannot start a new login");
await exit!;
Check(connecting.IsCancellationRequested, "desktop exit cancels a transport attempt already in progress");
result = RdpSessionOperation.Commit(expected, () => true,
    _ => throw new InvalidOperationException("unexpected session query"), () => consoleId, StubApply);
Check(!result.ok && applications == 3, "a queued Windows operation is refused before inspecting the session after exit begins");

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
