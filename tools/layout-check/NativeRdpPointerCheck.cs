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

    private static void CheckFreeLookPointer(FrameworkElement surface)
    {
        // 只替换屏幕裁剪调用，不接管测试机鼠标。WPF 的布局、DPI 和光标查询走实际事件。
        var content = surface is Image image ? VisualTreeHelper.GetContentBounds(image) : new Rect(surface.RenderSize);
        var visible = NativeRdpPictureGeometry.VisibleBounds(surface, surface, content);
        var expected = NativeRdpPictureGeometry.ScreenPixels(surface, visible);
        int calls = 0, releases = 0;
        Int32Rect last = default;
        Cursor Query()
        {
            var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = Mouse.QueryCursorEvent, Cursor = Cursors.None };
            surface.RaiseEvent(query);
            return query.Cursor;
        }
        surface.Cursor = Cursors.Cross;
        using var pointer = new NativeLookPointer(surface, (x,y,w,h) =>
        {
            calls++;
            last = new(x,y,w,h);
            return true;
        }, () => releases++);
        Require(pointer.Update(visible) && Query() == Cursors.Arrow, "free-look local pointer is visible");
        Require(last == expected && last.Width > 100 && last.Height > 100, "clip follows visible picture instead of 3x3");
        Require(pointer.Update(visible) && calls == 1, "unchanged viewport does not reapply clip");
        visible.Width /= 2;
        Require(pointer.Update(visible) && calls == 2 && last.Width < expected.Width, "resize refreshes bounds");
        Require(!pointer.Update(Rect.Empty), "no capture on hidden picture");
        pointer.Dispose();
        pointer.Dispose();
        Require(releases == 1 && Query() == Cursors.Cross, "exit restores prior cursor exactly once");
        using (var rejected = new NativeLookPointer(surface, (_,_,_,_) => false, () => releases++))
            Require(!rejected.Update(visible), "failed capture is not active");
        Require(releases == 1 && Query() == Cursors.Cross, "failed start does not release another clip");
        surface.ClearValue(FrameworkElement.CursorProperty);
        Console.WriteLine("PASS: SoulLink RDP free-look visible cursor, picture bounds, resize, failed start and exit");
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
