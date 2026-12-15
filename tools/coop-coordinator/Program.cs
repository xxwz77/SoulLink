using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal static class Coordinator
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--verify-shared"]) return await SharedCheck.RunAsync();
        if (args is ["--verify-shared", var reference]) return await SharedCheck.RunAsync(reference);
        if (args is ["--verify-shared", var bgi, "--pack", var directory, var digest])
            return await SharedCheck.RunAsync(bgi, directory, digest);
        if (args is not ["--module-coordinator"] || !Console.IsInputRedirected) return 2;
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput());
            return await ServeAsync(input, new SharedResources());
        }
        catch (Exception) { return 1; }
    }

    internal static async Task<int> ServeAsync(TextReader control, SharedResources resources)
    {
        Cv2.SetNumThreads(2);
        using var stop = new CancellationTokenSource();
        var clients = new List<Task>();
        try
        {
            while (await control.ReadLineAsync() is { } grant)
            {
                clients.RemoveAll(t => t.IsCompleted);
                if (grant.Split(' ') is not [var endpoint, var worker, var session, var sid] ||
                    !endpoint.StartsWith("SoulLinkShared-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(endpoint.AsSpan("SoulLinkShared-".Length), "N", out _) ||
                    !int.TryParse(worker, out var pid) || pid <= 0 || !int.TryParse(session, out var sessionId))
                    throw new InvalidDataException();
                clients.Add(ServeSessionAsync(resources, endpoint, pid, sessionId, new SecurityIdentifier(sid), stop.Token));
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(clients);
        }
        return 0;
    }

    private static async Task ServeSessionAsync(SharedResources resources, string endpoint,
        int pid, int session, SecurityIdentifier user, CancellationToken stop)
    {
        try
        {
            using var self = WindowsIdentity.GetCurrent();
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            using var pipe = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, acl);
            using var start = CancellationTokenSource.CreateLinkedTokenSource(stop);
            start.CancelAfter(TimeSpan.FromSeconds(15));
            await pipe.WaitForConnectionAsync(start.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) || peer != pid ||
                !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var actualSession) || actualSession != session)
                return;
            using var lane = resources.Open();
            await Wire.Write(pipe, new Signal("shared-v1"), start.Token);
            while (true)
            {
                var request = await Wire.Read<ComputeRequest>(pipe, stop);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                var result = await lane.ExecuteAsync(request, pipe, limit.Token);
                await Wire.Write(pipe, result, limit.Token);
            }
        }
        catch (Exception)
        {
            // The session reports its failed request on the original verified task pipe.
            // An invalid or disconnected peer cannot abort the remaining lanes.
        }
    }
}
