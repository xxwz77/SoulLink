#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// A grant covers one Windows login. A desktop attachment has its own shorter lifetime.
// No web credentials or desktop command pipes are retained for an unattended restart.
internal sealed class BrokerGuard(BrokerProgramServer programs)
{
    internal readonly record struct Login(int Session, long Time, string Sid)
    {
        internal bool Current(bool activeOnly)
        {
            if (Time <= 0 || Session <= 0 || string.IsNullOrEmpty(Sid) ||
                WtsSessionQuery.ReadIdentity(Session, true) is not { } now || Time != now.LogonTime ||
                (now.State != "Active" && (activeOnly || now.State != "Disc"))) return false;
            var (user, domain) = WtsSessionQuery.AccountForSession(Session);
            return user.Length > 0 && domain.Length > 0 &&
                new NTAccount(domain, user).Translate(typeof(SecurityIdentifier)).Value == Sid;
        }
    }

    internal sealed class Retry
    {
        private int failures;
        internal long Due { get; private set; }
        internal void Failed(long now)
        {
            Due = now + 1000L * (failures switch { 0 => 1, 1 => 3, 2 => 5, 3 => 10, _ => 30 });
            failures = Math.Min(failures + 1, 4);
        }
        internal void Reset() { failures = 0; Due = 0; }
    }

    private sealed class Slot(Login login)
    {
        internal readonly Login Login = login;
        internal readonly Retry Backoff = new();
        internal NamedPipeServerStream? Control;
        internal Process? Agent;
        internal string Grant = "";
        internal long Started;
        internal bool Retired;
        internal string LastFailure = "";
    }

    private readonly ConcurrentDictionary<int, Slot> slots = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private void Wake() { try { wake.Release(); } catch (SemaphoreFullException) { } }
    internal bool Owns(int session) => slots.ContainsKey(session);

    private static void Log(Slot slot, string result) =>
        BrokerService.Trace("GUARD", $"session={slot.Login.Session} pid={slot.Agent?.Id ?? 0} {result}");

    internal async Task<BrokerProtocol.Response> HandleAsync(BrokerProtocol.Request request, int host, CancellationToken ct)
    {
        var login = new Login(request.SessionId, request.LogonTime, request.OwnerSid);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            slots.TryGetValue(login.Session, out var slot);
            if (request.Command == "unguard")
            {
                if (slot == null || slot.Login != login || slot.Grant.Length != 32 || slot.Grant != request.Nonce)
                    return BrokerProtocol.Fail("STALE", "守护授权已经变化。");
                Retire(slot);
                return new() { Ok = true, Code = "RETIRED" };
            }
            if (!BrokerProtocol.ValidPipeName(request.PipeName) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
                !login.Current(true)) return BrokerProtocol.Fail("LOGIN", "无法核实本次 Windows 登录。");
            using var caller = Process.GetProcessById(host);
            if (caller.HasExited || caller.SessionId == 0) return BrokerProtocol.Fail("HOST", "控制端已退出。");
            if (slot != null && slot.Login != login)
            {
                Retire(slot);
                if (slot.Agent != null) return BrokerProtocol.Fail("GUARD_WAIT", "正在释放旧登录的代理。");
                slot = null;
            }
            if (slot == null)
            {
                slots[login.Session] = slot = new Slot(login) { Grant = request.Nonce };
                Wake();
            }
            if (!await EnsureAsync(slot, ct).ConfigureAwait(false))
                return BrokerProtocol.Fail("GUARD_WAIT", slot.LastFailure.Length == 0 ? "守护代理正在恢复。" :
                    $"守护代理正在重试，上次失败环节 {slot.LastFailure}。");
            if (!login.Current(true) || caller.HasExited) return BrokerProtocol.Fail("LOGIN", "投送期间登录已变化。");
            string reply = await ExchangeAsync(slot, new(request.PipeName, request.Nonce, host,
                caller.StartTime.ToFileTimeUtc(), login.Time, request.Env), ct).ConfigureAwait(false);
            if (reply != "attached") return BrokerProtocol.Fail("GUARD_BUSY", "本次登录的代理仍在处理上一个连接。");
            slot.Grant = request.Nonce;
            int pid = slot.Agent!.Id;
            bool registered = programs.Register(login.Session, pid, login.Sid, host, request.Nonce);
            Log(slot, "attached");
            return new() { Ok = true, Code = "GUARD_ATTACHED", Pid = pid, SessionId = login.Session,
                Guarded = true, ProgramLaunch = registered, Message = "已接管本次登录的守护代理" };
        }
        finally { gate.Release(); }
    }

    private void Retire(Slot slot)
    {
        slot.Retired = true;
        Log(slot, "retired");
        Close(slot);
        Wake();
    }

    private void Close(Slot slot)
    {
        programs.Forget(slot.Login.Session);
        slot.Control?.Dispose();
        slot.Control = null;
        // Never replace an instance while it is still releasing input or recording.
        if (slot.Agent != null && !slot.Agent.HasExited) return;
        slot.Agent?.Dispose();
        slot.Agent = null;
        if (slot.Retired) slots.TryRemove(slot.Login.Session, out _);
    }

    private async Task<string> ExchangeAsync(Slot slot, BrokerProgramProtocol.GuardMessage message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2500);
        try
        {
            await BgiQueuePipe.WriteAsync(slot.Control!, message, timeout.Token).ConfigureAwait(false);
            return await BgiQueuePipe.ReadAsync<string>(slot.Control!, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            Close(slot);
            slot.Backoff.Failed(Environment.TickCount64);
            Wake();
            throw;
        }
    }

    private async Task<bool> EnsureAsync(Slot slot, CancellationToken ct)
    {
        if (slot.Retired) { Close(slot); return false; }
        if (slot.Agent is { HasExited: false }) return slot.Control != null;
        if (slot.Agent != null)
        {
            Log(slot, "exited");
            bool rapid = Environment.TickCount64 - slot.Started < 10000;
            Close(slot);
            if (rapid) slot.Backoff.Failed(Environment.TickCount64);
        }
        if (slot.Backoff.Due > Environment.TickCount64 || !slot.Login.Current(true)) return false;
        string stage = "prepare";
        try
        {
            var session = slot.Login.Session;
            string pipe = AppIdentity.RelayPipePrefix + session + "_" + Guid.NewGuid().ToString("N")[..8];
            string nonce = Guid.NewGuid().ToString("N");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(5000);
            var control = slot.Control = NamedPipeServerStreamAcl.Create(pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                0, 0, BrokerProtocol.AdministratorPipeSecurity());
            using (EngineComponentVersions.LockComponentUpdate(BrokerInstall.Root))
            {
                var started = SystemLauncher.LaunchAdminAgentFromBroker(session, pipe, nonce, null, guardOwner: slot.Login.Sid);
                if (!started.Ok) throw new InvalidOperationException("launch");
                slot.Agent = Process.GetProcessById(started.Pid);
                slot.Started = Environment.TickCount64;
                slot.Agent.Exited += (_, _) => Wake();
                slot.Agent.EnableRaisingEvents = true;
            }
            stage = "connect";
            await control.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            stage = "client-token";
            var denial = BrokerSecurity.ValidateClient(control, false, out int peer);
            if (denial != null)
            {
                stage = denial.StartsWith("无法验证") ? "pipe-pid" : denial.StartsWith("读取") ? "read-token" :
                    denial.Contains("管理员组") ? "administrator" : "elevation";
                throw new UnauthorizedAccessException();
            }
            stage = "peer-pid";
            if (slot.Agent.Id != peer || slot.Agent.HasExited) throw new UnauthorizedAccessException();
            stage = "session";
            if (slot.Agent.SessionId != session) throw new UnauthorizedAccessException();
            stage = "owner";
            if (BrokerSecurity.InspectProcess(peer).Sid != slot.Login.Sid) throw new UnauthorizedAccessException();
            stage = "protected-image";
            if (!BrokerProgramProtocol.MatchesProtectedImage(slot.Agent.SafeHandle, BrokerInstall.AgentExe))
                throw new UnauthorizedAccessException();
            stage = "login";
            if (!slot.Login.Current(true)) throw new UnauthorizedAccessException();
            stage = "nonce";
            if (await BgiQueuePipe.ReadAsync<string>(control, timeout.Token).ConfigureAwait(false) != nonce)
                throw new UnauthorizedAccessException();
            slot.LastFailure = "";
            Log(slot, "ready");
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            slot.LastFailure = stage switch
            {
                "prepare" => "创建守护进程或管道",
                "connect" => "代理连接管道（请核对输入桌面就绪情况）",
                "pipe-pid" or "peer-pid" => "管道进程身份核验",
                "read-token" or "client-token" => "读取进程令牌",
                "administrator" or "elevation" => "管理员权限核验",
                "session" or "owner" or "login" => "会话或登录用户核验",
                "protected-image" => "代理路径或文件保护核验",
                "nonce" => "启动凭据核验",
                _ => "代理启动"
            };
            Log(slot, $"start-failed {e.GetType().Name} stage={stage}");
            Close(slot);
            slot.Backoff.Failed(Environment.TickCount64);
            Wake();
            return false;
        }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int delay = 10000;
                foreach (var slot in slots.Values)
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (!slots.TryGetValue(slot.Login.Session, out var current) || current != slot) continue;
                        if (slot.Retired) { Close(slot); continue; }
                        var login = WtsSessionQuery.ReadIdentity(slot.Login.Session, true);
                        if (login.HasValue && login.Value.LogonTime != slot.Login.Time)
                        { Retire(slot); continue; }
                        if (!login.HasValue && slot.Agent is not { HasExited: false }) { Retire(slot); continue; }
                        if (await EnsureAsync(slot, ct).ConfigureAwait(false))
                        {
                            if (await ExchangeAsync(slot, new("", "", 0, 0, slot.Login.Time, null), ct).ConfigureAwait(false) == "idle")
                                programs.Forget(slot.Login.Session);
                            if (Environment.TickCount64 - slot.Started >= 10000) slot.Backoff.Reset();
                        }
                        else if (slot.Backoff.Due > Environment.TickCount64)
                            delay = Math.Min(delay, (int)Math.Max(100, slot.Backoff.Due - Environment.TickCount64));
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested) { Log(slot, "health " + e.GetType().Name); }
                    finally { gate.Release(); }
                }
                await wake.WaitAsync(delay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var slot in slots.Values) slot.Control?.Dispose();
        }
    }
}
