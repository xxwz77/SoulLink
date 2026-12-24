using System.Drawing;
using System.Diagnostics;
using System.Windows.Threading;

namespace SoulLink.Services;

// Deliberately excludes the Win32 hook adapter. No global hook, real cursor,
// foreground window, RDP session, or application instance is used by this check.
internal static class DesktopInputThreadCheck
{
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        Console.WriteLine("OK " + name);
    }

    public static void Main()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var ui = ready.Task.Result;
        var view = new NativeManualCaptureView(ui);
        bool Key(uint code, bool down)
        {
            bool swallowed = false;
            if (!DesktopInputThread.Run(() =>
            {
                if (Thread.CurrentThread != LowLevelKeyboardHook.InstalledOn) throw new Exception("wrong owner");
                swallowed = LowLevelKeyboardHook.Handler?.Invoke(new(code,code,false,down)) == true;
                return true;
            })) throw new Exception("input pump stalled");
            return swallowed;
        }
        void Drain() => ui.Invoke(() => { }, DispatcherPriority.Background);
        void Start()
        {
            ui.Invoke(() =>
            {
                view.Foreground = true;
                if (!NativeManualKeyboard.Start(view)) throw new Exception("install failed");
                NativeManualKeyboard.Activated(view);
            });
        }

        Start();
        Check(LowLevelKeyboardHook.InstalledOn != thread && LowLevelKeyboardHook.InstalledOn?.IsBackground == true,
            "installation off UI thread");
        Check(!Key(30,true) && !Key(30,false) && view.Releases == 0, "pending takeover passes input without cancelling");
        ui.Invoke(() => { view.Taken = true; NativeManualKeyboard.Activated(view); });
        Check(Key(30,true) && Key(30,false), "accepted pair");
        Drain();
        Check(view.Edges.SequenceEqual(new[] { NativeManualAction.KeyDown, NativeManualAction.KeyUp }),
            "ordered asynchronous delivery on the original UI");
        Check(Key(31,true), "hold key before stall");
        Drain();

        var mouse = new InputSnapshot<object>();
        using var blocked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        ui.BeginInvoke(new Action(() =>
        {
            NativeManualKeyboard.Activated(view);
            mouse.Publish(new());
            blocked.Set();
            resume.Wait(TimeSpan.FromSeconds(5));
        }));
        Check(blocked.Wait(2000), "isolated dispatcher blocked");
        try
        {
            Check(Key(32,true) && Key(32,false), "input pump runs during UI stall");
            Thread.Sleep(InputSnapshot<object>.ExpiryMs + 80);
            Check(DesktopInputThread.Run(() => mouse.Read() == null), "expired mouse authorization");
            Check(!Key(33,true) && !Key(33,false), "fresh physical keys pass while UI is blocked");
            Check(Key(31,false), "previously captured up stays paired");
        }
        finally { resume.Set(); }
        Drain();
        Check(view.Releases == 1 && view.Edges.Count == 3, "relock without replay after stall");
        Start();
        Check(Key(34,true), "second takeover");
        Drain();
        view.Foreground = false;
        Check(!Key(35,true) && !Key(35,false), "loss of foreground passes new presses");
        Drain();
        Check(view.Releases == 2, "releases old capture on blur");
        Start();
        Check(Key(34,false), "held key cannot leak to next owner");
        Drain();
        Check(view.Edges.Count == 4, "no cross-session release");
        ui.Invoke(view.Relock);
        Check(DesktopInputThread.Run(() => LowLevelKeyboardHook.Handler == null), "installed and removed on same thread");

        var desktop = new Rectangle(0,0,1920,1080);
        var area = new Rectangle(15,15,900,500);
        Rectangle active = desktop;
        var clip = new CursorClip.Ownership(() => active, value => { active = value ?? desktop; return true; }, () => desktop);
        object first = new(), second = new();
        clip.Apply(area, first);
        clip.Apply(area, second);
        clip.ReleaseOwned(first);
        Check(active == area, "expired owner cannot undo newer clip at same coordinates");
        clip.ReleaseOwned(second);
        Check(active == desktop, "current owner can free clip");
        // Keep the Input queue non-empty long enough to starve the old Background
        // pulse. The UI remains responsive. No input may need to arrive to keep
        // the current authorization alive.
        Start();
        int baseline = view.Releases, pulses = 0, moves = 0;
        using var complete = new ManualResetEventSlim();
        IDisposable? observe = null;
        ui.Invoke(() =>
        {
            observe = TickHub.RegisterInputRefresh(ui, () => pulses++);
            var busy = Stopwatch.StartNew();
            void Input()
            {
                moves++;
                Thread.SpinWait(4000);
                if (busy.ElapsedMilliseconds < 1200)
                    ui.BeginInvoke(DispatcherPriority.Input, (Action)Input);
                else complete.Set();
            }
            ui.BeginInvoke(DispatcherPriority.Input, (Action)Input);
        });
        Check(complete.Wait(5000), "sustained input finished");
        Drain();
        Check(pulses >= 5 && moves > 50 && view.Releases == baseline && Key(35,true) && Key(35,false),
            $"1200ms of continuous input preserved grant ({pulses} pulses, {moves} events)");
        Drain();
        ui.Invoke(() =>
        {
            observe!.Dispose();
            Check(NativeManualKeyboard.AcceptPointer(view,new(1)), "valid pointer");
            Check(!NativeManualKeyboard.AcceptPointer(view,new(2)) && view.Releases == baseline + 1,
                "changed scope revoked pointer");
        });
        int stopped = pulses;
        Start();
        ui.Invoke(() =>
        {
            Thread.Sleep(460);
            Check(!NativeManualKeyboard.AcceptPointer(view,new(1)), "stale pointer cannot revive grant");
        });
        Drain();
        Check(pulses == stopped && view.Releases == baseline + 2, "no pulse after disposal, single release");
        var lease = new InputSnapshot<object>();
        var token = new object();
        lease.Publish(token);
        Check(!lease.Touch(new object()), "foreign owner cannot renew");
        Thread.Sleep(390);
        Check(!lease.Touch(token) && lease.Read() == null, "expiry survives motion");
        lease.Publish(token);
        lease.Publish(null);
        Check(!lease.Touch(token), "withdrawn grant cannot be revived by input");
        ui.InvokeShutdown();
        Check(thread.Join(2000), "isolated UI shut down");
    }
}

internal enum NativeManualAction { KeyDown, KeyUp }
internal enum NativeManualCondition { Taken, Unlocking }
internal readonly record struct NativeManualEvent(NativeManualAction Action, ushort Code, ushort Flags);
internal readonly record struct NativeManualScope(int Owner)
{
    internal bool SameOwner(NativeManualScope other) => Owner == other.Owner;
}
internal sealed class NativeManualCaptureView(Dispatcher ui)
{
    internal bool Taken;
    internal volatile bool Foreground = true;
    internal int Releases;
    internal List<NativeManualAction> Edges = [];
    internal bool HasKeyboardForeground() => Foreground;
    internal NativeManualCondition InspectManualInput()
    {
        ui.VerifyAccess();
        return Taken ? NativeManualCondition.Taken : NativeManualCondition.Unlocking;
    }
    internal NativeManualScope? ReadKeyboardScope()
    {
        ui.VerifyAccess();
        return Taken && Foreground ? new(1) : null;
    }
    internal bool LocalKey(NativeManualScope scope, LowLevelKeyboardHook.ScanEvent key, NativeManualEvent evt,
        bool repeat, uint modifiers) { ui.VerifyAccess(); return false; }
    internal bool QueueKeyboard(NativeManualScope scope, NativeManualEvent evt, bool repeat)
    {
        ui.VerifyAccess();
        Edges.Add(evt.Action);
        return true;
    }
    internal string LastReason = "";
    internal void RelockForInput(string reason)
    {
        LastReason = reason;
        Relock();
    }

    internal void Relock()
    {
        ui.VerifyAccess();
        Releases++;
        NativeManualKeyboard.End(this);
    }
}
internal sealed class LowLevelKeyboardHook : IDisposable
{
    internal readonly record struct ScanEvent(uint VirtualKey, uint ScanCode, bool Extended, bool Down);
    internal static Thread? InstalledOn;
    internal static Func<ScanEvent,bool>? Handler;
    internal Func<ScanEvent,bool>? HandleForegroundScanCode;
    internal static bool IsPhysicalKeyDown(int key) => false;
    internal static uint CurrentModifiers => 0;
    internal bool IsHooked => Handler != null;
    internal bool Install()
    {
        InstalledOn = Thread.CurrentThread;
        Handler = HandleForegroundScanCode;
        return true;
    }
    internal void Uninstall()
    {
        if (Thread.CurrentThread != InstalledOn) throw new Exception("uninstall on wrong thread");
        Handler = null;
    }
    public void Dispose() => DesktopInputThread.Remove(Uninstall);
}
internal static class App
{
    internal static void AppendErrorLog(string context, Exception error) => throw new Exception(context, error);
}
