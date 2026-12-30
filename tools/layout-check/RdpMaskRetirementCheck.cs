using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using SoulLink.Models;
using SoulLink.Services;
using Status = SoulLink.Services.RdpRemoteMaskSession.Status;

var prior = new RdpSessionOperation.Session(2, "owner", 1234, 2, "rdp", "Active");
var account = new Account();
var role = new SelectedRdpMaskRole(account, prior, Dispatcher.CurrentDispatcher, () => true);
var fault = Task.FromException<bool>(new NullReferenceException("authorization race"));
int failed = 0;
void Check(bool passed, string scenario)
{
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {scenario}");
    if (!passed) failed++;
}

// Install the exact state left by RunAsync's finally, without creating a pipe, helper or real session.
RdpRemoteMaskLease Retiring(Task<bool> work, long ack = 0)
{
    var instance = new RdpRemoteMaskLease(role, () => throw new NotSupportedException());
    var field = typeof(RdpRemoteMaskLease).GetField("_retiring", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var retired = Activator.CreateInstance(field.FieldType, prior.Id, true, RdpPauseMaskOptions.Default, true)!;
    field.SetValue(instance, retired);
    var receipt = instance.PendingRemoval!;
    receipt.StopSentAt = 100;
    receipt.HiddenAckAt = ack;
    receipt.Work = work;
    return instance;
}
Status Refresh(RdpRemoteMaskLease lease) => lease.Update(false, prior.Id, true, RdpPauseMaskOptions.Default, out _, out _);
var acknowledged = Retiring(fault, 101);
Check(Refresh(acknowledged) == Status.Off && Refresh(acknowledged) == Status.Off, "fault after confirmed removal retires exactly once");
Check(Refresh(Retiring(fault)) == Status.Unavailable, "fault with no receipt remains blocked");
Check(Refresh(Retiring(Task.FromResult(false))) == Status.Unavailable, "unconfirmed helper remains blocked");
Check(Refresh(Retiring(Task.FromResult(true))) == Status.Off, "normal removal unchanged");
var pending = new TaskCompletionSource<bool>();
var waiting = Retiring(pending.Task, 101);
Check(Refresh(waiting) == Status.Removing, "ack cannot retire work still in flight");
pending.SetException(new NullReferenceException());
Check(Refresh(waiting) == Status.Off, "terminal fault after ack releases the confirmed lease");
var exited = Retiring(fault);
exited.PendingRemoval!.VerifiedPeerExited = true;
Check(Refresh(exited) == Status.Off, "verified helper exit survives a renewal fault");
Check(Refresh(Retiring(fault, 99)) == Status.Unavailable, "old acknowledgement is not proof");
Check(await Retiring(fault, 101).StopAsync(), "shutdown honors confirmed removal");
Check(!await Retiring(fault).StopAsync(), "shutdown denies unknown removal");
Check(Refresh(Retiring(Task.FromCanceled<bool>(new CancellationToken(true)))) == Status.Unavailable,
    "cancellation without proof remains blocked");

bool Release(RdpSessionOperation.Session? current, bool removed, bool retained = true) =>
    SelectedRdpMaskRole.CanReleaseInput(prior, current, retained, removed, sameView: true);
var next = prior with { Id = 25, LogonTime = 1235 };
Check(Release(prior, true) && !Release(prior, false), "same login requires proof");
Check(!Release(null, true) && !Release(prior with { State = "Disc" }, true), "missing or disconnected login");
Check(!Release(next with { OwnerSid = "other" }, true), "wrong account");
Check(!Release(next with { LogonTime = 1233 }, true), "older login");
Check(!Release(next with { LogonTime = prior.LogonTime }, true), "different ID without a newer generation");
Check(!Release(prior, true, false) && !Release(next, true, false), "revoked account");
Check(Release(next, true) && Release(next, false), "separate verified login does not inherit the previous guard");
Check(Release(next with { Id = prior.Id }, false), "reused session ID, verified new Windows logon");
Check(!SelectedRdpMaskRole.CanReleaseInput(prior, next, true, false, sameView: false),
    "a different view cannot release the unconfirmed original view");
Check(!Release(next with { Protocol = 0 }, true), "console is ineligible");

App.Config.Accounts.Add(account);
RdpSessionOperation.Current = prior;
var binding = new RdpRemoteMaskBinding(prior, null!, null, 0);
Check(role.StillAuthorized(binding, default), "unchanged authorization");
AccountScope.Allowed = false;
Check(!role.StillAuthorized(binding, default), "permission denied");
AccountScope.Allowed = true;
using var cancelled = new CancellationTokenSource();
var raced = new SelectedRdpMaskRole(account, prior, Dispatcher.CurrentDispatcher, () => { cancelled.Cancel(); return true; });
Check(!raced.StillAuthorized(binding, cancelled.Token), "cancellation during dispatcher authorization");
using var dispatchRace = new CancellationTokenSource();
RdpSessionOperation.BeforeDispatch = dispatchRace.Cancel;
Check(!role.StillAuthorized(binding, dispatchRace.Token), "cancellation before dispatch defaults to denied");
RdpSessionOperation.BeforeDispatch = null;
RdpSessionOperation.Current = next;
Check(!role.StillAuthorized(binding, default), "old role cannot authorize the new generation");
_ = pending.Task.Exception;
_ = fault.Exception;
return failed;

// Test doubles for host-only dependencies. System-facing operations fail on use.
namespace SoulLink.Models
{
    internal sealed class Account;
    internal enum RdpClientBackend { Windows, SoulLink }
}
namespace SoulLink.Relay
{
    internal static class BrokerSecurity
    {
        internal const string SystemSid = "system";
        internal static (int SessionId, string Sid, bool Elevated) InspectProcess(int id) => throw new NotSupportedException();
    }
    internal static class BrokerProgramProtocol
    {
        internal static bool MatchesProtectedImage(SafeProcessHandle process, string path) => throw new NotSupportedException();
    }
}
namespace SoulLink.Services
{
    internal static class ApplicationLog { internal static void Write(string area, string text, string user) { } }
    internal static class ModuleMessaging
    {
        internal record RdpTarget(string Id, string User, string Login)
        {
            internal static RdpTarget From(Account a) => new("test", "user", "user");
        }
    }
    internal static class SessionService { internal const int CurrentSessionId = 1; }
    internal static class WtsSessionQuery { internal static uint WTSGetActiveConsoleSessionId() => 1; }
    internal static class RdpSessionOperation
    {
        internal record Session(int Id, string OwnerSid, long LogonTime, short Protocol, string Station, string State);
        internal static Session? Current { get; set; }
        internal static string ResolveOwner(string user) => throw new NotSupportedException();
        internal static Session? Inspect(int id, bool requireActualDisconnectedState) => Current;
        internal static Action? BeforeDispatch { get; set; }
        internal static bool IsSafeRdp(Session login, uint console)
        {
            BeforeDispatch?.Invoke();
            return login.Protocol == 2 && login.Id != console;
        }
    }
    internal static class App
    {
        internal static class Config { internal static readonly List<Account> Accounts = []; }
    }
    internal static class AccountScope
    {
        internal static bool Allowed { get; set; } = true;
        internal static bool UsesLocalDelivery(Account account) => true;
        internal static bool IsAllowed(Account account) => Allowed;
    }
    internal static class SessionExplorer
    {
        internal record Binding(int SessionId, string OwnerSid, long LogonTime);
        internal static string RemoteMaskPipe(Guid id) => throw new NotSupportedException();
        internal static NamedPipeServerStream CreatePipe(string name, string sid) => throw new NotSupportedException();
    }
    internal sealed class RelayClient
    {
        internal record Request(string Account, SessionExplorer.Binding Binding, Guid Pipe, string Digest);
        internal string AccountId => throw new NotSupportedException();
        internal uint AgentPid => throw new NotSupportedException();
        internal long AgentSessionLogon => throw new NotSupportedException();
        internal bool RemoteMaskSupported => throw new NotSupportedException();
        internal static RelayClient? FindLiveForAccount(Account account, int id, out string error) => throw new NotSupportedException();
        internal static RelayClient? FindLiveBySession(int id) => throw new NotSupportedException();
        internal bool MatchesFileDropPeer(SecurityIdentifier owner, out uint pid) => throw new NotSupportedException();
        internal Task<uint> StartRemoteMaskAsync(Request request, Func<bool> allowed, CancellationToken ct) => throw new NotSupportedException();
    }
    internal static class BgiQueuePipe
    {
        internal static bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid) => throw new NotSupportedException();
    }
    internal static class BgiSessionHelperBootstrap
    {
        internal static void RegisterDesktopTask(string task, string path, string args, int id, string account,
            Action registered, Func<bool> current, string delay) => throw new NotSupportedException();
        internal static void DeleteTask(string task) => throw new NotSupportedException();
    }
    internal static class RdpRemoteMaskHelper { internal static FileStream Open() => throw new NotSupportedException(); }
    internal static class RdpPauseMaskArtwork
    {
        internal static bool TryPublishShared(Guid revision, SecurityIdentifier owner, out string digest) => throw new NotSupportedException();
    }
    internal static class ColorText { internal static System.Windows.Media.Color? TryParse(string color) => null; }
}
