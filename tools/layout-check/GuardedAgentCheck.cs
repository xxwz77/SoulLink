// Runs the production supervisor and attachment loops on private test pipes. No service installation,
// RDP, game windows or real input. The child is another instance of this test executable.
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;
using SoulLink.Models;
using SoulLink.Relay;

if (args is ["child", var pipeName, var proof])
    return await RelayAgent.Child(pipeName, proof);

static void Require(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
    Console.WriteLine("PASS " + what);
}
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
var ct = timeout.Token;
foreach (var mode in new[] { AgentDeliveryMode.WindowsService, AgentDeliveryMode.SystemTask })
{
    var binding = new AgentReadiness.Binding(mode, "role", 7, "owner", 100);
    Require(binding.Matches(binding) && !binding.Matches(binding with { Session = 4 }) &&
        !binding.Matches(binding with { Login = 101 }) && !binding.Matches(binding with { Account = "other" }) &&
        !binding.Matches(binding with { Sid = "other" }) && !binding.Matches(binding with { Mode = AgentDeliveryMode.Manual }),
        mode + " rejects stale session, recycled login, changed account and changed delivery mode");
}
var retry = new BrokerGuard.Retry();
var minimum = new Version(1, 0, 58);
var older = new Version(1, 0, 55);
Require(AgentReadiness.ShouldReplaceGuard(true, false, older, minimum, true, false) &&
    AgentReadiness.ShouldReplaceGuard(true, false, null, minimum, true, true),
    "verified replacement can retire an obsolete guard or a pre-update instance without a receipt");
Require(!AgentReadiness.ShouldReplaceGuard(true, false, null, minimum, true, false) &&
    !AgentReadiness.ShouldReplaceGuard(true, false, minimum, minimum, true, true) &&
    !AgentReadiness.ShouldReplaceGuard(true, true, older, minimum, true, true) &&
    !AgentReadiness.ShouldReplaceGuard(false, false, older, minimum, true, true) &&
    !AgentReadiness.ShouldReplaceGuard(true, false, older, minimum, false, true) &&
    !AgentReadiness.ShouldReplaceGuard(true, false, older, null, true, true),
    "unproven, current, live, unmanaged and unready agents are not recycled");
foreach (int expected in new[] { 1, 3, 5, 10, 30, 30 })
{
    retry.Failed(100);
    if (retry.Due != 100 + expected * 1000) throw new Exception("backoff");
}
retry.Reset();
Require(retry.Due == 0, "bounded crash backoff and reset");
int attempts = 0;
Require(await AgentReadiness.WaitAsync(() => true, () => Task.FromResult(attempts == 2),
    () => { attempts++; return Task.CompletedTask; }, ct, (_, _) => Task.CompletedTask) && attempts == 2,
    "a repair request alone cannot complete a preflight without a successful probe");
bool valid = true;
Require(!await AgentReadiness.WaitAsync(() => valid, () => { valid = false; return Task.FromResult(true); },
    () => throw new Exception("stale repair"), ct), "revoked job cannot depart after pong");
using var stop = new CancellationTokenSource();
try
{
    await AgentReadiness.WaitAsync(() => true, () => Task.FromResult(false),
        () => { stop.Cancel(); return Task.CompletedTask; }, stop.Token);
    throw new Exception("ignored cancellation");
}
catch (OperationCanceledException) { Console.WriteLine("PASS cancellation during recovery"); }

var guard = new BrokerGuard(new());
var loop = guard.RunAsync(ct);
using var host = Process.GetCurrentProcess();
int session = host.SessionId;
BrokerProtocol.Request Request() => new("ensure", session, 123, BrokerSecurity.Owner,
    "test_" + Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
Task<BrokerProtocol.Response> Call(BrokerProtocol.Request r) => guard.HandleAsync(r, host.Id, ct);
async Task<(NamedPipeServerStream Commands, NamedPipeServerStream Events, int Pid)> Attach(BrokerProtocol.Request r)
{
    var commands = new NamedPipeServerStream(r.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var events = new NamedPipeServerStream(r.PipeName + "_Events", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    BrokerProtocol.Response result;
    do
    {
        result = await Call(r);
        if (result.Ok) break;
        if (result.Code != "GUARD_BUSY" && result.Code != "GUARD_WAIT") throw new Exception(result.Code);
        await Task.Delay(100, ct);
    } while (true);
    await Task.WhenAll(commands.WaitForConnectionAsync(ct), events.WaitForConnectionAsync(ct));
    if (await BgiQueuePipe.ReadAsync<string>(commands, ct) != r.Nonce) throw new Exception("stale nonce");
    return (commands, events, result.Pid);
}
try
{
    var first = Request();
    Require(!(await Call(first with { LogonTime = 122 })).Ok && !(await Call(first with { OwnerSid = "wrong" })).Ok &&
        SystemLauncher.Starts == 0, "reject stale login and wrong owner");
    var a = await Attach(first);
    Require(!(await Call(Request())).Ok && SystemLauncher.Starts == 1, "no duplicate while attached");
    a.Commands.Dispose();
    a.Events.Dispose();
    var second = Request();
    var b = await Attach(second);
    Require(a.Pid == b.Pid && SystemLauncher.Starts == 1, "desktop reattachment keeps PID and rotates nonce");
    Require(!(await Call(first with { Command = "unguard" })).Ok, "delayed retirement cannot affect new attachment");
    await BgiQueuePipe.WriteAsync(b.Commands, "simulateExit", ct);
    b.Commands.Dispose();
    b.Events.Dispose();
    while (Volatile.Read(ref SystemLauncher.Starts) == 1) await Task.Delay(100, ct);
    var third = Request();
    var c = await Attach(third);
    Require(c.Pid != a.Pid && SystemLauncher.Starts == 2, "service restarted crashed agent before desktop requested a new attachment");
    Require((await Call(third with { Command = "unguard" })).Ok, "authorized retirement");
    c.Commands.Dispose();
    c.Events.Dispose();
    while (guard.Owns(session)) await Task.Delay(100, ct);
    Require(SystemLauncher.Starts == 2, "no respawn after retirement");
    var replacement = Request();
    var next = await Attach(replacement);
    Require(next.Pid != c.Pid && SystemLauncher.Starts == 3 &&
        !(await Call(third with { Command = "unguard" })).Ok,
        "new deployment gets a fresh agent and the old grant cannot retire it");
    Require((await Call(replacement with { Command = "unguard" })).Ok, "retire fixture replacement");
    next.Commands.Dispose();
    next.Events.Dispose();
    while (guard.Owns(session)) await Task.Delay(100, ct);
}
finally
{
    timeout.Cancel();
    try { await loop; } catch (OperationCanceledException) { }
}
return 0;

namespace SoulLink.Models { internal enum AgentDeliveryMode { WindowsService, SystemTask, Manual } }

namespace SoulLink.Services
{
    internal static class WtsSessionQuery
    {
        internal static (long LogonTime, string State)? ReadIdentity(int id, bool actual = false) => (123, "Active");
        internal static (string User, string Domain) AccountForSession(int id) => (Environment.UserName, Environment.UserDomainName);
    }
    internal static class BrokerSecurity
    {
        internal static readonly string Owner = WindowsIdentity.GetCurrent().User!.Value;
        internal static string? ValidateClient(NamedPipeServerStream pipe, bool system, out int peer)
        {
            bool ok = BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid);
            peer = (int)pid;
            return ok ? null : "missing";
        }
        internal record Identity(string Sid);
        internal static Identity InspectProcess(int pid) => new(Owner);
    }
    internal static class BrokerProtocol
    {
        internal sealed record Request(string Command, int SessionId, long LogonTime, string OwnerSid,
            string PipeName, string Nonce, Dictionary<string,string>? Env = null);
        internal sealed class Response
        {
            public bool Ok, Guarded, ProgramLaunch;
            public int Pid, SessionId;
            public string Message = "", Code = "";
        }
        internal static bool ValidPipeName(string name) => name.StartsWith("test_");
        internal static Response Fail(string code, string message) => new() { Code = code, Message = message };
        internal static PipeSecurity AdministratorPipeSecurity()
        {
            var acl = new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            return acl;
        }
    }
    internal static class BrokerProgramProtocol
    {
        internal sealed record GuardMessage(string Pipe, string Nonce, int HostPid, long HostStarted,
            long LogonTime, Dictionary<string,string>? Settings);
        internal static bool TrustedBroker(NamedPipeClientStream pipe) => true;
        internal static bool MatchesProtectedImage(SafeProcessHandle handle, string path) => !handle.IsInvalid;
    }
    internal static class SystemLauncher
    {
        public static int Starts;
        internal static (bool Ok, int Pid) LaunchAdminAgentFromBroker(int session, string pipe, string nonce, Dictionary<string, string>? env, string guardOwner)
        {
            var info = new ProcessStartInfo(Path.ChangeExtension(typeof(SystemLauncher).Assembly.Location, ".exe"))
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add("child"); info.ArgumentList.Add(pipe); info.ArgumentList.Add(nonce);
            using var child = Process.Start(info)!;
            Interlocked.Increment(ref Starts);
            return (true, child.Id);
        }
    }
    internal static class BrokerInstall { internal const string AgentExe = "", Root = ""; }
    internal static class EngineComponentVersions { internal static IDisposable LockComponentUpdate(string root) => new MemoryStream(); }
    internal static class BrokerService { internal static void Trace(string stage,string message) => Console.WriteLine(message); }
    internal static class AppIdentity { internal const string RelayPipePrefix = "test_guard_"; }
    internal sealed class BrokerProgramServer
    {
        internal bool Register(int session, int pid, string owner, int host, string nonce) => true;
        internal void Forget(int session) { }
    }
    internal static class ApplicationLog
    {
        internal const string AgentRootEnvironmentVariable = "testRoot", AgentHostEnvironmentVariable = "testHost";
        internal static void ConfigureProcess(string name,bool useHostRoot) { }
        internal static Action? AgentLineWrittenOutsideHost;
    }
}

namespace SoulLink.Relay
{
    internal static class AgentSecurity { internal static string? Validate(int session,string nonce) => null; }
    internal static class AgentWebServer { internal static void CloseRemoteConnections() { } internal static void Stop() { } }
    internal static class SessionRecorder { internal static void SetRemoteControl(bool enabled) { } internal static void Shutdown() { } }
    internal sealed class RelayHotkeyReceiver(Action send, Action<string> log) : IDisposable
    {
        public void Dispose() { GC.KeepAlive(send); GC.KeepAlive(log); }
    }
    internal static partial class RelayAgent
    {
        internal static Task<int> Child(string pipe, string proof) => RunGuardAsync(pipe, proof);
        private static void ServePipe(NamedPipeClientStream pipe, string name, ManualResetEventSlim stop)
        {
            BgiQueuePipe.WriteAsync(pipe, _deploymentNonce, default).GetAwaiter().GetResult();
            if (BgiQueuePipe.ReadAsync<string>(pipe, default).GetAwaiter().GetResult() == "simulateExit") Environment.Exit(0);
        }
        private static string? _deploymentNonce;
        private static NamedPipeClientStream? _eventPipe;
        private static System.Collections.Concurrent.BlockingCollection<string> AgentEvents = new();
        private static StreamWriter? _eventWriter;
        private static Task? _eventSender;
        private static bool _verifiedLogReceiver;
        private static RelayHotkeyReceiver? _hotkeys;
        private static Stopwatch _traceRelaySw = new();
        private static void Log(string message) => Console.WriteLine(message);
        private static void SendHotkey() { }
        private static void StartIdleReleaseWatchdog() { }
        private static void ApplyStartupUserPolicy() { }
        private static void StartWebDirect() { }
        private static void ReleaseAllKeys() { }
        private static void ReleaseAllMouseButtons() { }
        private static void SendAgentEventsAsync() { }
        private static bool CanForwardApplicationLog(NamedPipeClientStream pipe) => true;
        private static void ForwardApplicationLog() { }
    }
}
