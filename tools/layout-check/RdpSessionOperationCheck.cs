using SoulLink.Services;
using System.Net;
using System.Net.Sockets;

const string expectedSid = "S-1-5-21-123-456-789-1001";
const string anotherSid = "S-1-5-21-123-456-789-1002";
const uint consoleId = 1;
var expected = new RdpSessionOperation.Session(7, expectedSid, 123456, 2, "rdp-tcp#7", "Active");
var disconnected = expected with { State = "Disc", Station = "" };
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
Check(RdpSessionOperation.Select([physical], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected with { Id = (int)consoleId }], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected], expectedSid, 0, uint.MaxValue).error != null,
    "physical console, inconsistent protocol, and unknown physical-console ID are rejected");
Check(RdpSessionOperation.Select([expected, expected with { Id = 12 }], expectedSid, 0, consoleId).error != null &&
    RdpSessionOperation.Select([expected, expected with { Id = 12 }], expectedSid, 7, consoleId).session == expected,
    "an ambiguous user must have an exact configured session ID");
Check(RdpSessionOperation.Select([null], expectedSid, 0, consoleId).error != null,
    "an unverified session cannot be used as a logoff target");

int applications = 0;
bool StubApply(int id)
{
    Check(id == expected.Id, "the native boundary receives only the verified session ID");
    applications++;
    return true;
}

var result = RdpSessionOperation.Commit(expected, () => true, _ => disconnected, () => consoleId, StubApply, disconnect: true);
Check(result.ok && applications == 0, "startup reuses a disconnected session without requesting a second disconnect");
result = RdpSessionOperation.Commit(expected, () => true, _ => expected, () => consoleId, StubApply, disconnect: true);
Check(result.ok && applications == 1, "an active session is disconnected only after verification");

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

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
