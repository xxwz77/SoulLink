using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class BrokerProgramProtocol
{
    internal const string PipeName = "SoulLink.DevBroker.Program.v1";
    internal const string EngineDirectoryName = "SoulLinkDev";
    internal const string Launched = "LAUNCHED";
    internal const string Legacy = "LEGACY";
    internal const string Unavailable = "UNAVAILABLE";
    internal const string Unknown = "UNCONFIRMED";
    internal const string Denied = "DENIED";
    internal const string StartCommand = "start";
    internal const string StatusCommand = "status";
    internal const string UnconfirmedMessage = "未确认程序是否已经启动。请先核对目标会话中的程序状态。";

    internal sealed record Request(Guid Id, string Operation, int SessionId, string OwnerSid, string ExePath, string Arguments,
        uint HostPid = 0, string Nonce = "");

    internal sealed record Reply(Guid Id, string Code, string Message = "", int Pid = 0, long ElapsedMs = 0,
        bool Recorded = false)
    {
        internal bool CanFallback => Code is Legacy or Unavailable;
    }

    private static readonly System.Collections.Generic.HashSet<string> IndirectHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "cscript", "wscript", "mshta", "rundll32", "regsvr32", "msiexec",
        "schtasks", "runas", "mmc", "wt", "conhost", "dllhost", "msbuild", "installutil", "wsl", "bash"
    };

    internal static bool IsOrdinaryExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || path.Length < 4 || !char.IsAsciiLetter(path[0])
            || path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') || path.Contains('"') || path.Contains('\0'))
            return false;
        try
        {
            return Path.GetFullPath(path) == path && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                && !IndirectHosts.Contains(Path.GetFileNameWithoutExtension(path))
                && !Path.GetFileName(path).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileNameWithoutExtension(path).StartsWith("SoulLink", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }

    internal static bool IsValidRequest(Request request)
        => request.Id != Guid.Empty && request.SessionId > 0 && request.HostPid > 0
            && request.Nonce is { Length: 32 } && request.OwnerSid is { Length: > 0 and <= 184 }
            && (request.Operation == StatusCommand || request.Operation == StartCommand
                && IsOrdinaryExecutable(request.ExePath) && request.Arguments is { Length: <= 24000 }
                && !request.Arguments.Contains('\0'));

    internal static bool MatchesProtectedImage(SafeProcessHandle process, string expectedPath)
    {
        var image = new StringBuilder(1024);
        int length = image.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, image, ref length)
            || !string.Equals(image.ToString(), expectedPath, StringComparison.OrdinalIgnoreCase)) return false;

        return IsProtectedImage(expectedPath);
    }

    internal static bool IsProtectedImage(string expectedPath)
    {
        var file = new FileInfo(expectedPath);
        if (!file.Exists || file.Directory is not { Exists: true } root ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
        const FileSystemRights replaceChild = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership | FileSystemRights.Delete;
        for (DirectoryInfo? directory = root; directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (directory.Parent != null && !IsProtected(directory.GetAccessControl(sections), replaceChild)) return false;
        }
        return IsProtected(root.GetAccessControl(sections)) && IsProtected(file.GetAccessControl(sections));
    }

    private static bool IsProtected(FileSystemSecurity descriptor, FileSystemRights? checkRights = null)
    {
        static bool Trusted(string sid) => sid is "S-1-5-18" or "S-1-5-32-544"
            or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
        const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes
            | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        return descriptor.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && Trusted(owner.Value)
            && descriptor.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0
                    || (rule.FileSystemRights & (checkRights ?? write)) == 0
                    || Trusted(rule.IdentityReference.Value));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder fileName, ref int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, IntPtr data, int size, out int required);

    internal sealed record GuardMessage(string Pipe, string Nonce, int HostPid, long HostStarted,
        long LogonTime, System.Collections.Generic.Dictionary<string, string>? Settings);

    internal static bool TrustedBroker(NamedPipeClientStream pipe)
    {
        if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0) return false;
        using var process = OpenProcess(0x1000, false, pid);
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            EngineDirectoryName, "SoulLink.exe");
        return !process.IsInvalid && ProcessIdToSessionId(pid, out uint session) && session == 0 &&
            IsLocalSystem(process) && MatchesProtectedImage(process, installed);
    }

    private static bool IsLocalSystem(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 0x0008, out var token)) return false; // TOKEN_QUERY
        using (token)
        {
            const int tokenUser = 1;
            GetTokenInformation(token, tokenUser, IntPtr.Zero, 0, out int size);
            if (size < IntPtr.Size || size > 512) return false;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, tokenUser, buffer, size, out _)) return false;
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                return sid != IntPtr.Zero && new SecurityIdentifier(sid).IsWellKnown(WellKnownSidType.LocalSystemSid);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    // A connection or response can disappear after the service has accepted an operation.
    // Only a separate status request may follow an ambiguous write.
    internal static async Task<Reply> RequestFromAgentAsync(Request request, CancellationToken ct)
    {
        var reply = await ExchangeAsync(request, ct).ConfigureAwait(false);
        if (reply.Code != Unknown || request.Operation == StatusCommand) return reply;
        var status = await ExchangeAsync(request with { Operation = StatusCommand, ExePath = "", Arguments = "" }, ct)
            .ConfigureAwait(false);
        return status.Recorded && !status.CanFallback ? status : reply;
    }

    private static async Task<Reply> ExchangeAsync(Request request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(request.Operation == StartCommand ? 1200 : 650);
        bool mayHaveDispatched = false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(150, timeout.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0)
                return new Reply(request.Id, Denied, "无法确认本机 Broker 身份。");
            using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoulLinkDev", "SoulLink.exe");
            if (process.IsInvalid || !ProcessIdToSessionId(pid, out uint session) || session != 0
                || !IsLocalSystem(process) || !MatchesProtectedImage(process, installed))
                return new Reply(request.Id, Denied, "无法确认本机 Broker 身份。");

            mayHaveDispatched = true;
            await BgiQueuePipe.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
            var reply = await BgiQueuePipe.ReadAsync<Reply>(pipe, timeout.Token).ConfigureAwait(false);
            return reply.Id == request.Id ? reply : new Reply(request.Id, Unknown, UnconfirmedMessage);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            if (mayHaveDispatched) return new Reply(request.Id, Unknown, UnconfirmedMessage);
            return new Reply(request.Id, Unavailable, "已登记的本机 Broker 启动通道不可用。");
        }
    }
}
