using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Wire = SoulLink.Services.BrokerProgramProtocol;

namespace SoulLink.Services;

internal sealed class BrokerProgramServer
{
    private sealed record Registration(int Session, int AgentPid, long AgentStarted, string OwnerSid,
        int HostPid, long HostStarted, string HostSid, string Nonce);

    private readonly ConcurrentDictionary<int, Registration> _registrations = new();
    private readonly BrokerProgramJournal _journal = new();

    internal bool Register(int session, int agentPid, string ownerSid, int hostPid, string nonce)
    {
        _registrations.TryRemove(session, out _);
        try
        {
            using var agent = Process.GetProcessById(agentPid);
            using var host = Process.GetProcessById(hostPid);
            _ = agent.SafeHandle;
            _ = host.SafeHandle;
            var caller = BrokerSecurity.InspectProcess(hostPid);
            if (caller.SessionId <= 0 || caller.Sid == BrokerSecurity.SystemSid || !caller.Elevated || !caller.Administrator
                || !Wire.MatchesProtectedImage(agent.SafeHandle, BrokerInstall.AgentExe)) return false;
            _registrations[session] = new Registration(session, agentPid, agent.StartTime.ToFileTimeUtc(), ownerSid,
                hostPid, host.StartTime.ToFileTimeUtc(), caller.Sid, nonce);
            return true;
        }
        catch { return false; /* Ordinary launch still has the established desktop path. */ }
    }

    internal void Forget(int sessionId) => _registrations.TryRemove(sessionId, out _);

    internal async Task ListenAsync(CancellationToken ct)
    {
        var security = BrokerProtocol.AdministratorPipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(Wire.PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
                while (!ct.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        var request = await BgiQueuePipe.ReadAsync<Wire.Request>(pipe, deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                        var reply = Handle(pipe, request);
                        await BgiQueuePipe.WriteAsync(pipe, reply, deadline.Token).ConfigureAwait(false);
                        // DisconnectNamedPipe discards unread replies. The client closes after reading;
                        // wait for that close under the same deadline, then reuse the pipe instance.
                        await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        BrokerService.Trace("PROGRAM_REQUEST", ex.GetType().Name);
                    }
                    finally { pipe.Disconnect(); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                BrokerService.Trace("PROGRAM_PIPE", ex.GetType().Name);
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private Wire.Reply Handle(NamedPipeServerStream pipe, Wire.Request request)
    {
        Wire.Reply Deny() => new(request.Id, Wire.Denied, "无法确认程序启动的代理、宿主或目标账号。");
        if (!Wire.IsValidRequest(request) || !BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
            || pid is 0 or > int.MaxValue) return Deny();
        if (!_registrations.TryGetValue(request.SessionId, out var registered))
            return new(request.Id, Wire.Unavailable, "目标代理没有本次服务的投送登记。");
        if (registered.AgentPid != pid || registered.HostPid != request.HostPid
            || registered.OwnerSid != request.OwnerSid || registered.Nonce != request.Nonce) return Deny();

        using var agent = Process.GetProcessById(registered.AgentPid);
        using var host = Process.GetProcessById(registered.HostPid);
        _ = agent.SafeHandle;
        _ = host.SafeHandle;
        if (agent.StartTime.ToFileTimeUtc() != registered.AgentStarted || host.StartTime.ToFileTimeUtc() != registered.HostStarted
            || !Wire.MatchesProtectedImage(agent.SafeHandle, BrokerInstall.AgentExe)) return Deny();

        var caller = BrokerSecurity.InspectProcess(registered.AgentPid);
        var desktop = BrokerSecurity.InspectProcess(registered.HostPid);
        if (caller.SessionId != request.SessionId || caller.Sid != request.OwnerSid || !caller.Administrator || !caller.Elevated
            || desktop.SessionId <= 0 || desktop.Sid != registered.HostSid || !desktop.Administrator || !desktop.Elevated
            || !BrokerInstall.IsFixedTestPath(SystemLauncher.ResolveSelfExe())) return Deny();

        return _journal.Dispatch(registered.AgentPid, registered.AgentStarted, request,
            () => SystemLauncher.LaunchOrdinaryProgramFromBroker(request));
    }
}
