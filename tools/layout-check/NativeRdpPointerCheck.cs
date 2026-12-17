using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Services;
using SoulLink.Relay;
using Rectangle = System.Drawing.Rectangle;

internal static class NativeRdpPointerCheck
{
    internal static void Run()
    {
        var bitmap = new WriteableBitmap(960, 540, 96, 96, PixelFormats.Bgr32, null);
        var cpu = new Tile(new Image { Source = bitmap, Stretch = Stretch.Uniform }, 1);
        var gpu = new Tile(new Border { Background = Brushes.Transparent }, 2);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(cpu.Host);
        panel.Children.Add(gpu.Host);
        var window = new Window { Width = 860, Height = 340, Left = -2410, Top = -1280, Content = panel,
            ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize };
        Tile? selected = null;
        void Pick(Tile tile)
        {
            if (selected != null) selected.Relock();
            selected = tile;
            tile.SelectionEvents++;
        }
        foreach (var tile in new[] { cpu, gpu })
        {
            NativeManualPointerGesture.BindTileSelection(tile.Host, () => !ReferenceEquals(tile, selected), () => Pick(tile));
            tile.IsSelected = () => ReferenceEquals(tile, selected);
        }
        try
        {
            window.Show();
            window.UpdateLayout();
            CheckResizeBorder(window);
            CheckLookTargets();
            cpu.Poll();
            gpu.Poll();
            Require(cpu.State == NativeManualCondition.Locked && gpu.State == NativeManualCondition.Locked, "both pictures start protected");

            foreach (var tile in new[] { cpu, gpu })
            {
                CheckFreeLookPointer((FrameworkElement)tile.Host.Child);
                Require(tile.Press() && tile.ClickEvents == 1 && ReferenceEquals(tile, selected),
                    "tile selection tunnels to exact picture and begins takeover");
                Require(tile.State == NativeManualCondition.Unlocking, "takeover is pending before reader poll");
                tile.Poll();
                Require(tile.State == NativeManualCondition.Taken, "native acknowledgment grants control");
                tile.ReportLayoutLeaveWithoutMoving();
                Require(tile.State == NativeManualCondition.Taken, "layout under a stationary cursor preserves keyboard control");
                int heldPolls = HoldAcrossStatusPoll(tile);
                Require(heldPolls >= 1 && tile.PressIsHeld, "350ms hold retains the swallowed click across status polling");
                Require(tile.Release(), "matching release is consumed locally");
                tile.Poll();
                Require(tile.Native.MouseActions == 0 && tile.Native.Actions.Count(a => a == NativeManualAction.Unlock) == 1,
                    "takeover press and release send no remote mouse actions");

                Require(tile.Press() && tile.Release(), "next physical click routes to already-granted picture");
                tile.Poll();
                Require(tile.Native.MouseActions == 2, "ordinary click submits exactly one down/up to the current connection");

                tile.Move(new Point(-2, -2));
                tile.Poll();
                Require(tile.State == NativeManualCondition.Locked && tile.Native.Actions[^1] == NativeManualAction.Relock,
                    "leaving actual picture revokes exact native grant");
            }
            Require(cpu.SelectionEvents == 1 && gpu.SelectionEvents == 1 && cpu.Native.MouseActions == 2 && gpu.Native.MouseActions == 2,
                "switching tiles neither swallows the new takeover nor forwards it to the former tile");
            Console.WriteLine("PASS: WPF CPU/GPU capture routing, 350ms hold across status polling, local release, pointer-leave relock, and tile switching");
        }
        finally { window.Close(); }
    }

    private static void CheckResizeBorder(Window window)
    {
        var desktop = new Rectangle(-12000, -8000, 24000, 16000);
        var current = desktop;
        var clip = new CursorClip.Ownership(() => current, area => { current = area ?? desktop; return true; }, () => desktop);
        var rect = NativeRdpPictureGeometry.ScreenPixels(window, new Rect(window.RenderSize));
        int l = rect.X, t = rect.Y, r = l + rect.Width - 1, b = t + rect.Height - 1;
        int mx = (l+r)/2, my = (t+b)/2;
        var edges = new[] { (l,my,10), (r,my,11), (mx,t,12), (mx,b,15),
            (l,t,13), (r,t,14), (l,b,16), (r,b,17) };
        nint Hit(int x, int y)
        {
            bool handled = false;
            nint packed = (nint)(uint)((y << 16) | (x & 0xffff));
            var hit = WindowResizeHit.Test(window, packed, clip, ref handled);
            Require(handled == (hit != 0), "only a border hit consumes the message");
            return hit;
        }
        foreach (var (x,y,hit) in edges) Require(Hit(x,y) == hit, "ordinary resize");
        Require(clip.Apply(new(l,t,rect.Width,rect.Height)), "capture full picture");
        foreach (var (x,y,_) in edges) Require(Hit(x,y) == 1, "captured edge remains client area");
        Require(Hit(mx,my) == 0, "interior is left to WPF");
        Require(clip.Apply(new(l,t,mx-l,rect.Height)), "capture left tile");
        Require(Hit(l,my) == 1 && Hit(r,my) == 11 && Hit(mx,t) == 12, "only captured pixels override resizing");
        clip.Release();
        foreach (var (x,y,hit) in edges) Require(Hit(x,y) == hit, "resize restored after exit");
        Console.WriteLine("PASS: all eight resize hits, signed screen positions, tile bounds and release");
    }

    private static void CheckLookTargets()
    {
        foreach (double scale in new[] { .5, .75, 1, 1.25, 1.5 })
        foreach (var (x,y) in new[] { (0,0), (1919,0), (0,1079), (1919,1079), (960,540) })
        {
            Require(NativeInputPixelMap.TryMap((x+.5)*scale, (y+.5)*scale, 1920*scale, 1080*scale,
                1920, 1080, false, out var pixel), "picture click maps to desktop");
            var target = new LookPointerTarget(pixel.X, pixel.Y, 1920, 1080);
            int calls = 0;
            bool Move(int px,int py) { calls++; return px == x && py == y; }
            Require(target.Align(true,1920,1080,Move) && calls == 1, "correct visible cursor drift");
            Require(target.Align(false,1920,1080,Move) && calls == 1, "hidden game cursor keeps relative movement");
            Require(!target.Align(true,1280,720,Move) && calls == 1, "reject stale desktop dimensions");
        }
        Require(!new LookPointerTarget(-1,0,1920,1080).Align(true,1920,1080,(_,_) => true) &&
            !new LookPointerTarget(1920,0,1920,1080).Align(true,1920,1080,(_,_) => true),
            "invalid edge positions do not move the remote cursor");
        Console.WriteLine("PASS: visible cursor correction, hidden cursor, scale, invalid coordinates and resolution change");
    }

    private static void CheckFreeLookPointer(FrameworkElement surface)
    {
        // 只替换屏幕裁剪调用，不接管测试机鼠标。WPF 的布局、DPI 和光标查询走实际事件。
        var content = surface is Image image ? VisualTreeHelper.GetContentBounds(image) : new Rect(surface.RenderSize);
        var visible = NativeRdpPictureGeometry.VisibleBounds(surface, surface, content);
        var expected = NativeRdpPictureGeometry.ScreenPixels(surface, visible);
        int calls = 0, releases = 0, reads = 0;
        var desktop = new Rectangle(-12000, -8000, 24000, 16000);
        var bounds = new Rectangle(expected.X, expected.Y, expected.Width, expected.Height);
        Rectangle? current = desktop;
        bool accept = true;
        var clip = new CursorClip.Ownership(() => { reads++; return current; }, area =>
        {
            if (!accept) return false;
            if (area.HasValue) calls++;
            else releases++;
            current = area ?? desktop;
            return true;
        }, () => desktop);
        Cursor Query()
        {
            var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = Mouse.QueryCursorEvent, Cursor = Cursors.None };
            surface.RaiseEvent(query);
            return query.Cursor;
        }
        surface.Cursor = Cursors.Cross;
        NativeLookPointer CreatePointer() => new(surface, clip, () => visible);
        using var pointer = CreatePointer();
        Require(pointer.Update() && Query() == Cursors.Arrow, "free-look local pointer is visible");
        Require(current == bounds && bounds.Width > 100 && bounds.Height > 100, "clip follows visible picture instead of 3x3");
        Require(pointer.Update() && calls == 1, "unchanged viewport does not reapply clip");
        int initialReads = reads;
        Require(pointer.KeepInside(bounds.Location) && pointer.KeepInside(new(bounds.Right-1, bounds.Bottom-1)) &&
            calls == 1 && reads == initialReads, "in-bounds motion stays captured without querying system clip");
        current = desktop;
        Require(pointer.KeepInside(new(bounds.Right, bounds.Bottom-1)) && current == bounds && calls == 2,
            "motion into the next tile immediately restores lost clip");
        current = desktop;
        Require(pointer.Update() && current == bounds && calls == 3, "idle refresh repairs reset without layout change");
        using (var other = CreatePointer())
            Require(!other.Update(), "a second tile cannot take over the active clip");
        visible.Width /= 2;
        Require(pointer.Update() && calls == 4 && current?.Width < expected.Width, "resize refreshes bounds");
        var resized = visible;
        visible = Rect.Empty;
        Require(!pointer.Update(), "no capture on hidden picture");
        pointer.Dispose();
        pointer.Dispose();
        Require(releases == 1 && !pointer.KeepInside(bounds.Location) && Query() == Cursors.Cross,
            "exit restores prior cursor exactly once");
        visible = resized;
        accept = false;
        using (var rejected = CreatePointer())
            Require(!rejected.Update(), "failed capture is not active");
        Require(releases == 1 && Query() == Cursors.Cross, "failed start does not release another clip");
        accept = true;
        var foreign = new Rectangle(bounds.Right + 10, bounds.Y, 100, 100);
        using (var replaced = CreatePointer())
        {
            Require(replaced.Update(), "re-enter free look");
            current = foreign;
            Require(!replaced.KeepInside(foreign.Location), "do not replace a foreign clip after escape");
        }
        using (var busy = CreatePointer())
            Require(!busy.Update() && current == foreign && releases == 1, "leave another window's clip untouched");
        current = desktop;
        using (var lost = CreatePointer())
        {
            Require(lost.Update(), "free look after foreign clip ends");
            current = desktop;
            accept = false;
            Require(!lost.KeepInside(foreign.Location), "failed recovery ends capture");
        }
        Require(!clip.IsClipped && current == desktop && releases == 1, "lost clip leaves no stale ownership");
        var ignored = new CursorClip.Ownership(() => desktop, _ => true, () => desktop);
        using (var unconfirmed = new NativeLookPointer(surface, ignored, () => visible))
            Require(!unconfirmed.Update() && !ignored.IsClipped, "a successful write must actually constrain the cursor");
        surface.ClearValue(FrameworkElement.CursorProperty);
        Console.WriteLine("PASS: SoulLink RDP free-look edge motion, clip recovery, resize, ownership, failed start and exit");
    }

    private static int HoldAcrossStatusPoll(Tile tile)
    {
        var frame = new DispatcherFrame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        var elapsed = Stopwatch.StartNew();
        Exception? failure = null;
        int polls = 0;
        _ = ObserveAsync();
        Dispatcher.PushFrame(frame);
        if (failure != null) throw failure;
        Require(elapsed.Elapsed >= TimeSpan.FromMilliseconds(340), "held through full observation window");
        return polls;

        async Task ObserveAsync()
        {
            await Task.Delay(200).ConfigureAwait(false);
            await dispatcher.InvokeAsync(() =>
            {
                try
                {
                    tile.Poll();
                    Require(tile.State == NativeManualCondition.Taken, "status poll keeps the valid grant");
                    polls++;
                }
                catch (Exception ex) { failure = ex; }
            });
            await Task.Delay(150).ConfigureAwait(false);
            await dispatcher.InvokeAsync(() => frame.Continue = false);
        }
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private sealed class Tile
    {
        private readonly FrameworkElement _picture;
        private readonly NativeManualInputController _gate;
        private readonly NativeManualScope _scope;
        private NativeManualPointerGesture _gesture;
        private Point _pointer = new(200, 135);
        internal bool PressIsHeld => _gesture.TakeoverPressHeld;
        internal NativeManualCondition State => _gate.Inspect(_scope);
        internal Func<bool> IsSelected = () => false;
        internal readonly Border Host;
        internal readonly FakeNative Native = new();
        internal int SelectionEvents, ClickEvents;

        internal Tile(FrameworkElement picture, uint share)
        {
            _picture = picture;
            _scope = new(Guid.NewGuid(), share, 1, share, 960, 540, 1, 1);
            _gate = new(_scope.Attempt);
            Host = new Border { Width = 400, Height = 300, Child = picture };
            _picture.PreviewMouseDown += (_, e) =>
            {
                if (!IsSelected() || !Map(out var pixel)) return;
                if (State == NativeManualCondition.Locked && e.ChangedButton == MouseButton.Left)
                {
                    _gesture.BeginTakeover(e, () =>
                    {
                        ClickEvents++;
                        Require(_gate.Unlock(_scope), "capture requests the selected exact grant");
                        _gesture.BeginPointerTracking(ScreenPointer(), true);
                    });
                    return;
                }
                e.Handled = _gate.Enqueue(_scope, new(NativeManualAction.ButtonDown, 1, X: pixel.X, Y: pixel.Y));
            };
            _picture.PreviewMouseUp += (_, e) =>
            {
                if (_gesture.ConsumeTakeoverRelease(e)) return;
                if (IsSelected() && Map(out var pixel))
                    e.Handled = _gate.Enqueue(_scope, new(NativeManualAction.ButtonUp, 1, X: pixel.X, Y: pixel.Y));
            };
            _picture.PreviewMouseMove += (sender, e) =>
            {
                if (IsSelected() && _gesture.ObserveMotion(ScreenPointer(), Map(out _))) Relock();
                if (_gesture.TakeoverPressHeld) e.Handled = true;
            };
        }

        internal void Poll() => Require(_gate.Pump(() => _scope, Native), "no fault from synthetic reader");

        internal void Relock()
        {
            _gesture.Relock();
            _gate.Relock();
            Poll();
        }

        internal bool Press() => RaiseButton(Mouse.PreviewMouseDownEvent);
        internal bool Release() => RaiseButton(Mouse.PreviewMouseUpEvent);

        internal void ReportLayoutLeaveWithoutMoving()
        {
            if (_gesture.ObserveMotion(ScreenPointer(), false)) Relock();
            Poll();
        }

        private System.Drawing.Point ScreenPointer() => new((int)_pointer.X, (int)_pointer.Y);

        internal void Move(Point at)
        {
            _pointer = at;
            _picture.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
        }

        private bool RaiseButton(RoutedEvent routed)
        {
            _pointer = new Point(200, 135);
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routed };
            _picture.RaiseEvent(e);
            return e.Handled;
        }

        private bool Map(out (ushort X, ushort Y) pixel) => NativeInputPixelMap.TryMap(_pointer.X, _pointer.Y,
            _picture.ActualWidth, _picture.ActualHeight, _scope.Width, _scope.Height,
            _picture is not Image image || image.Stretch == Stretch.Fill, out pixel);
    }

    private sealed class FakeNative : IExactNativeManualInput
    {
        internal readonly List<NativeManualAction> Actions = new();
        internal int MouseActions => Actions.Count(action => action is NativeManualAction.ButtonDown or NativeManualAction.ButtonUp);
        public bool SupportsVerifiedManualInput => true;
        public NativeManualScope? ReadManualScope(long presenterEpoch, ulong painted) => throw new NotSupportedException();
        public uint WriteManualInput(in NativeManualRequest input)
        {
            Actions.Add((NativeManualAction)input.Action);
            return 0;
        }
    }
}
