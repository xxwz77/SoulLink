#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Relay
{
    /// <summary>Resolves a physical screen point against the shell in the agent's Windows session.</summary>
    internal static class RdpDropDestination
    {
        private const uint GetRoot = 2;
        private const uint AllViewItems = 2;
        private const uint DisplayName = 0;
        private const uint FileSystemPath = 0x80058000;
        private const int UiaControlType = 30003;
        private const int UiaName = 30005;
        private const int UiaClassName = 30012;
        private const int UiaNativeWindowHandle = 30020;
        private const int UiaListItem = 50007;
        private const int UiaDataItem = 50029;
        private const int UiaScrollBar = 50014;
        private const int UiaHeader = 50034;
        private const int UiaHeaderItem = 50035;
        private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        private static readonly Guid AutomationClass = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static readonly Guid TopLevelBrowserService = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly SemaphoreSlim ResolverSlot = new(1, 1);

        internal enum ExplorerLaunch { Unavailable, Submitted, Cancelled, Unknown }

        internal static ExplorerLaunch SubmitDesktopBgiLaunch(string exe, string arguments, bool consent, Func<uint, bool> authorized)
            => SubmitDesktopProgramLaunch(exe, arguments, Path.GetDirectoryName(exe)!, consent, authorized);

        internal static ExplorerLaunch SubmitDesktopProgramLaunch(string exe, string arguments, string workingDirectory,
            bool consent, Func<uint, bool> authorized)
        {
            // The protected launch helper runs on an STA in the target user's interactive desktop.
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                return ExplorerLaunch.Unavailable;
            IntPtr desktop = GetShellWindow();
            if (desktop == IntPtr.Zero || GetWindowThreadProcessId(desktop, out uint shellPid) == 0 || !authorized(shellPid))
                return ExplorerLaunch.Unavailable;

            IShellWindows? windows = null;
            IBrowser? browser = null;
            IShellView? view = null;
            object? background = null;
            object? shell = null;
            bool invoking = false;
            try
            {
                windows = CreateCom<IShellWindows>(ShellWindowsClass);
                (browser, view, IntPtr viewWindow) = FindView(windows, desktop, desktop, isDesktop: true);
                if (GetWindowThreadProcessId(viewWindow, out uint viewPid) == 0 || viewPid != shellPid)
                    return ExplorerLaunch.Unavailable;

                // Follow the desktop view to its own Shell.Application, rather than creating one in this process.
                Guid dispatch = new("00020400-0000-0000-C000-000000000046");
                if (view.GetItemObject(0, ref dispatch, out background) < 0 ||
                    background is not IShellFolderViewDual folderView ||
                    folderView.GetApplication(out shell) < 0 || shell is not IShellDispatch2)
                    return ExplorerLaunch.Unavailable;

                if (GetShellWindow() != desktop || GetWindowThreadProcessId(desktop, out uint currentPid) == 0 ||
                    currentPid != shellPid || !authorized(shellPid))
                    return ExplorerLaunch.Unavailable;

                // IShellDispatch2 does not return a process handle. Issue exactly one call from the real shell.
                invoking = true;
                shell.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, shell,
                    [exe, arguments, workingDirectory, consent ? "runas" : "open", 1]);
                return ExplorerLaunch.Submitted;
            }
            catch (Exception ex) when (ex is COMException or TargetInvocationException or InvalidOperationException or
                MissingMethodException or InvalidCastException)
            {
                if (!invoking) return ExplorerLaunch.Unavailable;
                const int userCancelled = unchecked((int)0x800704C7);
                return (ex.InnerException ?? ex).HResult == userCancelled ? ExplorerLaunch.Cancelled : ExplorerLaunch.Unknown;
            }
            finally
            {
                Release(shell);
                Release(background);
                Release(view);
                Release(browser);
                Release(windows);
            }
        }

        internal static string Resolve(int x, int y)
        {
            if (!ResolverSlot.Wait(0))
                throw new InvalidOperationException("远程资源管理器正在处理拖放位置，请稍后重试。");

            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                // Explorer's cross-process IOleWindow::GetWindow needs an STA. This thread owns no UI.
                var thread = new Thread(() =>
                {
                    try { completion.SetResult(ResolveInSlot(new Point(x, y))); }
                    catch (Exception ex) { completion.SetException(ex); }
                }) { IsBackground = true, Name = "RDP drop destination" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch
            {
                ResolverSlot.Release();
                throw;
            }

            try { return completion.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult(); }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException("远程资源管理器没有及时响应，请稍后重新拖放。", ex);
            }
        }

        private static string ResolveInSlot(Point point)
        {
            try { return ResolveScreenPoint(point); }
            finally { ResolverSlot.Release(); }
        }

        private static string ResolveScreenPoint(Point point)
        {
            var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per-monitor v2.
            if (previousDpi == IntPtr.Zero)
                throw new InvalidOperationException("无法按远程屏幕像素定位拖放位置。");

            try
            {
                return ResolvePoint(point);
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException("无法读取远程资源管理器的拖放位置，请重试。", ex);
            }
            finally
            {
                SetThreadDpiAwarenessContext(previousDpi);
            }
        }

        private static string ResolvePoint(Point point)
        {
            RequireInputDesktop();
            if (MonitorFromPoint(point, 0) == IntPtr.Zero)
                throw new InvalidOperationException("拖放位置超出远程屏幕。");

            IntPtr hit = WindowFromPoint(point);
            IntPtr root = GetAncestor(hit, GetRoot);
            string rootClass = WindowClass(root);
            bool isDesktop = rootClass is "Progman" or "WorkerW";
            if (!isDesktop && rootClass is not ("CabinetWClass" or "ExploreWClass"))
                throw new InvalidOperationException("请将文件拖到远程 Windows 桌面或资源管理器的文件区。");

            var windows = CreateCom<IShellWindows>(ShellWindowsClass);
            IBrowser? browser = null;
            IShellView? view = null;
            IFolder? folder = null;
            IntPtr folderId = IntPtr.Zero;
            try
            {
                (browser, view, IntPtr viewWindow) = FindView(windows, root, hit, isDesktop);
                var folderView = (IFolderView)view;
                folder = GetFolder(folderView);
                folder.GetCurFolder(out folderId);
                string? background = isDesktop
                    ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                    : ShellName(folderId, FileSystemPath);
                if (background is null)
                    throw new InvalidOperationException("此资源管理器位置没有本地文件夹，请打开一个本地文件夹后再拖放。");
                background = LocalFolder(background);

                bool hitDesktopBackground = hit == root && isDesktop;
                bool allowDesktopViewBackground = isDesktop && hit == viewWindow;
                string? item = hitDesktopBackground ? null : HitItem(point, viewWindow, allowDesktopViewBackground);
                string destination = item is null ? background : FindItemFolder(folderView, folderId, item);

                RequireInputDesktop();
                if (WindowFromPoint(point) != hit ||
                    !ActiveViewStillMatches(browser, viewWindow, folderId) ||
                    (!hitDesktopBackground && !string.Equals(item, HitItem(point, viewWindow, allowDesktopViewBackground), StringComparison.Ordinal)))
                    throw new InvalidOperationException("拖放位置已变化，请重新拖放。");

                return destination;
            }
            finally
            {
                Marshal.FreeCoTaskMem(folderId);
                Release(folder);
                Release(view);
                Release(browser);
                Release(windows);
            }
        }

        private static (IBrowser Browser, IShellView View, IntPtr Window) FindView(
            IShellWindows windows, IntPtr root, IntPtr hit, bool isDesktop)
        {
            if (isDesktop)
            {
                IntPtr desktop = GetShellWindow();
                GetWindowThreadProcessId(desktop, out uint shellProcess);
                GetWindowThreadProcessId(root, out uint hitProcess);
                if (shellProcess == 0 || shellProcess != hitProcess)
                    throw new InvalidOperationException("无法确认拖放位置属于远程 Windows 桌面。");

                object location = 0; // CSIDL_DESKTOP
                object? empty = null;
                if (windows.FindWindow(ref location, ref empty, 8, out _, 1, out object? entry) == 0 && entry != null &&
                    TryView(entry, root, hit, desktop, out var target))
                    return target;
                throw new InvalidOperationException("远程 Windows 桌面当前不可用。");
            }

            if (hit != root)
            {
                windows.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    // Each Windows 11 tab can have a separate shell entry that shares the top-level HWND.
                    if (windows.Item(i, out object? entry) == 0 && entry != null &&
                        TryView(entry, root, hit, IntPtr.Zero, out var target))
                        return target;
                }
            }
            throw new InvalidOperationException("请将文件拖到资源管理器的文件区或其中的文件夹图标。");
        }

        private static bool TryView(object entry, IntPtr root, IntPtr hit, IntPtr desktop,
            out (IBrowser Browser, IShellView View, IntPtr Window) target)
        {
            IBrowser? browser = null;
            IShellView? view = null;
            target = default;
            try
            {
                Guid service = TopLevelBrowserService;
                Guid iid = typeof(IBrowser).GUID;
                if (entry is not IServiceProvider provider || provider.QueryService(ref service, ref iid, out browser) != 0 ||
                    browser == null || browser.GetWindow(out IntPtr browserWindow) < 0 ||
                    (desktop == IntPtr.Zero && GetAncestor(browserWindow, GetRoot) != root) ||
                    browser.QueryActiveShellView(out view) < 0 || view == null || view.GetWindow(out IntPtr viewWindow) < 0 ||
                    viewWindow == IntPtr.Zero)
                    return false;

                bool hitView = IsWindowVisible(viewWindow) && (hit == viewWindow || IsChild(viewWindow, hit));
                bool desktopBackground = desktop != IntPtr.Zero && hit == root &&
                    (root == desktop || GetAncestor(viewWindow, GetRoot) == root);
                if (!hitView && !desktopBackground)
                    return false;

                target = (browser, view, viewWindow);
                browser = null;
                view = null;
                return true;
            }
            finally
            {
                Release(view);
                Release(browser);
                Release(entry);
            }
        }

        private static bool ActiveViewStillMatches(IBrowser browser, IntPtr viewWindow, IntPtr folderId)
        {
            browser.QueryActiveShellView(out IShellView? view);
            IFolder? folder = null;
            IntPtr currentId = IntPtr.Zero;
            try
            {
                if (view == null || view.GetWindow(out IntPtr currentWindow) < 0 || currentWindow != viewWindow)
                    return false;
                folder = GetFolder((IFolderView)view);
                folder.GetCurFolder(out currentId);
                return ILIsEqual(folderId, currentId);
            }
            finally
            {
                Marshal.FreeCoTaskMem(currentId);
                Release(folder);
                Release(view);
            }
        }

        private static string? HitItem(Point point, IntPtr viewWindow, bool allowDesktopViewBackground)
        {
            IAutomation automation = CreateCom<IAutomation>(AutomationClass);
            ITreeWalker? walker = null;
            IElement? element = null;
            try
            {
                automation.GetRawViewWalker(out walker);
                automation.ElementFromPoint(point, out element);
                string? item = null;
                bool inFileList = false;
                for (int depth = 0; element != null && depth < 32; depth++)
                {
                    int controlType = element.Property(UiaControlType) is int type ? type : 0;
                    string? className = element.Property(UiaClassName) as string;
                    if (controlType is UiaScrollBar or UiaHeader or UiaHeaderItem || className is "UIColumnHeader" or "UIGroupHeader")
                        break;
                    if (item is null && controlType is UiaListItem or UiaDataItem)
                        item = element.Property(UiaName) as string ?? "";

                    inFileList |= className is "UIItemsView" or "SysListView32";
                    object? handle = element.Property(UiaNativeWindowHandle);
                    IntPtr window = handle is int value ? new IntPtr(value) : IntPtr.Zero;
                    if (inFileList && (window == viewWindow || IsChild(viewWindow, window)))
                        return item;
                    if (window == viewWindow)
                    {
                        if (allowDesktopViewBackground && item == null)
                            return null;
                        break;
                    }

                    walker.GetParent(element, out IElement? parent);
                    Release(element);
                    element = parent;
                }
                throw new InvalidOperationException("请将文件拖到资源管理器的文件区或其中的文件夹图标。");
            }
            finally
            {
                Release(element);
                Release(walker);
                Release(automation);
            }
        }

        private static string FindItemFolder(IFolderView view, IntPtr folderId, string item)
        {
            if (string.IsNullOrEmpty(item))
                throw new InvalidOperationException("无法识别拖放位置上的项目。");

            // Explorer can hide extensions or show identical names from multiple desktop folders.
            // Match shell items, including files, and refuse any ambiguous display name.
            view.ItemCount(AllViewItems, out int count);
            bool matched = false;
            string? path = null;
            for (int i = 0; i < count; i++)
            {
                view.Item(i, out IntPtr child);
                IntPtr absolute = IntPtr.Zero;
                try
                {
                    absolute = ILCombine(folderId, child);
                    if (!string.Equals(ShellName(absolute, DisplayName), item, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (matched)
                        throw new InvalidOperationException("此处有多个同名项目，无法确认文件夹。请先打开目标文件夹。");
                    matched = true;
                    path = ShellName(absolute, FileSystemPath);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(absolute);
                    Marshal.FreeCoTaskMem(child);
                }
            }
            return LocalFolder(path);
        }

        private static string LocalFolder(string? path)
        {
            if (path is null || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                GetDriveType(Path.GetPathRoot(path)) is 0 or 1 or 4 || !Directory.Exists(path))
                throw new InvalidOperationException("拖放目标需要是一个现有的本地文件夹。普通文件、快捷方式和虚拟位置不支持拖放。");
            return path;
        }

        private static IFolder GetFolder(IFolderView view)
        {
            Guid iid = typeof(IFolder).GUID;
            view.GetFolder(ref iid, out IFolder folder);
            return folder;
        }

        private static string? ShellName(IntPtr pidl, uint format)
        {
            if (pidl == IntPtr.Zero)
                return null;
            int result = SHGetNameFromIDList(pidl, format, out IntPtr name);
            try { return result == 0 ? Marshal.PtrToStringUni(name) : null; }
            finally { Marshal.FreeCoTaskMem(name); }
        }

        internal static void RequireInputDesktop()
        {
            IntPtr input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
            try
            {
                if (!IsDefaultDesktop(input) || !IsDefaultDesktop(GetThreadDesktop(GetCurrentThreadId())))
                    throw new InvalidOperationException("远程 Windows 桌面未解锁，当前无法接收拖放文件。");
            }
            finally
            {
                if (input != IntPtr.Zero)
                    CloseDesktop(input);
            }
        }

        private static bool IsDefaultDesktop(IntPtr desktop)
        {
            var name = new StringBuilder(32);
            return desktop != IntPtr.Zero && GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }

        private static string WindowClass(IntPtr window)
        {
            var name = new StringBuilder(64);
            return GetClassName(window, name, name.Capacity) != 0 ? name.ToString() : "";
        }

        private static T CreateCom<T>(Guid clsid) => (T)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)!;
        private static void Release(object? value)
        {
            if (value != null)
                Marshal.ReleaseComObject(value);
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct Point(int x, int y)
        {
            public readonly int X = x;
            public readonly int Y = y;
        }

        // The gaps preserve each native COM vtable without adding a WPF dependency to the agent.
        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellWindows
        {
            void GetCount(out int count);
            [PreserveSig] int Item([MarshalAs(UnmanagedType.Struct)] object index, [MarshalAs(UnmanagedType.IDispatch)] out object? window);
            void _VtblGap1_6();
            [PreserveSig] int FindWindow([MarshalAs(UnmanagedType.Struct)] ref object location,
                [MarshalAs(UnmanagedType.Struct)] ref object? root, int type, out int hwnd, int flags,
                [MarshalAs(UnmanagedType.IDispatch)] out object? window);
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider
        {
            [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IBrowser? browser);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBrowser
        {
            [PreserveSig] int GetWindow(out IntPtr window);
            void _VtblGap1_11();
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView? view);
        }

        [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellView
        {
            [PreserveSig] int GetWindow(out IntPtr window);
            void _VtblGap1_11();
            [PreserveSig] int GetItemObject(uint item, ref Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object? dispatch);
        }

        [ComImport, Guid("E7A1AF80-4D96-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellFolderViewDual
        {
            [PreserveSig] int GetApplication([MarshalAs(UnmanagedType.IDispatch)] out object? shell);
        }

        [ComImport, Guid("A4C6892C-3BA9-11D2-9DEA-00C04FB16162"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellDispatch2 { }

        [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFolderView
        {
            void _VtblGap1_2();
            void GetFolder(ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IFolder folder);
            void Item(int index, out IntPtr item);
            void ItemCount(uint flags, out int count);
        }

        [ComImport, Guid("1AC3D9F0-175C-11D1-95BE-00609797EA4F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFolder
        {
            void _VtblGap1_2();
            void GetCurFolder(out IntPtr pidl);
        }

        [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAutomation
        {
            void _VtblGap1_4();
            void ElementFromPoint(Point point, [MarshalAs(UnmanagedType.Interface)] out IElement? element);
            void _VtblGap2_8();
            void GetRawViewWalker([MarshalAs(UnmanagedType.Interface)] out ITreeWalker walker);
        }

        [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITreeWalker
        {
            void GetParent([MarshalAs(UnmanagedType.Interface)] IElement element, [MarshalAs(UnmanagedType.Interface)] out IElement? parent);
        }

        [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IElement
        {
            void _VtblGap1_7();
            [return: MarshalAs(UnmanagedType.Struct)] object? Property(int propertyId);
        }

        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int maxCount);
        [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(
            IntPtr handle, int index, StringBuilder info, int bytes, out int needed);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveType(string? root);
        [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(IntPtr pidl, uint format, out IntPtr name);
        [DllImport("shell32.dll")] private static extern IntPtr ILCombine(IntPtr parent, IntPtr child);
        [DllImport("shell32.dll")] private static extern bool ILIsEqual(IntPtr first, IntPtr second);
    }
}
