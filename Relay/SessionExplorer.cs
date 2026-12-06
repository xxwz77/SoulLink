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
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static partial class SessionExplorer
{
    internal const string Command = "sessionExplorerPath";
    internal const string HelperArgument = "--session-explorer-path";
    internal const string MenuLeaseArgument = "--session-explorer-menu-lease";
    internal const string MenuInvokeArgument = "--session-explorer-menu-send";
    private const string PipePrefix = "SoulLink_SessionExplorer_";
    private const string Unavailable = "目标 Windows 会话或普通权限资源管理器已不可用。";
    private const string PathUnavailable = "该 Windows 用户无法读取这个本机文件或文件夹。";
    internal const string InvalidPath = "请选择本机盘符下的完整文件或文件夹路径。网络路径和虚拟地址不支持。";

    internal sealed record Binding(int SessionId, string OwnerSid, long LogonTime);
    internal sealed record LaunchRequest(string Key, Binding Session, bool MenuLease = false);
    internal sealed record Document(string Path, string? ExpectedIdentity);
    internal sealed record Reply(bool Ok, string Message, string? Identity = null);
    internal static string HostPipeName(string key) => PipePrefix + key;

    internal static Binding? Inspect(int sessionId)
    {
        var session = RdpSessionOperation.Inspect(sessionId);
        return session is { State: "Active", LogonTime: > 0 }
            ? new(session.Id, session.OwnerSid, session.LogonTime) : null;
    }

    internal static Binding? InspectLoggedOn(int sessionId)
    {
        var session = RdpSessionOperation.Inspect(sessionId);
        return session is { State: "Active" or "Disc" or "Connected", LogonTime: > 0 }
            ? new(session.Id, session.OwnerSid, session.LogonTime) : null;
    }

    internal static bool TryNormalizePath(string? value, out string path)
    {
        path = "";
        if (string.IsNullOrEmpty(value) || value.Length is < 3 or > 32760
            || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\')
            return false;

        string tail = value[3..].TrimEnd('\\');
        if (tail.Length > 0)
            foreach (string segment in tail.Split('\\'))
                if (!RdpFileDropProtocol.IsSafeName(segment) || segment.IndexOfAny(['*', '?', '<', '>', '"', '|']) >= 0)
                    return false;
        path = char.ToUpperInvariant(value[0]) + @":\" + tail;
        return true;
    }

    internal static uint StartInCurrentDesktop(string executable, LaunchRequest request, uint hostPid)
        => StartDesktopHelper(executable, request.Key, request.Session, hostPid,
            request.MenuLease ? MenuLeaseArgument : HelperArgument);

    // Only the product's own helper image is started here. Its payload arrives after it drops elevation.
    internal static uint StartDesktopHelper(string executable, string key, Binding session, uint hostPid, string mode,
        bool useDesktopEnvironment = false)
    {
        using var current = Process.GetCurrentProcess();
        if (hostPid == 0 || session == null || !Guid.TryParseExact(key, "N", out _)
            || session.SessionId != current.SessionId || Inspect(current.SessionId) != session)
            return 0;

        var user = new SecurityIdentifier(session.OwnerSid);
        using var ordinary = RdpFileDropProtocol.OpenDesktopToken(user, current.SessionId, primary: true);
        string args = $"\"{executable}\" {mode} {key} {hostPid}";
        return CreateDesktopChild(ordinary, executable, args, Path.GetDirectoryName(executable), useDesktopEnvironment);
    }

    private static uint CreateDesktopChild(SafeAccessTokenHandle token, string executable, string args,
        string? directory, bool useDesktopEnvironment, bool inheritRoleToken = false, bool checkOnly = false,
        Func<SafeProcessHandle, uint, uint>? confirm = null, bool startHidden = false, bool directOnly = false)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = "winsta0\\default" };
        if (startHidden) startup.Flags = 0x1; // STARTF_USESHOWWINDOW with SW_HIDE.
        IntPtr environment = IntPtr.Zero;
        uint flags = 0;
        if (useDesktopEnvironment)
        {
            // Do not inherit the elevated Relay's private deployment settings.
            if (!CreateEnvironmentBlock(out environment, token, false))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取目标 Windows 用户的环境。");
            flags = 0x400; // CREATE_UNICODE_ENVIRONMENT
        }
        try
        {
            if (checkOnly) return 0;
            var commandLine = new StringBuilder(args);
            bool started = inheritRoleToken
                ? CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero,
                    false, flags, environment, directory, ref startup, out var process)
                : CreateProcessAsUserW(token, executable, commandLine, IntPtr.Zero, IntPtr.Zero,
                    false, flags, environment, directory, ref startup, out process);
            if (!started)
            {
                int error = Marshal.GetLastWin32Error();
                // The role launch inherits the agent's primary token and never retries with a different token.
                if (inheritRoleToken || directOnly) throw new Win32Exception(error);
                if (!CreateProcessWithTokenW(token, 0, executable, new StringBuilder(args), flags, environment,
                        directory, ref startup, out process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法在目标会话创建普通权限子进程。");
            }
            CloseHandle(process.Thread);
            using var child = new SafeProcessHandle(process.Process, ownsHandle: true);
            return confirm?.Invoke(child, process.ProcessId) ?? process.ProcessId;
        }
        finally { if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment); }
    }

    internal static async Task<Reply> RequestAsync(Binding target, Document document,
        Func<LaunchRequest, CancellationToken, Task<uint>> start, Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized() || Inspect(target.SessionId) != target) return new(false, Unavailable);
        string key = Guid.NewGuid().ToString("N");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var pipe = CreatePipe(HostPipeName(key), target.OwnerSid);
            deadline.Token.ThrowIfCancellationRequested();
            uint child = await start(new(key, target), deadline.Token).ConfigureAwait(false);
            if (child == 0) return new(false, Unavailable);
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer)
                || peer != child || !authorized() || Inspect(target.SessionId) != target)
                return new(false, Unavailable);

            await BgiQueuePipe.WriteAsync(pipe, document, deadline.Token).ConfigureAwait(false);
            return await BgiQueuePipe.ReadAsync<Reply>(pipe, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "文件地址操作超时，请检查对应会话的资源管理器。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(false, Unavailable);
        }
    }

    internal static NamedPipeServerStream CreatePipe(string name, string ownerSid)
    {
        using var current = WindowsIdentity.GetCurrent();
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new PipeAccessRule(current.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(ownerSid),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, access);
    }

    internal static async Task KeepMenuAsync(Binding target, Func<LaunchRequest, CancellationToken, Task<uint>> start,
        Func<bool> authorized, Action<Reply> onReady, Action<string> onPath, CancellationToken ct)
    {
        string key = Guid.NewGuid().ToString("N");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        Process? helper = null;
        try
        {
            using var pipe = CreatePipe(HostPipeName(key), target.OwnerSid);
            if (!authorized()) { onReady(new(false, Unavailable)); return; }
            uint child = await start(new(key, target, MenuLease: true), deadline.Token).ConfigureAwait(false);
            if (child == 0) { onReady(new(false, Unavailable)); return; }
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer)
                || peer != child || !authorized() || Inspect(target.SessionId) != target)
            { onReady(new(false, Unavailable)); return; }
            helper = Process.GetProcessById((int)child);
            _ = helper.SafeHandle;
            var registration = await BgiQueuePipe.ReadAsync<Reply>(pipe, deadline.Token).ConfigureAwait(false);
            onReady(registration);
            if (!registration.Ok) return;
            while (!ct.IsCancellationRequested)
            {
                string path = await BgiQueuePipe.ReadAsync<string>(pipe, ct).ConfigureAwait(false);
                if (!authorized() || Inspect(target.SessionId) != target) break;
                if (path.Length is > 0 and <= 32760 && !path.Contains('\0')) onPath(path);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) onReady(new(false, Unavailable));
        }
        finally
        {
            if (helper != null)
            {
                using (helper)
                using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                {
                    try { await helper.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or Win32Exception) { }
                }
            }
        }
    }

    internal static int RunHelper(string[] args)
    {
        if (args.Length != 3 || !Guid.TryParseExact(args[1], "N", out var key)
            || !uint.TryParse(args[2], out uint parent) || parent == 0) return 2;
        using var current = Process.GetCurrentProcess();
        var binding = Inspect(current.SessionId);
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        if (binding == null || identity.User?.Value != binding.OwnerSid || !IsOrdinary(identity)) return 5;

        using var pipe = OpenPipe(HostPipeName(key.ToString("N")));
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        try
        {
            pipe.Connect(4000);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != parent)
                return 5;
            if (args[0] == MenuLeaseArgument)
            {
                SessionExplorerMenu.RegisterAndForwardAsync(pipe, key.ToString("N"), binding).GetAwaiter().GetResult();
                return 0;
            }
            var request = BgiQueuePipe.ReadAsync<Document>(pipe, lifetime.Token).GetAwaiter().GetResult();
            var result = Inspect(current.SessionId) == binding && CanHonorFileAcl(identity.AccessToken)
                ? CheckDocument(request, OpenInExplorer) : new(false, Unavailable);
            BgiQueuePipe.WriteAsync(pipe, result, lifetime.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            return 5;
        }
    }

    internal static NamedPipeClientStream OpenPipe(string name) => new(".", name,
        PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification, HandleInheritability.None);

    private static readonly SecurityIdentifier AdministratorsGroup = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal static bool? HasEnabledAdministratorGroup(WindowsIdentity identity) => identity.Groups?.Contains(AdministratorsGroup);

    internal static bool IsOrdinary(WindowsIdentity token)
        => !Environment.IsPrivilegedProcess && !token.IsSystem && HasEnabledAdministratorGroup(token) == false;

    private static bool CanHonorFileAcl(SafeAccessTokenHandle token)
    {
        if (!LookupPrivilegeValueW(null, "SeBackupPrivilege", out long backup) ||
            !LookupPrivilegeValueW(null, "SeRestorePrivilege", out long restore)) return false;
        const int privileges = 3, entrySize = 12, enabled = 2;
        GetTokenInformation(token, privileges, IntPtr.Zero, 0, out int size);
        if (size is < sizeof(int) or > 65536) return false;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, privileges, buffer, size, out int actual)) return false;
            int count = Marshal.ReadInt32(buffer);
            if (count < 0 || count > (actual - sizeof(int)) / entrySize) return false;
            for (int i = 0; i < count; i++)
            {
                int offset = sizeof(int) + entrySize * i;
                long id = Marshal.ReadInt64(buffer, offset);
                if ((id == backup || id == restore) && (Marshal.ReadInt32(buffer, offset + sizeof(long)) & enabled) != 0)
                    return false;
            }
            return true;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static Reply CheckDocument(Document request, Func<string, bool, bool> show)
    {
        if (!TryNormalizePath(request.Path, out string path)) return new(false, InvalidPath);
        if (GetDriveTypeW(path[..3]) is not (2 or 3 or 5 or 6))
            return new(false, InvalidPath);
        try
        {
            // Validate all components in this user process before the Shell parses the address.
            string prefix = path[..3];
            foreach (string part in path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                prefix = Path.Combine(prefix, part);
                if ((File.GetAttributes(prefix) & FileAttributes.ReparsePoint) != 0)
                    return new(false, "不支持包含符号链接、挂载点或其他重解析点的路径。");
            }
            const uint readData = 1, readAttributes = 0x80, shareReadWrite = 3, openExisting = 3;
            const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
            using var handle = CreateFileW(path, readData | readAttributes, shareReadWrite, IntPtr.Zero,
                openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
                || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                return new(false, PathUnavailable);

            var physical = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, physical, (uint)physical.Capacity, 1);
            if (length == 0 || length >= physical.Capacity)
                return new(false, "无法核实该盘符指向的本机卷。");
            string identifier = physical.ToString() + "|" + info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
            if (request.ExpectedIdentity == null) return new(true, "", identifier);
            if (!string.Equals(request.ExpectedIdentity, identifier, StringComparison.OrdinalIgnoreCase))
                return new(false, "两边的路径指向不同的文件或文件夹。");
            bool folder = (info.Attributes & (uint)FileAttributes.Directory) != 0;
            return show(path, folder)
                ? new(true, folder ? "已请求资源管理器打开文件夹。" : "已请求资源管理器定位文件。")
                : new(false, "普通权限资源管理器无法打开该位置。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(false, PathUnavailable);
        }
    }

    private static bool OpenInExplorer(string path, bool folder)
    {
        int apartment = CoInitializeEx(IntPtr.Zero, 2);
        if (apartment < 0) return false;
        try
        {
            IntPtr item = ILCreateFromPathW(path);
            if (item == IntPtr.Zero) return false;
            try
            {
                if (!folder) return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) >= 0;
                var info = new ShellExecuteInfo { Size = Marshal.SizeOf<ShellExecuteInfo>(),
                    Mask = 0x0400 | 0x0100 | 0x0004, Verb = "explore", Item = item, Show = 1 };
                return ShellExecuteExW(ref info);
            }
            finally { ILFree(item); }
        }
        finally { CoUninitialize(); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, Width, Height, BufferWidth, BufferHeight, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBuffer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Window;
        public string? Verb, File, Parameters, Directory;
        public int Show;
        public IntPtr Instance, Item;
        public string? Class;
        public IntPtr ClassKey;
        public uint HotKey;
        public IntPtr Icon, Process;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder args, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application,
        StringBuilder args, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags,
        IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags,
        string application, StringBuilder args, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long value);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer,
        int size, out int actual);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder result, uint size, uint flags);
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint method);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPathW(string path);
    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);
    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);
}

internal static class SessionExplorerMenu
{
    private const string SenderPipe = "SoulLink_SessionExplorer_Menu_";
    private const string Verb = "SoulLink.RdpExplorer";
    private const string Owner = "SoulLinkOwner";
    private const string Label = "通过 SoulLink 传递地址";

    internal sealed record Entry(string Parent, string Argument);
    internal static readonly Entry[] Entries =
    [
        new(@"Software\Classes\*\shell", "%1"),
        new(@"Software\Classes\Directory\shell", "%1"),
        new(@"Software\Classes\Directory\Background\shell", "%V")
    ];

    internal interface IMenuStore
    {
        bool Add(Entry entry, string lease, string command);
        void Remove(Entry entry, string lease);
    }

    internal static IDisposable Register(IMenuStore store, string executable, string lease)
    {
        var registered = new Registration(store, lease);
        try
        {
            foreach (var entry in Entries)
            {
                // A final literal character avoids backslash-quote ambiguity when Windows supplies a drive root.
                string command = $"\"{executable}\" {SessionExplorer.MenuInvokeArgument} {lease} \"{entry.Argument}.\"";
                if (!store.Add(entry, lease, command))
                    throw new InvalidOperationException("当前 Windows 用户的 SoulLink 菜单已被另一实例占用。");
                registered.Owned.Add(entry);
            }
            if (store is WindowsMenuStore) RefreshShell();
            return registered;
        }
        catch { registered.Dispose(); throw; }
    }

    private sealed class Registration(IMenuStore store, string lease) : IDisposable
    {
        internal readonly List<Entry> Owned = [];
        public void Dispose()
        {
            foreach (var entry in Owned)
                try { store.Remove(entry, lease); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            Owned.Clear();
            if (store is WindowsMenuStore) RefreshShell();
        }
    }

    private static void RefreshShell() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);

    private sealed class WindowsMenuStore : IMenuStore
    {
        public bool Add(Entry entry, string lease, string command)
        {
            using var parent = Registry.CurrentUser.CreateSubKey(entry.Parent);
            using var previous = parent.OpenSubKey(Verb);
            if (previous != null) return false;
            using var key = parent.CreateSubKey(Verb, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
            key.SetValue(Owner, lease);
            try
            {
                key.SetValue("", Label);
                key.SetValue("MultiSelectModel", "Single");
                using var child = key.CreateSubKey("command", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
                child.SetValue("", command);
                return true;
            }
            catch { Remove(entry, lease); throw; }
        }

        public void Remove(Entry entry, string lease)
        {
            using var parent = Registry.CurrentUser.OpenSubKey(entry.Parent, writable: true);
            using (var key = parent?.OpenSubKey(Verb))
                if (key?.GetValue(Owner) is not string actual || actual != lease) return;
            parent!.DeleteSubKeyTree(Verb, throwOnMissingSubKey: false);
        }
    }

    internal static async Task RegisterAndForwardAsync(NamedPipeClientStream host, string lease, SessionExplorer.Binding binding)
    {
        using var life = new CancellationTokenSource();
        string executable = AppIdentity.ResolveSelfExe();
        using var invocation = SessionExplorer.CreatePipe(SenderPipe + lease, binding.OwnerSid);
        NamedPipeServerStream? exclusive = null;
        IDisposable registration;
        try
        {
            // HKCU is shared by all sessions of the same SID. Only one lease may own these entries.
            exclusive = SessionExplorer.CreatePipe(SenderPipe + "Owner_" + binding.OwnerSid, binding.OwnerSid);
            registration = Register(new WindowsMenuStore(), executable, lease);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            exclusive?.Dispose();
            await BgiQueuePipe.WriteAsync(host, new SessionExplorer.Reply(false, "该用户的菜单无法添加或已由另一实例启用。"),
                life.Token).ConfigureAwait(false);
            return;
        }
        using var guard = exclusive;
        using var registered = registration;
        var owner = WatchOwnerAsync(host, life);
        try
        {
            await BgiQueuePipe.WriteAsync(host, new SessionExplorer.Reply(true, "右键菜单已启用。"), life.Token)
                .ConfigureAwait(false);
            while (!life.IsCancellationRequested)
            {
                await invocation.WaitForConnectionAsync(life.Token).ConfigureAwait(false);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    if (!BgiQueuePipe.GetNamedPipeClientProcessId(invocation.SafePipeHandle, out uint peer)
                        || !IsOwnProcess(peer, executable, binding) || SessionExplorer.Inspect(binding.SessionId) != binding)
                        continue;
                    string path = await BgiQueuePipe.ReadAsync<string>(invocation, deadline.Token).ConfigureAwait(false);
                    if (path.Length is > 0 and <= 32760 && !path.Contains('\0'))
                    {
                        await BgiQueuePipe.WriteAsync(host, path, deadline.Token).ConfigureAwait(false);
                        await BgiQueuePipe.WriteAsync(invocation, true, deadline.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!life.IsCancellationRequested) { }
                catch (IOException) when (!life.IsCancellationRequested) { }
                finally { if (invocation.IsConnected) invocation.Disconnect(); }
            }
        }
        finally
        {
            life.Cancel();
            await owner.ConfigureAwait(false);
        }
    }

    private static async Task WatchOwnerAsync(Stream pipe, CancellationTokenSource life)
    {
        try { await pipe.ReadAsync(new byte[1], life.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { life.Cancel(); }
    }

    internal static bool TryReadSelection(string[] args, out string path, out string key)
    {
        path = key = "";
        if (args.Length != 3 || !Guid.TryParseExact(args[1], "N", out Guid lease)
            || args[2].Length is < 2 or > 32761 || args[2][^1] != '.') return false;
        key = lease.ToString("N");
        path = args[2][..^1];
        return !path.Contains('\0');
    }

    internal static int RunInvocation(string[] args)
    {
        if (!TryReadSelection(args, out string path, out string lease)) return 2;
        using var self = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        var binding = SessionExplorer.Inspect(self.SessionId);
        if (binding == null || binding.OwnerSid != identity.User?.Value || !SessionExplorer.IsOrdinary(identity)) return 5;
        try
        {
            using var pipe = SessionExplorer.OpenPipe(SenderPipe + lease);
            pipe.Connect(1500);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer)
                || !IsOwnProcess(peer, AppIdentity.ResolveSelfExe(), binding)) return 5;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            BgiQueuePipe.WriteAsync(pipe, path, deadline.Token).GetAwaiter().GetResult();
            return BgiQueuePipe.ReadAsync<bool>(pipe, deadline.Token).GetAwaiter().GetResult() ? 0 : 5;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or TimeoutException or OperationCanceledException)
        {
            return 5;
        }
    }

    private static bool IsOwnProcess(uint pid, string executable, SessionExplorer.Binding binding)
    {
        if (pid == 0 || pid > int.MaxValue) return false;
        try
        {
            using var peer = Process.GetProcessById((int)pid);
            if (peer.SessionId != binding.SessionId || !string.Equals(peer.MainModule?.FileName, executable,
                StringComparison.OrdinalIgnoreCase) || !OpenProcessToken(peer.SafeHandle, 0x000A, out var token))
                return false;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                return !peer.HasExited && identity.User?.Value == binding.OwnerSid && SessionExplorer.IsOrdinary(identity);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or System.Security.SecurityException)
        {
            return false;
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);
    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
