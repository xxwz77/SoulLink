using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using SoulLink.Relay;
using SoulLink.Services;
using Point = SoulLink.Services.RdpFileDropViewport.Point;

internal static class RdpFileDropNativeCheck
{
    private const uint Visible = 0x10000000, Child = 0x40000000, Popup = 0x80000000;
    private const uint CreateSuspended = 0x00000004, WaitTimeout = 258;

    internal static void Run(string? helper, bool expectAccessDenied = false, string? explorerAgent = null)
    {
        string desktopName = "SoulLinkDropCheck-" + Guid.NewGuid().ToString("N");
        nint desktop = CreateDesktopW(desktopName, null, 0, 0, 0x01FF, 0);
        if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "create isolated drop desktop");
        Exception? failure = null;
        try
        {
            ThreadProcedure run = _ =>
            {
                try
                {
                    if (!SetThreadDesktop(desktop)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    CheckSyntheticViewport();
                    CheckLocalActiveX();
                }
                catch (Exception ex) { failure = ex; }
                return 0;
            };
            // The CLR initializes apartments before running a managed STA thread.
            // Attach this thread to the isolated desktop before OLE initializes.
            nint thread = CreateThread(0, 0, run, 0, 0, 0);
            if (thread == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                Check(WaitForSingleObject(thread, 12000) == 0, "isolated native checks complete within the deadline");
            }
            finally
            {
                CloseHandle(thread);
                GC.KeepAlive(run);
            }
            if (failure != null) throw new InvalidOperationException("isolated native drop regression", failure);
            if (explorerAgent != null)
                CheckSessionExplorerAgentAsync(Path.GetFullPath(explorerAgent), desktopName).GetAwaiter().GetResult();
            if (helper != null && expectAccessDenied)
            {
                CheckDeniedHelperAsync(Path.GetFullPath(helper), desktopName, desktop).GetAwaiter().GetResult();
            }
            else if (helper != null)
            {
                CheckPackagedHelperAsync(Path.GetFullPath(helper), desktopName, grantOnlyReadWrite: false).GetAwaiter().GetResult();
                CheckPackagedHelperAsync(Path.GetFullPath(helper), desktopName, grantOnlyReadWrite: true).GetAwaiter().GetResult();
                Console.WriteLine("Packaged file drop helper ready and closed after the owner disconnected in two generations.");
            }
        }
        finally { CloseDesktop(desktop); }
    }

    private static async Task CheckPackagedHelperAsync(string executable, string desktopName, bool grantOnlyReadWrite)
    {
        string key = Guid.NewGuid().ToString("N");
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        using var ordinary = GetOrdinaryToken(current);
        if (grantOnlyReadWrite && ordinary == null)
            throw new InvalidOperationException("The read/write-only pipe regression requires an elevated test host.");
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // The default mirrors the product when the host and desktop accounts have the same SID.
        // The second fixture keeps FullControl on the elevated-only group to test the desktop ACE alone.
        var host = grantOnlyReadWrite
            ? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            : current.User!;
        access.AddAccessRule(new PipeAccessRule(host, PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(current.User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using var pipe = NamedPipeServerStreamAcl.Create(RdpFileDropPortalWire.PipePrefix + key,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0, 0, access);
        var process = StartHelper(executable, desktopName, key, ordinary);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(timeout.Token);
            Check(GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) && peer == process.ProcessId,
                "only the identified isolated helper completes its handshake");
            if (ordinary != null)
                CheckOrdinaryProcess(process, current.User!);
            Check(await RdpFileDropPortalWire.ReadStartupAsync(pipe, timeout.Token) == RdpFileDropPortalStatus.Ready,
                "packaged helper registers its actual WinForms drop target and native Explorer hooks");
            Console.WriteLine(ordinary != null ? "The elevated test host launched and authenticated an ordinary helper token."
                : "The isolated test host was already running without elevation.");
            if (grantOnlyReadWrite) Console.WriteLine("The ordinary helper authenticated with the read/write-only desktop ACE.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Isolated helper failed to connect: " + ex.Message);
            throw;
        }
        finally
        {
            pipe.Dispose();
            try
            {
                Check(WaitForSingleObject(process.Process, 8000) == 0, "helper exits when the owning portal closes");
                Check(GetExitCodeProcess(process.Process, out uint exitCode) && exitCode == 0,
                    $"packaged helper exits cleanly (exit code 0x{exitCode:X8})");
            }
            finally
            {
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
    }

    private static async Task CheckDeniedHelperAsync(string executable, string desktopName, nint desktop)
    {
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        using var ordinary = GetOrdinaryToken(current)
            ?? throw new InvalidOperationException("The access-denied regression requires an elevated test host.");
        string key = Guid.NewGuid().ToString("N");
        string pipeName = RdpFileDropPortalWire.PipePrefix + key;
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, access);

        int denied = WindowsIdentity.RunImpersonated(ordinary, () =>
        {
            using var handle = CreateFileW(@"\\.\pipe\" + pipeName, 0xC0000000, 0, 0, 3, 0, 0);
            return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        });
        const int expectedExitCode = RdpFileDropPortalWire.AccessDeniedExitCode;
        Check(denied == expectedExitCode, $"ordinary token receives ERROR_ACCESS_DENIED from Windows (got {denied})");

        using var cancel = new CancellationTokenSource();
        Task connection = pipe.WaitForConnectionAsync(cancel.Token);
        // Only this fixture process changes its error mode. The child inherits it on the isolated desktop.
        const uint noSystemErrorDialogs = 0x0001 | 0x0002;
        uint previous = SetErrorMode(noSystemErrorDialogs);
        ProcessInfo process;
        try { process = StartHelper(executable, desktopName, key, ordinary, CreateSuspended); }
        finally { SetErrorMode(previous); }
        try
        {
            try { CheckOrdinaryProcess(process, current.User!); }
            finally { Check(ResumeThread(process.Thread) == 1, "resume the verified isolated helper"); }

            long deadline = Environment.TickCount64 + 8000;
            while (true)
            {
                Check(!connection.IsCompletedSuccessfully, "the denied helper must never establish a pipe connection");
                Check(!HasVisibleDialog(desktop), "no error dialog on the isolated desktop");
                uint result = WaitForSingleObject(process.Process, 25);
                if (result == 0) break;
                Check(result == WaitTimeout && Environment.TickCount64 < deadline,
                    "the denied helper exits promptly without a dialog");
            }
            Check(GetExitCodeProcess(process.Process, out uint exitCode) && exitCode == expectedExitCode,
                $"denied helper exits with {expectedExitCode} (got 0x{exitCode:X8})");
            Check(!HasVisibleDialog(desktop), "no error dialog after the denied helper exits");
            await cancel.CancelAsync();
            try
            {
                await connection;
                throw new InvalidOperationException("The denied helper unexpectedly connected to the pipe.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Console.WriteLine($"Ordinary helper PID {process.ProcessId} exited with {exitCode}: no IPC and no error dialog.");
        }
        finally
        {
            pipe.Dispose();
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
        }
    }

    private static bool HasVisibleDialog(nint desktop)
    {
        bool found = false;
        Check(EnumDesktopWindows(desktop, (window, _) =>
        {
            if (!IsWindowVisible(window)) return true;
            var name = new StringBuilder(32);
            GetClassNameW(window, name, name.Capacity);
            found |= name.ToString() == "#32770";
            return true;
        }, 0), "enumerate only the isolated desktop");
        return found;
    }

    private static async Task CheckSessionExplorerAgentAsync(string executable, string desktopName)
    {
        string scratch = Directory.CreateTempSubdirectory("SoulLinkExplorerIpc-").FullName;
        try
        {
            string file = Path.Combine(scratch, "实际助手 中文 探针.txt");
            File.WriteAllText(file, "temporary path probe");
            string key = Guid.NewGuid().ToString("N");
            using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            using var ordinary = GetOrdinaryToken(current)
                ?? throw new InvalidOperationException("The Explorer helper regression requires an elevated test host.");
            using var pipe = SessionExplorer.CreatePipe(SessionExplorer.HostPipeName(key), current.User!.Value);
            var process = StartHelper(executable, desktopName, key, ordinary,
                mode: SessionExplorer.HelperArgument);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await pipe.WaitForConnectionAsync(timeout.Token);
                CheckOrdinaryProcess(process, current.User);
                Check(BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) &&
                    peer == process.ProcessId, "the actual ordinary agent bound its unique path pipe");
                await BgiQueuePipe.WriteAsync(pipe, new SessionExplorer.Document(file, null), timeout.Token);
                var reply = await BgiQueuePipe.ReadAsync<SessionExplorer.Reply>(pipe, timeout.Token);
                Check(reply is { Ok: true, Identity.Length: > 0 }, "packaged ordinary agent read a temporary path");
                Check(WaitForSingleObject(process.Process, 3000) == 0 &&
                    GetExitCodeProcess(process.Process, out uint exit) && exit == 0,
                    "the shipped agent returns and exits after one authenticated document");
            }
            finally
            {
                pipe.Dispose();
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
        finally { Directory.Delete(scratch, recursive: true); }
        Console.WriteLine("Actual ordinary Session Explorer helper authenticated, probed and exited without launching Explorer.");
    }

    private static ProcessInfo StartHelper(string executable, string desktopName, string key,
        SafeAccessTokenHandle? ordinary, uint creationFlags = 0, string? mode = null)
    {
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>(), Desktop = "WinSta0\\" + desktopName };
        string args = $"\"{executable}\" " + (mode == null ? "" : mode + " ") + $"{key} {Environment.ProcessId}";
        ProcessInfo process;
        bool started = ordinary != null
            ? CreateProcessAsUserW(ordinary, executable, new StringBuilder(args), 0, 0, false, creationFlags,
                    0, null, ref startup, out process)
                || CreateProcessWithTokenW(ordinary, 0, executable, new StringBuilder(args), creationFlags,
                    0, null, ref startup, out process)
            : CreateProcessW(executable, new StringBuilder(args), 0, 0, false, creationFlags, 0, null, ref startup, out process);
        if (!started) throw new Win32Exception(Marshal.GetLastWin32Error(), "launch isolated desktop helper");
        return process;
    }

    private static void CheckOrdinaryProcess(ProcessInfo process, SecurityIdentifier owner)
    {
        Check(OpenProcessToken(process.Process, 0x0008, out var token), "read isolated helper token");
        using (token)
        using (var actual = new WindowsIdentity(token.DangerousGetHandle()))
            Check(actual.User == owner && IsElevated(token) == false,
                "the isolated helper uses the verified ordinary token for the same account");
    }

    private static SafeAccessTokenHandle? GetOrdinaryToken(WindowsIdentity current)
    {
        if (IsElevated(current.AccessToken) != true) return null;
        using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate |
            TokenAccessLevels.AssignPrimary | TokenAccessLevels.AdjustDefault);
        return RdpFileDropProtocol.CreateOrdinaryToken(caller.AccessToken, restrictCallerDirectly: true);
    }

    private static bool? IsElevated(SafeAccessTokenHandle token)
        => GetTokenElevation(token, 20, out int elevated, sizeof(int), out _) ? elevated != 0 : null;

    private static void CheckSyntheticViewport()
    {
        WndProc procedure = DefWindowProcW;
        nint instance = GetModuleHandleW(null);
        string[] names = ["SLTestWindow", "UIMainClass", "UIContainerClass", "OPContainerClass",
            "OPWindowClass", "IHWindowClass"];
        foreach (string name in names)
        {
            var type = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), WindowProcedure = procedure,
                Instance = instance, Name = name };
            if (RegisterClassExW(ref type) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), name);
        }
        nint Create(string name, nint parent, int x, int y, int width, int height, bool visible = true)
        {
            nint result = CreateWindowExW(0, name, "", (visible ? Visible : 0) | (parent == 0 ? Popup : Child),
                x, y, width, height, parent, 0, instance, 0);
            return result != 0 ? result : throw new Win32Exception(Marshal.GetLastWin32Error(), name);
        }

        nint root = Create("SLTestWindow", 0, 100, 100, 500, 400);
        try
        {
            nint wrapper = Create("SLTestWindow", root, 12, 12, 310, 220);
            nint main = Create("UIMainClass", wrapper, 8, 8, 300, 200);
            nint input = Create("UIContainerClass", main, 10, 10, 260, 170);
            nint output = Create("OPContainerClass", input, 0, 0, 260, 170);
            _ = Create("OPWindowClass", output, 10, 10, 240, 150);
            _ = Create("OPWindowClass", output, 0, 0, 250, 160, visible: false);
            nint mouse = Create("IHWindowClass", main, 20, 20, 240, 150);
            nint other = Create("UIMainClass", root, 350, 15, 100, 100);

            Check(RdpFileDropViewport.FindMainWindow(mouse) == main, "helper finds the same main HWND from input sibling");
            Check(RdpFileDropViewport.OwnsWindow(main, main), "ActiveX handle can itself be UIMainClass");
            Check(RdpFileDropViewport.OwnsWindow(root, main), "main HWND may be nested inside viewport");
            Check(!RdpFileDropViewport.OwnsWindow(wrapper, other), "reject another RDP viewport");
            Check(!RdpFileDropViewport.OwnsWindow(main, mouse), "reject non-main HWND claims");

            var screen = new Point(260, 200);
            Check(RdpFileDropViewport.TryGetRemotePoint(main, main, screen, 1920, 1080, true, out var scaled)
                && scaled == new Point(960, 432), "renderer, including sibling input window, provides scaled coordinates");
            Check(RdpFileDropViewport.TryGetRemotePoint(root, main, screen, 1920, 1080, false, out var scrolled)
                && scrolled == new Point(130, 70), "one-to-one coordinates use the native input origin");
            Check(!RdpFileDropViewport.TryGetRemotePoint(main, main, new Point(130, 130), 1920, 1080, true, out _),
                "reject letterbox margin and hidden renderer");
            Check(!RdpFileDropViewport.TryGetRemotePoint(root, main, new Point(475, 150), 1920, 1080, true, out _),
                "reject screen points over another RDP view");
            nint cover = Create("SLTestWindow", 0, 210, 175, 120, 75);
            try
            {
                Check(!RdpFileDropViewport.TryGetRemotePoint(main, main, screen, 1920, 1080, true, out _),
                    "reject a native window covering the RDP renderer");
            }
            finally { DestroyWindow(cover); }
        }
        finally
        {
            DestroyWindow(root);
            foreach (string name in names) UnregisterClassW(name, instance);
            GC.KeepAlive(procedure);
        }
    }

    private static void CheckLocalActiveX()
    {
        Check(Application.OleRequired() == ApartmentState.STA, "isolated OLE thread is STA");
        using var form = new Form { ShowInTaskbar = false };
        using var ax = new RdpHost { Dock = DockStyle.Fill };
        form.Controls.Add(ax);
        form.Show(); // This thread never switches the user's visible desktop.
        nint actual = ax.Handle;
        Check(ax.GetOcx() != null, "create Windows inbox RDP ActiveX without connecting");
        var className = new StringBuilder(64);
        _ = GetClassNameW(actual, className, className.Capacity);
        nint main = RdpFileDropViewport.FindMainWindow(actual);
        if (main == 0) main = FindWindowExW(actual, 0, "UIMainClass", null);
        Console.WriteLine($"Offline mstsc ActiveX AxHost.Handle class: {className}; main is host: {actual == main}");
        var classes = new List<string>();
        _ = EnumChildWindows(actual, (window, _) =>
        {
            var child = new StringBuilder(64);
            _ = GetClassNameW(window, child, child.Capacity);
            classes.Add(child.ToString());
            return true;
        }, 0);
        Console.WriteLine("Offline ActiveX child HWND classes: " + string.Join(", ", classes));
        if (main != 0) Check(RdpFileDropViewport.OwnsWindow(actual, main), "inbox mstsc ActiveX HWND is registered");

        var events = Guid.Parse("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        var ocx = ax.GetOcx()!;
        (int Id, Delegate Handler)[] handlers = [(4, (Action<int>)(_ => { })),
            (12, (Action<int, int>)((_, _) => { })), (33, (Action)(() => { }))];
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var binding in handlers) ComEventsHelper.Combine(ocx, events, binding.Id, binding.Handler);
            foreach (var binding in handlers)
                Check(ComEventsHelper.Remove(ocx, events, binding.Id, binding.Handler) != null,
                    "detach ActiveX event for hot disabling and re-enabling");
        }
    }

    private sealed class RdpHost() : AxHost("{A3BC03A0-041D-42E3-AD22-882B7865C9C5}");

    private static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    private delegate nint WndProc(nint window, uint message, nint w, nint l);
    private delegate uint ThreadProcedure(nint parameter);
    private delegate bool ChildWindowProcedure(nint window, nint data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size, Style;
        public WndProc WindowProcedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? Menu, Name;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, Width, Height, BufferWidth, BufferHeight, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBuffer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint CreateDesktopW(string name, string? device, nint deviceMode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool UnregisterClassW(string name, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string type, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string type, string? title);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint window, ChildWindowProcedure callback, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateThread(nint attributes, nuint stackSize, ThreadProcedure start,
        nint parameter, uint flags, nint threadId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(nint desktop, ChildWindowProcedure callback, nint data);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenElevation(SafeAccessTokenHandle token, int informationClass,
        out int information, int informationLength, out int returnLength);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint flags,
        string application, StringBuilder commandLine, uint creationFlags, nint environment, string? directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application,
        StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles,
        uint flags, nint environment, string? directory, ref StartupInfo startup, out ProcessInfo process);
}
