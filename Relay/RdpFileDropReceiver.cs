using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static class RdpFileDropReceiver
{
    private static int _receiving;

    internal static bool TryStart(string relayPipe, uint hostPid, string endpoint, int sessionId, string sid,
        int x, int y, CancellationToken relayLifetime)
    {
        string prefix = relayPipe + "_drop_";
        if (hostPid == 0 || !endpoint.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(endpoint.AsSpan(prefix.Length), "N", out _) ||
            Interlocked.CompareExchange(ref _receiving, 1, 0) != 0)
            return false;

        _ = Task.Run(async () =>
        {
            try { await ReceiveAsync(hostPid, endpoint, sessionId, sid, x, y, relayLifetime).ConfigureAwait(false); }
            finally { Volatile.Write(ref _receiving, 0); }
        });
        return true;
    }

    private static async Task ReceiveAsync(uint hostPid, string endpoint, int sessionId, string sid, int x, int y,
        CancellationToken relayLifetime)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(relayLifetime);
        deadline.CancelAfter(RdpFileDropProtocol.TransferLimit);
        var ct = deadline.Token;
        using var pipe = CreateDropConnection(endpoint);
        try
        {
            await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != hostPid)
                return;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            return;
        }

        try
        {
            using var current = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            var expectedUser = new SecurityIdentifier(sid);
            if (process.SessionId != sessionId || current.User != expectedUser)
                throw new IOException("拖放目标账号或 Windows 会话已变更。");

            using var standardToken = RdpFileDropProtocol.OpenDesktopToken(expectedUser, sessionId);
            string destination = RdpDropDestination.Resolve(x, y);
            string? stored = await WindowsIdentity.RunImpersonatedAsync(standardToken,
                () => ReceiveApprovedAsync(pipe, destination, RdpDropDestination.RequireInputDesktop, ct)).ConfigureAwait(false);
            if (stored != null)
                await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("done", stored), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (relayLifetime.IsCancellationRequested) return;
            try
            {
                using var replyTimeout = CancellationTokenSource.CreateLinkedTokenSource(relayLifetime);
                replyTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                string message = ex is OperationCanceledException ? "文件拖放已取消或超时。" : ex.Message;
                await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("error", message), replyTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch { }
        }
    }

    internal static NamedPipeClientStream CreateDropConnection(string endpoint)
        => new(".", endpoint, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);

    internal static async Task<string?> ReceiveApprovedAsync(Stream pipe, string destination, Action validateDesktop,
        CancellationToken ct)
    {
        using var pin = OpenDestination(destination, ct, out string displayPath);
        validateDesktop();
        using (var approval = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            approval.CancelAfter(RdpFileDropProtocol.ApprovalLimit);
            await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("destination", displayPath), approval.Token)
                .ConfigureAwait(false);
            var response = await BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(pipe, approval.Token).ConfigureAwait(false);
            if (response == new RdpFileDropProtocol.Frame("cancel")) return null;
            if (response != new RdpFileDropProtocol.Frame("approve", displayPath))
                throw new InvalidDataException("拖放目录未经确认。");
        }
        ct.ThrowIfCancellationRequested();
        validateDesktop();
        await BgiQueuePipe.WriteAsync(pipe, new RdpFileDropProtocol.Frame("ready"), ct).ConfigureAwait(false);
        await StorePinnedAsync(pipe, pin, validateDesktop, ct).ConfigureAwait(false);
        return displayPath;
    }

    internal static async Task StoreAsync(Stream input, string destination, CancellationToken ct)
    {
        using var pin = OpenDestination(destination, ct, out _);
        await StorePinnedAsync(input, pin, null, ct).ConfigureAwait(false);
    }

    private static DirectoryPin OpenDestination(string destination, CancellationToken ct, out string displayPath)
    {
        ct.ThrowIfCancellationRequested();
        if (!RdpFileDropProtocol.IsDrivePath(destination) || !RdpFileDropProtocol.IsLocalDrive(destination[..3]))
            throw new IOException("拖放目标不是可用的 Windows 文件夹。");
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var pin = new DirectoryPin();
        try
        {
            pin.AddRoot(fullPath[..3]);
            foreach (string name in fullPath[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                ct.ThrowIfCancellationRequested();
                if (!RdpFileDropProtocol.IsSafeName(name)) throw new IOException("拖放目标路径无效。");
                pin.AddRelative(name);
            }
            displayPath = pin.GetPath(useVolumeGuid: false);
            pin.VolumePath = pin.GetPath(useVolumeGuid: true);
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }

    private static async Task StorePinnedAsync(Stream input, DirectoryPin destinationPin, Action? validateDesktop,
        CancellationToken ct)
    {
        // Keep staging, final moves and cleanup on the pinned volume if a drive letter is remapped.
        string destination = destinationPin.VolumePath;
        var frame = await BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(input, ct).ConfigureAwait(false);
        if (frame.Kind is not ("folder" or "file"))
            throw new InvalidDataException("文件拖放包含无效指令。");
        ct.ThrowIfCancellationRequested();
        string stageName = ".SoulLinkDrop-" + Guid.NewGuid().ToString("N");
        string stage = Path.Combine(destination, stageName);
        var stageHandle = RdpFileDropFileSystem.CreateDirectory(destinationPin.Current, stageName);
        try
        {
            var folders = new Stack<string>();
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            folders.Push(stage);
            var budget = new RdpFileDropProtocol.Budget();
            var buffer = new byte[RdpFileDropProtocol.BufferSize];
            using var stagePin = new DirectoryPin();
            stagePin.Push(stageHandle);
            while (true)
            {
                if (frame.Kind == "finish" && folders.Count == 1 && roots.Count > 0) break;
                if (frame.Kind == "leave" && folders.Count > 1)
                {
                    folders.Pop();
                    stagePin.Remove();
                }
                else
                {
                    await ReceiveEntryAsync(input, destination, folders, roots, stagePin, budget, frame, buffer, ct)
                        .ConfigureAwait(false);
                }
                frame = await BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(input, ct).ConfigureAwait(false);
            }

            validateDesktop?.Invoke();
            foreach (string name in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (Path.Exists(Path.Combine(destination, name)))
                    throw new IOException("目标已存在同名项目：" + name);
            }
            foreach (string name in roots)
            {
                ct.ThrowIfCancellationRequested();
                string staged = Path.Combine(stage, name);
                string target = Path.Combine(destination, name);
                if (Directory.Exists(staged)) Directory.Move(staged, target);
                else File.Move(staged, target);
            }
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task ReceiveEntryAsync(Stream input, string destination, Stack<string> folders,
        HashSet<string> roots, DirectoryPin stagePin, RdpFileDropProtocol.Budget budget, RdpFileDropProtocol.Frame frame,
        byte[] buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Kind is not ("folder" or "file") || !RdpFileDropProtocol.IsSafeName(frame.Name) ||
            folders.Count > RdpFileDropProtocol.MaxDepth)
            throw new InvalidDataException("文件拖放包含无效路径或指令。");
        budget.Add(frame.Length);

        if (folders.Count == 1)
        {
            if (roots.Count >= RdpFileDropProtocol.MaxRoots || !roots.Add(frame.Name))
                throw new IOException("拖放项目过多或包含同名项目。");
            if (Path.Exists(Path.Combine(destination, frame.Name)))
                throw new IOException("目标已存在同名项目：" + frame.Name);
        }
        if (frame.Kind == "folder")
        {
            if (frame.Length != 0) throw new InvalidDataException("文件夹拖放数据无效。");
            stagePin.Push(RdpFileDropFileSystem.CreateDirectory(stagePin.Current, frame.Name));
            folders.Push(Path.Combine(folders.Peek(), frame.Name));
        }
        else
        {
            using var output = RdpFileDropFileSystem.CreateFile(stagePin.Current, frame.Name);
            await using var file = new FileStream(output, FileAccess.Write, RdpFileDropProtocol.BufferSize, isAsync: true);
            await RdpFileDropProtocol.CopyBytesAsync(input, file, frame.Length, buffer, ct).ConfigureAwait(false);
        }
    }

    private sealed class DirectoryPin : IDisposable
    {
        private readonly Stack<SafeFileHandle> _handles = new();

        internal SafeFileHandle Current => _handles.Peek();
        internal string VolumePath { get; set; } = "";

        internal void Push(SafeFileHandle handle) => _handles.Push(handle);

        internal void AddRoot(string path)
        {
            const uint listDirectoryAndReadAttributes = 0x81, shareReadAndWrite = 3, openExisting = 3;
            const uint openReparsePointAndDirectory = 0x02200000;
            var handle = CreateFileW(RdpFileDropProtocol.ExtendedPath(path), listDirectoryAndReadAttributes, shareReadAndWrite,
                IntPtr.Zero, openExisting, openReparsePointAndDirectory, IntPtr.Zero);
            AddChecked(handle);
        }

        internal void AddRelative(string name) => AddChecked(RdpFileDropFileSystem.OpenDirectory(Current, name));

        internal string GetPath(bool useVolumeGuid)
        {
            var path = new StringBuilder(1024);
            uint flags = useVolumeGuid ? 1u : 0u; // VOLUME_NAME_GUID or VOLUME_NAME_DOS
            uint length = GetFinalPathNameByHandleW(Current, path, (uint)path.Capacity, flags);
            if (length >= path.Capacity && length <= 32768)
            {
                path.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandleW(Current, path, (uint)path.Capacity, flags);
            }
            if (length == 0 || length >= path.Capacity)
                throw new IOException("无法确认拖放目标的本机目录。");
            string value = path.ToString();
            if (useVolumeGuid && value.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                return value;
            if (!useVolumeGuid && value.StartsWith(@"\\?\", StringComparison.Ordinal) && RdpFileDropProtocol.IsDrivePath(value[4..]))
                return Path.TrimEndingDirectorySeparator(value[4..]);
            throw new IOException("无法确认拖放目标的本机目录。");
        }

        private void AddChecked(SafeFileHandle handle)
        {
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info, Marshal.SizeOf<AttributeTagInfo>()) ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                handle.Dispose();
                throw new IOException("拖放目标包含链接、无法访问或已经更改。");
            }
            _handles.Push(handle);
        }

        internal void Remove() => _handles.Pop().Dispose();

        public void Dispose()
        {
            while (_handles.TryPop(out var handle)) handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr attributes,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out AttributeTagInfo attributes, int bufferSize);

}

internal static class RdpFileDropFileSystem
{
    private const uint ReadFile = 0x00120089, WriteFile = 0x00120116, ReadDirectory = 0x00100081;
    private const uint ShareReadAndWrite = 3, Create = 2, OpenExisting = 1, Synchronous = 0x20;
    private const uint DirectoryFile = 0x01, NonDirectoryFile = 0x40, CaseInsensitiveAndDontReparse = 0x40 | 0x1000;

    internal static SafeFileHandle OpenSource(SafeFileHandle parent, string name)
        => OpenRelative(parent, name, ReadFile, ShareReadAndWrite, OpenExisting, Synchronous,
            "无法按普通权限读取拖放项目或路径经过链接：");

    internal static SafeFileHandle OpenDirectory(SafeFileHandle parent, string name)
        => OpenRelative(parent, name, ReadDirectory, ShareReadAndWrite, OpenExisting, DirectoryFile | Synchronous,
            "拖放目标包含链接、无法访问或已经更改：");

    internal static SafeFileHandle CreateDirectory(SafeFileHandle parent, string name)
        => OpenRelative(parent, name, ReadDirectory, ShareReadAndWrite, Create, DirectoryFile | Synchronous,
            "无法创建拖放文件夹：");

    internal static SafeFileHandle CreateFile(SafeFileHandle parent, string name)
        => OpenRelative(parent, name, WriteFile, 0, Create, NonDirectoryFile, "无法创建拖放文件：");

    // Root handles retain the checked location and relative opens reject any reparse processing.
    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string relative, uint access, uint share,
        uint disposition, uint options, string error)
    {
        ushort length = checked((ushort)(relative.Length * sizeof(char)));
        IntPtr text = Marshal.StringToHGlobalUni(relative);
        IntPtr name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString { Length = length, MaximumLength = length, Buffer = text }, name, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = name,
                Attributes = CaseInsensitiveAndDontReparse
            };
            int status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0, share,
                disposition, options, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
            throw new IOException(error + relative, new Win32Exception(RtlNtStatusToDosError(status)));
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public IntPtr Status;
        public nuint Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock io, IntPtr allocationSize, uint fileAttributes, uint share, uint disposition, uint options,
        IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll")]
    internal static extern int RtlNtStatusToDosError(int status);
}

internal static class RdpFileDropProtocol
{
    internal const string PreviewCommand = "rdpFileDropPreview";
    internal const int BufferSize = 128 * 1024, MaxRoots = 512, MaxDepth = 64;
    internal static readonly TimeSpan ApprovalLimit = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan TransferLimit = TimeSpan.FromHours(1);
    private const long MaxBytes = 64L * 1024 * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private const int TokenGroups = 2, TokenPrivileges = 3, TokenSessionId = 12, TokenElevation = 20, TokenIntegrityLevel = 25;
    private const uint QueryProcess = 0x1000, DuplicateAndQueryToken = 0x0002 | 0x0008;
    private const uint ImpersonateAndQueryToken = 0x0004 | 0x0008;
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();
    private static readonly string[] AdminGroups =
    {
        "S-1-5-32-544", "S-1-5-32-547", "S-1-5-32-548", "S-1-5-32-549", "S-1-5-32-550", "S-1-5-32-551", "S-1-5-114"
    };

    internal sealed record Frame(string Kind, string Name = "", long Length = 0);

    internal sealed class Budget
    {
        private int _entries;
        private long _bytes;

        internal void Add(long length)
        {
            if (length < 0 || length > MaxBytes - _bytes || ++_entries > MaxEntries)
                throw new InvalidDataException("单次拖放最多允许 64 GB 和 100,000 个项目。");
            _bytes += length;
        }
    }

    internal static string ExtendedPath(string path) => @"\\?\" + path;

    internal static bool IsDrivePath(string path) => path.Length >= 3 &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && Path.IsPathFullyQualified(path);

    internal static bool IsLocalDrive(string root) => GetDriveTypeW(root) is 2 or 3 or 5 or 6;

    internal static bool IsSafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name[^1] is '.' or ' ' ||
            name.IndexOfAny(InvalidNameCharacters) >= 0)
            return false;
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return false;
        return stem.Length != 4 || !(stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) || "123456789¹²³".IndexOf(stem[3]) < 0;
    }

    internal static async Task CopyBytesAsync(Stream source, Stream destination, long length, byte[] buffer,
        CancellationToken ct)
    {
        while (length > 0)
        {
            int count = (int)Math.Min(length, buffer.Length);
            int read = await source.ReadAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("拖放文件未完整读取。");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            length -= read;
        }
    }

    // Explorer's shell token has the interactive user's ordinary access even when SoulLink is elevated.
    internal static SafeAccessTokenHandle OpenDesktopToken(SecurityIdentifier expectedUser, int sessionId,
        bool primary = false)
    {
        const string unavailable = "无法取得当前桌面账号的普通权限，已取消文件拖放。";
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out uint pid) == 0 || pid == 0)
            throw new UnauthorizedAccessException(unavailable);
        using var process = OpenProcess(QueryProcess, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, DuplicateAndQueryToken, out var original))
            throw new UnauthorizedAccessException(unavailable);
        using (original)
        {
            if (!MatchesToken(original, expectedUser, sessionId))
                throw new UnauthorizedAccessException(unavailable);

            bool ordinaryDesktop = IsOrdinaryToken(original);
            if (primary && !ordinaryDesktop)
                return OpenCurrentRestrictedToken(expectedUser, sessionId);

            using var restricted = ordinaryDesktop ? null : CreateOrdinaryToken(original);
            var selected = restricted ?? original;
            if (restricted != null && (!MatchesToken(restricted, expectedUser, sessionId) ||
                !IsOrdinaryToken(restricted) || !HasOnlyTraversePrivilege(restricted)))
                throw new UnauthorizedAccessException(unavailable);

            const int securityImpersonation = 2, tokenPrimary = 1, tokenImpersonation = 2;
            const uint launchToken = 0x000B; // TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
            if (!DuplicateTokenEx(selected, primary ? launchToken : ImpersonateAndQueryToken,
                IntPtr.Zero, securityImpersonation, primary ? tokenPrimary : tokenImpersonation, out var token))
                throw new UnauthorizedAccessException(unavailable);
            return token;
        }
    }

    internal static SafeAccessTokenHandle OpenCurrentRestrictedToken(SecurityIdentifier expectedUser, int sessionId)
    {
        const string unavailable = "无法取得当前会话账号的普通权限令牌。";
        const uint launchAccess = 0x008B; // TOKEN_ADJUST_DEFAULT | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
        using var current = OpenProcess(QueryProcess, false, (uint)Environment.ProcessId);
        if (current.IsInvalid || !OpenProcessToken(current, launchAccess, out var caller))
            throw new UnauthorizedAccessException(unavailable);
        using (caller)
        {
            if (!MatchesToken(caller, expectedUser, sessionId))
                throw new UnauthorizedAccessException(unavailable);
            // Restricting the caller's own token permits direct CreateProcessAsUser without SeAssignPrimaryTokenPrivilege.
            var restricted = CreateOrdinaryToken(caller, restrictCallerDirectly: true);
            if (IsOrdinaryToken(restricted) && HasOnlyTraversePrivilege(restricted)) return restricted;
            restricted.Dispose();
            throw new UnauthorizedAccessException(unavailable);
        }
    }

    internal static long? ReadRoleLogonId(SafeAccessTokenHandle token)
    {
        const int tokenStatistics = 10, authenticationIdOffset = 8;
        long logonId = 0;
        return WithTokenBuffer(token, tokenStatistics, (buffer, length) =>
        {
            if (length < authenticationIdOffset + sizeof(long)) return false;
            logonId = Marshal.ReadInt64(buffer, authenticationIdOffset);
            return true;
        }) ? logonId : null;
    }

    internal static bool? ReadRoleElevation(SafeAccessTokenHandle token) =>
        GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) ? elevated != 0 : null;

    internal static bool MatchesRoleLaunchToken(SafeAccessTokenHandle token, SecurityIdentifier user, int sessionId,
        long logonId, bool elevated) =>
        MatchesToken(token, user, sessionId) && ReadRoleLogonId(token) == logonId && ReadRoleElevation(token) == elevated;

    private static bool MatchesToken(SafeAccessTokenHandle token, SecurityIdentifier user, int sessionId)
    {
        if (!GetTokenInformation(token, TokenSessionId, out int actual, sizeof(int), out _) || actual != sessionId)
            return false;
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        return identity.User == user && !identity.IsSystem;
    }

    private static bool IsOrdinaryToken(SafeAccessTokenHandle token)
    {
        if (!GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) || elevated != 0)
            return false;
        return WithTokenBuffer(token, TokenIntegrityLevel, (buffer, length) =>
        {
            string label = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            return uint.TryParse(label.AsSpan(label.LastIndexOf('-') + 1), out uint integrity) && integrity <= 0x2000;
        }) && WithTokenBuffer(token, TokenGroups, (buffer, length) =>
        {
            const uint denyOnly = 0x10;
            int count = Marshal.ReadInt32(buffer), size = Marshal.SizeOf<SidAndAttributes>(), offset = IntPtr.Size;
            if (count < 0 || count > (length - offset) / size) return false;
            for (int i = 0; i < count; i++, offset += size)
            {
                var group = Marshal.PtrToStructure<SidAndAttributes>(IntPtr.Add(buffer, offset));
                if (IsAdministrativeGroup(new SecurityIdentifier(group.Sid)) && (group.Attributes & denyOnly) == 0)
                    return false;
            }
            return true;
        });
    }

    private static bool IsAdministrativeGroup(SecurityIdentifier group)
    {
        string sid = group.Value;
        if (Array.IndexOf(AdminGroups, sid) >= 0) return true;
        return group.IsAccountSid() && sid[(sid.LastIndexOf('-') + 1)..] is "512" or "518" or "519" or "520" or "526" or "527";
    }

    private static bool HasOnlyTraversePrivilege(SafeAccessTokenHandle token)
    {
        if (!LookupPrivilegeValueW(null, "SeChangeNotifyPrivilege", out long traverse)) return false;
        return WithTokenBuffer(token, TokenPrivileges, (buffer, length) =>
        {
            int count = Marshal.ReadInt32(buffer);
            if (count < 0 || count > (length - sizeof(int)) / 12) return false;
            for (int i = 0; i < count; i++)
                if (Marshal.ReadInt64(buffer, sizeof(int) + i * 12) != traverse) return false;
            return true;
        });
    }

    internal static SafeAccessTokenHandle CreateOrdinaryToken(SafeAccessTokenHandle original,
        bool restrictCallerDirectly = false)
    {
        const string unavailable = "无法限制当前桌面账号的管理员权限，已取消文件拖放。";
        const int securityImpersonation = 2, tokenPrimary = 1;
        const uint adjustDefault = 0x80, mandatoryIntegrity = 0x20, luaTokenWithoutPrivileges = 0x4 | 0x1;
        SafeAccessTokenHandle? duplicate = null;
        if (!restrictCallerDirectly && !DuplicateTokenEx(original, DuplicateAndQueryToken | adjustDefault, IntPtr.Zero,
            securityImpersonation, tokenPrimary, out duplicate))
            throw new UnauthorizedAccessException(unavailable);
        using (duplicate)
        {
            var adjustable = duplicate ?? original;
            var toDisable = new List<SecurityIdentifier>();
            if (!WithTokenBuffer(adjustable, TokenGroups, (buffer, length) =>
            {
                int count = Marshal.ReadInt32(buffer), size = Marshal.SizeOf<SidAndAttributes>(), offset = IntPtr.Size;
                if (count < 0 || count > (length - offset) / size) return false;
                for (int i = 0; i < count; i++, offset += size)
                {
                    var group = new SecurityIdentifier(Marshal.ReadIntPtr(buffer, offset));
                    if (IsAdministrativeGroup(group)) toDisable.Add(group);
                }
                return true;
            }))
                throw new UnauthorizedAccessException(unavailable);

            int entrySize = Marshal.SizeOf<SidAndAttributes>();
            int sidBytes = toDisable.Count * entrySize;
            foreach (var sid in toDisable) sidBytes += sid.BinaryLength;
            IntPtr sids = Marshal.AllocHGlobal(sidBytes);
            try
            {
                int sidOffset = toDisable.Count * entrySize;
                for (int i = 0; i < toDisable.Count; i++)
                {
                    IntPtr pointer = IntPtr.Add(sids, sidOffset);
                    CopySid(toDisable[i], pointer);
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = pointer }, IntPtr.Add(sids, i * entrySize), false);
                    sidOffset += toDisable[i].BinaryLength;
                }
                if (!CreateRestrictedToken(adjustable, luaTokenWithoutPrivileges, toDisable.Count, sids,
                    0, IntPtr.Zero, 0, IntPtr.Zero, out var restricted))
                    throw new UnauthorizedAccessException(unavailable);
                try
                {
                    var medium = new SecurityIdentifier("S-1-16-8192");
                    int labelBytes = entrySize + medium.BinaryLength;
                    IntPtr label = Marshal.AllocHGlobal(labelBytes);
                    try
                    {
                        IntPtr sid = IntPtr.Add(label, entrySize);
                        CopySid(medium, sid);
                        Marshal.StructureToPtr(new SidAndAttributes { Sid = sid, Attributes = mandatoryIntegrity }, label, false);
                        if (!SetTokenInformation(restricted, TokenIntegrityLevel, label, labelBytes))
                            throw new UnauthorizedAccessException(unavailable);
                    }
                    finally { Marshal.FreeHGlobal(label); }
                    return restricted;
                }
                catch
                {
                    restricted.Dispose();
                    throw;
                }
            }
            finally { Marshal.FreeHGlobal(sids); }
        }
    }

    private static bool WithTokenBuffer(SafeAccessTokenHandle token, int informationClass, Func<IntPtr, int, bool> verify)
    {
        GetTokenInformationBuffer(token, informationClass, IntPtr.Zero, 0, out int required);
        if (required < sizeof(int) || required > 1024 * 1024) return false;
        IntPtr buffer = Marshal.AllocHGlobal(required);
        try
        {
            return GetTokenInformationBuffer(token, informationClass, buffer, required, out int written) &&
                written >= sizeof(int) && written <= required && verify(buffer, written);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void CopySid(SecurityIdentifier sid, IntPtr destination)
    {
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        Marshal.Copy(bytes, 0, destination, bytes.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int length,
        out int returned);

    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "GetTokenInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformationBuffer(SafeAccessTokenHandle token, int kind, IntPtr buffer, int length,
        out int returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existing, uint flags, int disableSidCount,
        IntPtr disabledSids, int deletePrivilegeCount, IntPtr deletePrivileges, int restrictedSidCount,
        IntPtr restrictedSids, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint desiredAccess, IntPtr attributes,
        int impersonationLevel, int tokenType, out SafeAccessTokenHandle token);
}
