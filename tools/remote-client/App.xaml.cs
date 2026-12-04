using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;

namespace SoulLink.RemoteClient;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _registered;
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        using var identity = WindowsIdentity.GetCurrent();
        string suffix = "SoulLink.RemoteClient." + identity.User!.Value;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + suffix + ".Activate");
        _instance = new Mutex(true, @"Local\" + suffix + ".Instance", out _ownsInstance);
        if (!_ownsInstance)
        {
            try { _ownsInstance = _instance.WaitOne(0); }
            catch (AbandonedMutexException) { _ownsInstance = true; }
        }
        if (!_ownsInstance)
        {
            AllowPrimaryForeground(suffix);
            _activate.Set();
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.SourceInitialized += (_, _) => SetProp(new WindowInteropHelper(window).Handle, suffix, new IntPtr(1));
        _registered = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(window.ActivateExisting);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _registered?.Unregister(null);
        _activate?.Dispose();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private static void AllowPrimaryForeground(string marker)
    {
        EnumWindows((window, _) =>
        {
            if (GetProp(window, marker) == IntPtr.Zero) return true;
            GetWindowThreadProcessId(window, out uint processId);
            if (processId != 0) AllowSetForegroundWindow(processId);
            return false;
        }, IntPtr.Zero);
    }

    private delegate bool WindowVisitor(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowVisitor visitor, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProp(IntPtr window, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
