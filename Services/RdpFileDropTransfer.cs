using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class RdpFileDropTransfer
{
    private const string UpdateRequired = "目标代理不支持在传输前确认目录，请一起更新主程序和会话代理。";

    internal static Task<string?> CopyAsync(string userName, int sid, int x, int y, string[] sourcePaths,
        Func<bool> stillCurrent, Func<string, CancellationToken, Task<bool>> confirm)
        => Task.Run(() => CopyCoreAsync(userName, sid, x, y, sourcePaths, stillCurrent, confirm));

    private static async Task<string?> CopyCoreAsync(string userName, int sessionId, int x, int y,
        string[] sourcePaths, Func<bool> stillCurrent, Func<string, CancellationToken, Task<bool>> confirm)
    {
        const string unavailable = "目标会话的注入代理尚未就绪，无法拖放文件。";
        if (!stillCurrent()) throw new OperationCanceledException();
        if (sourcePaths.Length is 0 or > RdpFileDropProtocol.MaxRoots)
            throw new IOException("单次最多拖放 512 个顶层文件或文件夹。");

        var guest = WtsSessionQuery.AccountForSession(sessionId);
        var relay = RelayClient.FindLiveBySession(sessionId);
        if (relay == null || !MatchesAccount(userName, guest) || !MatchesAccount(relay.UserName, guest))
            throw new IOException(unavailable);
        SecurityIdentifier guestSid = AccountSid(guest);
        if (!relay.MatchesFileDropPeer(guestSid, out uint agentPid)) throw new IOException(unavailable);

        using var process = Process.GetCurrentProcess();
        int hostSessionId = process.SessionId;
        var host = WtsSessionQuery.AccountForSession(hostSessionId);
        using var standardToken = RdpFileDropProtocol.OpenDesktopToken(AccountSid(host), hostSessionId);
        using var owner = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(owner.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(guestSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        string endpoint = relay.PipeName + "_drop_" + Guid.NewGuid().ToString("N");
        using var pipe = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);

        using var lifetime = new CancellationTokenSource(RdpFileDropProtocol.TransferLimit);
        var ct = lifetime.Token;
        bool Authorized() => ReferenceEquals(RelayClient.FindLiveBySession(sessionId), relay) && stillCurrent();
        bool SamePeer() => BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) && peer == agentPid &&
            relay.MatchesFileDropPeer(guestSid, out uint currentPeer) && currentPeer == peer &&
            WtsSessionQuery.AccountForSession(sessionId) == guest;
        var watch = WatchLifetimeAsync(Authorized, lifetime);
        try
        {
            ct.ThrowIfCancellationRequested();
            var started = await relay.BeginFileDropAsync(endpoint, guestSid, x, y, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (started == null) throw new IOException(unavailable);
            if (started.Info != RdpFileDropProtocol.PreviewCommand) throw new IOException(UpdateRequired);
            if (!started.Ok) throw new IOException(started.Message);

            string destination;
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
                    if (!SamePeer() || !Authorized()) throw new OperationCanceledException();
                    destination = await ReadDestinationAsync(pipe, connect.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (connect.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new IOException("目标会话未能及时准备文件拖放。");
                }
            }
            if (!await ApproveDestinationAsync(pipe, destination, confirm, () => Authorized() && SamePeer(), ct)
                .ConfigureAwait(false)) return null;

            using var replyLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var reply = BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(pipe, replyLifetime.Token);
            try
            {
                await WindowsIdentity.RunImpersonatedAsync(standardToken, () => SendAsync(pipe, sourcePaths, ct))
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!Authorized() || !SamePeer()) throw new OperationCanceledException();
                await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("finish"), ct).ConfigureAwait(false);
                var result = await reply.ConfigureAwait(false);
                return result == new RdpFileDropProtocol.Frame("done", destination)
                    ? destination
                    : throw new IOException(result.Kind == "error" ? result.Name : "代理未确认文件已复制。");
            }
            catch (IOException) when (reply.IsCompletedSuccessfully && reply.Result.Kind == "error")
            {
                throw new IOException(reply.Result.Name);
            }
            finally
            {
                await replyLifetime.CancelAsync().ConfigureAwait(false);
                try { await reply.ConfigureAwait(false); }
                catch { }
            }
        }
        finally
        {
            // Release the receiving directory even if an authorization check is still on the UI dispatcher.
            pipe.Dispose();
            await lifetime.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    internal static async Task<string> ReadDestinationAsync(Stream pipe, CancellationToken ct)
    {
        var proposal = await BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(pipe, ct).ConfigureAwait(false);
        if (proposal.Kind == "ready") throw new IOException(UpdateRequired);
        if (proposal.Kind == "error") throw new IOException(proposal.Name);
        if (proposal.Kind != "destination" || proposal.Length != 0 || proposal.Name is not { Length: <= 32767 } path ||
            !RdpFileDropProtocol.IsDrivePath(path))
            throw new IOException("目标代理未能确认文件夹。");
        foreach (char ch in path)
            if (char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                throw new IOException("拖放目标含有无法安全显示的目录字符。");
        return path;
    }

    internal static async Task<bool> ApproveDestinationAsync(Stream pipe, string destination,
        Func<string, CancellationToken, Task<bool>> confirm, Func<bool> authorized, CancellationToken ct)
    {
        using var approval = CancellationTokenSource.CreateLinkedTokenSource(ct);
        approval.CancelAfter(RdpFileDropProtocol.ApprovalLimit);
        var token = approval.Token;
        try
        {
            if (!authorized()) throw new OperationCanceledException();
            if (!await confirm(destination, token).WaitAsync(token).ConfigureAwait(false))
            {
                await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("cancel"), token).ConfigureAwait(false);
                return false;
            }
            token.ThrowIfCancellationRequested();
            if (!authorized()) throw new OperationCanceledException();
            await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("approve", destination), token).ConfigureAwait(false);
            var ready = await BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(pipe, token).ConfigureAwait(false);
            if (ready != new RdpFileDropProtocol.Frame("ready"))
                throw new IOException(ready.Kind == "error" ? ready.Name : "代理未确认准备好了文件通道。");
            if (!authorized()) throw new OperationCanceledException();
            return true;
        }
        catch (OperationCanceledException) when (approval.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException("拖放目录的确认已超时，请重新拖放。");
        }
    }

    private static bool MatchesAccount(string configured, (string User, string Domain) actual)
    {
        if (actual.User.Length == 0 || actual.Domain.Length == 0) return false;
        int separator = configured.LastIndexOf('\\');
        string domain = separator < 0 ? Environment.MachineName : configured[..separator];
        if (domain == ".") domain = Environment.MachineName;
        return string.Equals(domain, actual.Domain, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(configured[(separator + 1)..], actual.User, StringComparison.OrdinalIgnoreCase);
    }

    private static SecurityIdentifier AccountSid((string User, string Domain) actual)
    {
        if (actual.User.Length == 0 || actual.Domain.Length == 0)
            throw new IOException("无法确认拖放的 Windows 会话账号。");
        return (SecurityIdentifier)new NTAccount(actual.Domain, actual.User).Translate(typeof(SecurityIdentifier));
    }

    private static async Task WatchLifetimeAsync(Func<bool> authorized, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        try
        {
            while (authorized()) await Task.Delay(250, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { }
        await lifetime.CancelAsync().ConfigureAwait(false);
    }

    internal static async Task SendAsync(Stream pipe, string[] sourcePaths, CancellationToken ct)
    {
        var budget = new RdpFileDropProtocol.Budget();
        var buffer = new byte[RdpFileDropProtocol.BufferSize];
        foreach (string path in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!RdpFileDropProtocol.IsDrivePath(path))
                throw new IOException("仅支持拖放本机磁盘中的文件或文件夹。");
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string root = fullPath[..3];
            string relative = fullPath[3..];
            if (relative.Length == 0 || Array.Exists(relative.Split('\\'), name => !RdpFileDropProtocol.IsSafeName(name)))
                throw new IOException("不能拖放磁盘根目录或无效路径。");
            using var drive = OpenLocalDrive(root);
            await SendItemAsync(pipe, drive, relative, Path.GetFileName(fullPath), 1, budget, buffer, ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task SendItemAsync(Stream stream, SafeFileHandle parent, string relative, string name,
        int depth, RdpFileDropProtocol.Budget budget, byte[] buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > RdpFileDropProtocol.MaxDepth || !RdpFileDropProtocol.IsSafeName(name))
            throw new IOException("拖放文件夹层数过多或包含不支持的文件名。");
        using var item = RdpFileDropFileSystem.OpenSource(parent, relative);
        if (!GetFileInformationByHandleEx(item, 9, out var attributes, Marshal.SizeOf<AttributeTagInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取拖放项目：" + name);
        if ((attributes.Attributes & FileAttributes.ReparsePoint) != 0 || GetFileType(item) != 1)
            throw new IOException("不支持拖放链接、重解析点或设备文件：" + name);

        if ((attributes.Attributes & FileAttributes.Directory) != 0)
        {
            budget.Add(0);
            await BgiQueuePipe.WriteAsync(stream, new RdpFileDropProtocol.Frame("folder", name), ct).ConfigureAwait(false);
            foreach (string child in EnumerateChildren(item))
                await SendItemAsync(stream, item, child, child, depth + 1, budget, buffer, ct).ConfigureAwait(false);
            await BgiQueuePipe.WriteAsync(stream, new RdpFileDropProtocol.Frame("leave"), ct).ConfigureAwait(false);
        }
        else
        {
            using var file = new FileStream(item, FileAccess.Read, RdpFileDropProtocol.BufferSize, isAsync: false);
            long length = file.Length;
            budget.Add(length);
            await BgiQueuePipe.WriteAsync(stream, new RdpFileDropProtocol.Frame("file", name, length), ct)
                .ConfigureAwait(false);
            await RdpFileDropProtocol.CopyBytesAsync(file, stream, length, buffer, ct).ConfigureAwait(false);
        }
    }

    private static SafeFileHandle OpenLocalDrive(string root)
    {
        if (!RdpFileDropProtocol.IsLocalDrive(root))
            throw new IOException("仅支持拖放本机磁盘中的文件或文件夹。");

        var handle = CreateFileW(RdpFileDropProtocol.ExtendedPath(root), 0x80, 7, IntPtr.Zero, 3,
            0x02200000, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new Win32Exception(Marshal.GetLastWin32Error(), "无法访问拖放源磁盘。");
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateChildren(SafeFileHandle directory)
    {
        const int bufferSize = 16 * 1024, fileNamesInformation = 12;
        const int noMoreFiles = unchecked((int)0x80000006);
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            bool restart = true;
            while (true)
            {
                int status = NtQueryDirectoryFile(directory, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var io,
                    buffer, bufferSize, fileNamesInformation, false, IntPtr.Zero, restart);
                if (status == noMoreFiles) yield break;
                if (status < 0) throw new Win32Exception(RdpFileDropFileSystem.RtlNtStatusToDosError(status),
                    "无法读取拖放文件夹的内容。");
                restart = false;
                int used = checked((int)io.Information);
                int offset = 0;
                do
                {
                    if (offset < 0 || offset > used - 12 || used > bufferSize) throw new InvalidDataException();
                    IntPtr entry = IntPtr.Add(buffer, offset);
                    int next = Marshal.ReadInt32(entry);
                    int nameBytes = Marshal.ReadInt32(entry, 8);
                    if (nameBytes <= 0 || nameBytes % 2 != 0 || nameBytes > used - offset - 12 ||
                        (next != 0 && (next < nameBytes + 12 || next > used - offset)))
                        throw new InvalidDataException();
                    string child = Marshal.PtrToStringUni(IntPtr.Add(entry, 12), nameBytes / 2)!;
                    if (child is not ("." or "..")) yield return child;
                    if (next == 0) break;
                    offset += next;
                }
                while (true);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr securityAttributes,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out AttributeTagInfo attributes, int bufferSize);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(SafeFileHandle handle, IntPtr eventHandle, IntPtr apcRoutine,
        IntPtr apcContext, out RdpFileDropFileSystem.IoStatusBlock io, IntPtr information, int length, int infoClass,
        [MarshalAs(UnmanagedType.U1)] bool singleEntry, IntPtr fileName, [MarshalAs(UnmanagedType.U1)] bool restart);
}
