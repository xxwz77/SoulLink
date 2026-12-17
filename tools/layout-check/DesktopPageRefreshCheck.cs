using System;
using System.Windows;
using System.Windows.Threading;
using System.Threading;
using SoulLink.Services;

namespace SoulLink;

internal static class App
{
    public static void AppendErrorLog(string name, Exception error) => throw new Exception(name, error);
}

internal static class DesktopPageRefreshCheck
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void BlockedUi()
    {
        var app = new Application();
        int ui = 0, main = 0, alternate = 0, overlap = 0;
        using var wait = new ManualResetEventSlim();
        using var refresh = TickHub.Register("ui", 1, () => { app.Dispatcher.VerifyAccess(); ui++; });
        using var slow = TickHub.RegisterBackground("slow", 1, () =>
        {
            Interlocked.Increment(ref overlap);
            wait.Wait(TimeSpan.FromSeconds(145));
        });
        using var host = TickHub.RegisterBackground("host", 15, () => Interlocked.Increment(ref main));
        using var guest = TickHub.RegisterBackground("guest", 15, () => Interlocked.Increment(ref alternate));
        // Intentionally never pump WPF for longer than one online lease.
        Thread.Sleep(TimeSpan.FromSeconds(126));
        slow.Dispose();
        wait.Set();
        Check(ui == 0 && main >= 8 && alternate >= 8 && overlap == 1,
            $"blocked ui={ui}, main={main}, alternate={alternate}, slow={overlap}");
        app.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        Check(ui == 1, "one coalesced refresh");
        TickHub.Stop();
        int count = main + alternate;
        Thread.Sleep(1200);
        Check(TickHub.SubscriberCount == 0 && count == main + alternate, "shutdown");
        Console.WriteLine($"PASS 126s blocked dispatcher, host={main}, guest={alternate}, no reentry, coalesced UI");
    }

    // Deterministic page and disposal checks without a dispatcher loop.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--blocked-ui"]) { BlockedUi(); return; }
        Action pump = TickHub.StepForTest;
        int progress = 0, pulses = 0, catches = 0;
        var activity = new System.Threading.Tasks.TaskCompletionSource<bool>();
        using var business = TickHub.Register("business", 1, () => progress++);
        using var collector = TickHub.RegisterBackground("collector", 1, () => activity.TrySetResult(true));
        var overview = new DesktopPageRefresh("overview");
        var data = new DesktopPageRefresh("data");
        void Set(DesktopPageRefresh page, bool visible = true, bool minimized = false, bool active = true)
        {
            if (page.Update(DesktopPageRefresh.Resolve(visible, minimized, active), () => pulses++)) catches++;
        }
        Set(overview, visible: false);
        Set(data, minimized: true);
        pump();
        Check(activity.Task.Wait(5000) && progress == 1 && pulses == 0 && catches == 0, "hidden business ticks");
        Set(overview);
        Set(overview);
        pump();
        Check(pulses == 1 && catches == 1 && TickHub.SubscriberCount == 3, "focused");
        Set(overview, active: false);
        for (int i = 0; i < 4; i++) { Set(overview, active: false); pump(); }
        Check(pulses == 1 && catches == 1 && !overview.Focused && overview.Visible, "inactive throttle");
        pump();
        Check(pulses == 2, "inactive progress");
        Set(overview);
        Set(overview);
        Check(catches == 2 && overview.Focused, "focus catch-up");
        int request = overview.Generation;
        Set(overview, minimized: true);
        Set(overview, visible: false);
        for (int i = 0; i < 10; i++) pump();
        Check(pulses == 2 && progress == 17 && TickHub.SubscriberCount == 2, "tray");
        Set(overview);
        Check(request != overview.Generation && catches == 3, "invalidate suspended result");
        for (int i = 0; i < 1000; i++)
        {
            Set(overview, visible: false);
            Set(data);
            Set(data);
            pump();
            Set(data, visible: false);
            Set(overview);
            pump();
            Check(TickHub.SubscriberCount == 3, "duplicate clock");
        }
        Set(overview, visible: false);
        Check(catches == 2003 && pulses == 2002 && progress == 2017 && TickHub.SubscriberCount == 2, "page switch");
        Console.WriteLine("PASS 1000 switch cycles, 2017 ticks, background activity, activation and stale results");
    }
}
