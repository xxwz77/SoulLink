using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SoulLink.Services;

internal interface INativeSelectedManualView
{
    NativeManualCondition InspectManualInput();
    void ClickTakeover();
}

// This adapter grants input only for this window's focused, visible picture.
// Its keyboard route uses the same connection gate and sends no local input.
internal sealed partial class NativeManualCaptureView : INativeSelectedManualView,IDisposable
{
    private readonly FrameworkElement _surface;
    private readonly NativeManualInputController _gate;
    private readonly Func<NativeManualScope?> _readScope;
    private Window? _window;
    private nint _windowHandle;
    private bool _closed;
    private NativeManualPointerGesture _pointerGesture;
    private int _foreground,_hasFocus,_ownerStopped,_remoteMaskBlocking;
    internal long LastKeyboardInputAt { get; private set; }

    internal NativeManualCaptureView(FrameworkElement surface,NativeManualInputController gate,Func<NativeManualScope?> readScope)
    {
        (_surface,_gate,_readScope)=(surface,gate,readScope);
        _surface.Focusable=true;
        _surface.Loaded+=Loaded;
        _surface.Unloaded+=Unloaded;
        _surface.IsVisibleChanged+=OnVisualChanged;
        _surface.IsEnabledChanged+=OnVisualChanged;
        _surface.GotKeyboardFocus+=OnFocus;
        _surface.LostKeyboardFocus+=OnLostFocus;
        _surface.PreviewMouseMove+=OnMove;
        _surface.PreviewMouseDown+=OnMouseDown;
        _surface.PreviewMouseUp+=OnMouseUp;
        _surface.PreviewMouseWheel+=OnWheel;
        Refresh();
    }

    // Safe worker-side gate. No Dispatcher invocation during native I/O.
    internal NativeManualScope? WorkerScope()
    {
        if(Volatile.Read(ref _hasFocus)==0)_gate.Relock();
        return ForegroundScope();
    }

    public NativeManualCondition InspectManualInput()
    {
        Refresh();
        return _gate.Inspect(ForegroundScope());
    }

    public void ClickTakeover()
    {
        _surface.Dispatcher.VerifyAccess();
        Refresh();
        var before=ForegroundScope();
        var status=_gate.Inspect(before);
        if(status is NativeManualCondition.Taken or NativeManualCondition.Unlocking)
        {Relock();return;}
        if(status!=NativeManualCondition.Locked || before is not {} scope ||
            Keyboard.Focus(_surface)!=_surface)return;
        Refresh();
        if(_surface.IsKeyboardFocused && ForegroundScope() is {} focused && focused.SameOwner(scope) &&
            NativeManualKeyboard.Start(this))
        {
            if(!_gate.Unlock(focused, NativeManualKeyboard.ReadToggleFlags()))
            {
                Relock();
                return;
            }
            NativeManualKeyboard.Activated(this);
            if(GetCursorPos(out var pointer)) _pointerGesture.BeginPointerTracking(pointer,PointerInside(focused));
        }
    }

    internal void Refresh()
    {
        _surface.Dispatcher.VerifyAccess();
        bool visible=!_closed && Volatile.Read(ref _ownerStopped)==0 && Volatile.Read(ref _remoteMaskBlocking)==0 &&
            _window is {IsActive:true,WindowState:not WindowState.Minimized} &&
            _surface.IsEnabled && _surface.IsVisible && _surface is not Image {Source:null} &&
            PresentationSource.FromVisual(_surface)!=null;
        Volatile.Write(ref _foreground,visible?1:0);
        bool focused=visible && _surface.IsKeyboardFocused;
        Volatile.Write(ref _hasFocus,focused?1:0);
        if(!focused)RelockForInput("窗口失焦或画面不可用");
        else if (Looking) MaintainLook(refreshBounds: true);
    }

    internal void StopFromOwner()
    {
        Interlocked.Exchange(ref _ownerStopped,1);
        Volatile.Write(ref _foreground,0);
        Volatile.Write(ref _hasFocus,0);
        _gate.Relock();
        void Release() => RelockForInput("连接已结束");
        if(_surface.Dispatcher.CheckAccess())Release();
        else if(!_surface.Dispatcher.HasShutdownStarted)
            _= _surface.Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(Release));
    }

    private NativeManualScope? ForegroundScope()=>Volatile.Read(ref _remoteMaskBlocking)==0 &&
        Volatile.Read(ref _foreground)!=0?_readScope():null;

    internal void SetRemoteMaskInputBlocked(bool blocked)
    {
        _surface.Dispatcher.VerifyAccess();
        if (Interlocked.Exchange(ref _remoteMaskBlocking, blocked ? 1 : 0) == (blocked ? 1 : 0)) return;
        if (blocked) RelockForInput("远端遮罩阻止输入");
        Refresh();
    }
    internal void RelockForInput(string reason)
    {
        if (Looking) StopLook(reason);
        Relock();
    }

    internal void Relock()
    {
        if (Looking || _startingLook) StopLook();
        ++_escapeSerial;
        _esc.Cancel();
        _esc.Up(Environment.TickCount64,out _);
        _localKeys.Clear();
        _pointerGesture.Relock();
        NativeManualKeyboard.End(this);
        _gate.Relock();
    }

    private void Loaded(object sender,RoutedEventArgs e)
    {
        UnbindWindow();
        _window=Window.GetWindow(_surface);
        if(_window!=null)
        {
            _windowHandle=new WindowInteropHelper(_window).Handle;
            _window.Activated+=OnWindowChanged;
            _window.Deactivated+=OnWindowChanged;
            _window.StateChanged+=OnWindowChanged;
            _window.LocationChanged+=OnWindowChanged;
            _window.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(OnWindowPointerMove), true);
            _window.MouseLeave+=OnWindowPointerMove;
        }
        Refresh();
    }
    private void Unloaded(object sender,RoutedEventArgs e)
    { UnbindWindow();Relock();Refresh(); }
    private void OnVisualChanged(object sender,DependencyPropertyChangedEventArgs e)
    { if(!_surface.IsVisible || !_surface.IsEnabled)Relock();Refresh(); }
    private void OnFocus(object sender,KeyboardFocusChangedEventArgs e)=>Refresh();
    private void OnLostFocus(object sender,KeyboardFocusChangedEventArgs e){RelockForInput("窗口失去键盘焦点");Refresh();}
    private bool PointerInside(NativeManualScope scope)
    {
        var point=Mouse.GetPosition(_surface);
        return _surface.IsMouseOver && NativeInputPixelMap.TryMap(point.X,point.Y,_surface.ActualWidth,
            _surface.ActualHeight,scope.Width,scope.Height,_surface is not Image image || image.Stretch==Stretch.Fill,out _);
    }

    private void OnWindowPointerMove(object sender,MouseEventArgs e)
    {
        if (Looking)
        {
            MaintainLook(refreshBounds: false);
            return;
        }
        if (_startingLook && _lookPointer != null) return;
        if(!_surface.IsKeyboardFocused || ForegroundScope() is not {} scope)return;
        if(_gate.Inspect(scope) is not (NativeManualCondition.Taken or NativeManualCondition.Unlocking))return;
        if(GetCursorPos(out var pointer) && _pointerGesture.ObserveMotion(pointer,PointerInside(scope)))Relock();
    }
    private void OnWindowChanged(object? sender,EventArgs e)
    { Refresh(); }

    // Called on the input thread. Never consult a WPF object or the transport here.
    internal bool HasKeyboardForeground()
    {
        var hwnd = Volatile.Read(ref _windowHandle);
        return Volatile.Read(ref _hasFocus) != 0 && Volatile.Read(ref _foreground) != 0 &&
            Volatile.Read(ref _remoteMaskBlocking) == 0 && Volatile.Read(ref _ownerStopped) == 0 &&
            !NativeHotkey.HotkeysSuppressed && hwnd != 0 && GetForegroundWindow() == hwnd;
    }

    internal NativeManualScope? ReadKeyboardScope()
    {
        if(_windowHandle==0 || GetForegroundWindow()!=_windowHandle || NativeHotkey.HotkeysSuppressed ||
            !_surface.IsKeyboardFocused || ForegroundScope() is not {} scope)
        {
            return null;
        }
        return _gate.Inspect(scope)==NativeManualCondition.Taken?scope:null;
    }

    internal bool QueueKeyboard(NativeManualScope scope,NativeManualEvent evt,bool repeat)
    {
        if(!_gate.Enqueue(scope,evt,repeat)) return false;
        LastKeyboardInputAt=Environment.TickCount64;
        return true;
    }

    private void OnMove(object sender,MouseEventArgs e)=>e.Handled|=Looking || _pointerGesture.TakeoverPressHeld || Pointer(e,NativeManualAction.Move);
    private void OnMouseDown(object sender,MouseButtonEventArgs e)
    {
        if (e.Handled || HandleLocalButton(e, true)) return;
        var state=_gate.Inspect(ForegroundScope());
        if(state==NativeManualCondition.Locked && e.ChangedButton==MouseButton.Left &&
            ForegroundScope() is {} scope && MapMouse(e,scope,out _))
        {
            // Keep the existing guard convention: consume both Down and Up
            // while requesting control, never turn the unlocking click into a remote click.
            _pointerGesture.BeginTakeover(e, ClickTakeover);
            return;
        }
        e.Handled|=Pointer(e,NativeManualAction.ButtonDown,Button(e.ChangedButton));
    }
    private void OnMouseUp(object sender,MouseButtonEventArgs e)
    {
        if(_pointerGesture.ConsumeTakeoverRelease(e) || HandleLocalButton(e, false))return;
        e.Handled|=Pointer(e,NativeManualAction.ButtonUp,Button(e.ChangedButton));
    }
    private void OnWheel(object sender,MouseWheelEventArgs e)
    {
        if (Looking) { if (LookValid()) _lookQueue?.EnqueueWheel(e.Delta); e.Handled=true; return; }
        if(e.Delta is >=-240 and <=240 && e.Delta!=0)e.Handled|=Pointer(e,NativeManualAction.Wheel,wheel:(short)e.Delta);
    }

    private bool Pointer(MouseEventArgs e,NativeManualAction action,ushort button=0,short wheel=0)
    {
        if(!_surface.IsKeyboardFocused || ForegroundScope() is not {} scope)return false;
        if(!MapMouse(e,scope,out var pixel))
        {
            if(action!=NativeManualAction.Move)Relock();
            return false;
        }
        if (_gate.Inspect(scope) != NativeManualCondition.Taken ||
            !NativeManualKeyboard.AcceptPointer(this, scope)) return false;
        return _gate.Enqueue(scope,new(action,button,0,pixel.X,pixel.Y,wheel));
    }
    private bool MapMouse(MouseEventArgs e,NativeManualScope scope,out (ushort X,ushort Y) pixel)
    {
        var p=e.GetPosition(_surface);
        return NativeInputPixelMap.TryMap(p.X,p.Y,_surface.ActualWidth,_surface.ActualHeight,
            scope.Width,scope.Height,_surface is not Image image || image.Stretch==Stretch.Fill,out pixel);
    }
    private static ushort Button(MouseButton b)=>b switch
    {
        MouseButton.Left => 1,
        MouseButton.Right => 2,
        MouseButton.Middle => 3,
        MouseButton.XButton1 => 4,
        MouseButton.XButton2 => 5,
        _ => 0
    };

    [DllImport("user32.dll",ExactSpelling=true)]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll",ExactSpelling=true)]
    private static extern bool GetCursorPos(out System.Drawing.Point point);

    private void UnbindWindow()
    {
        if(_window==null)return;
        _window.Activated-=OnWindowChanged;
        _window.Deactivated-=OnWindowChanged;
        _window.StateChanged-=OnWindowChanged;
        _window.LocationChanged-=OnWindowChanged;
        _window.RemoveHandler(Mouse.PreviewMouseMoveEvent,new MouseEventHandler(OnWindowPointerMove));
        _window.MouseLeave-=OnWindowPointerMove;
        _window=null;
        _windowHandle=0;
    }
    public void Dispose()
    {
        _surface.Dispatcher.VerifyAccess();
        if(_closed)return;
        _closed=true;Relock();UnbindWindow();
        Volatile.Write(ref _foreground,0);Volatile.Write(ref _hasFocus,0);
        _surface.Loaded-=Loaded;_surface.Unloaded-=Unloaded;
        _surface.IsVisibleChanged-=OnVisualChanged;_surface.IsEnabledChanged-=OnVisualChanged;
        _surface.GotKeyboardFocus-=OnFocus;_surface.LostKeyboardFocus-=OnLostFocus;
        _surface.PreviewMouseMove-=OnMove;_surface.PreviewMouseDown-=OnMouseDown;
        _surface.PreviewMouseUp-=OnMouseUp;_surface.PreviewMouseWheel-=OnWheel;
    }
}
