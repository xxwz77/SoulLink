using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace SoulLink.Services;

// Native surfaces have no legacy RdpConsole. Handle local shortcuts at the
// already-authorized picture, before forwarding their press to the peer.
internal sealed partial class NativeManualCaptureView
{
    internal NativeTabLiveView? Picture { get; set; }
    internal bool Looking => _lookQueue != null;
    private RawMouseInput? _motion;
    private NativeLookPointer? _lookPointer;
    private IDisposable? _lookWatch;
    private LookInputQueue? _lookQueue;
    private SessionInput? _lookInput;
    private Task? _priorCapture;
    private NativeManualScope _lookScope;
    private int _revision;
    private bool _startingLook;
    private long _lastMotion;
    private readonly HashSet<uint> _localKeys = [];
    private readonly HashSet<MouseButton> _localButtons = [];
    private readonly RdpEscapeGesture _esc = new();
    private int _escapeSerial;

    private bool Selected => !_closed && _window?.IsActive == true && GetForegroundWindow()==_windowHandle &&
        !NativeHotkey.HotkeysSuppressed && Picture?.IsSelectedPicture?.Invoke()==true;
    private bool Current(NativeManualScope original) => Selected && _surface.IsKeyboardFocused &&
        ForegroundScope() is {} scope && original.SameOwner(scope) && _gate.Inspect(scope)==NativeManualCondition.Taken;

    private bool RouteShortcut(string? button, uint key, NativeManualScope scope, uint? modifiers = null)
    {
        if (!Selected) return false;
        bool Match(string? value,string? fallback=null) =>
            HotkeySpec.ParseRdpHotkey(value,fallback) is {} spec && spec.ToModifiers() == (modifiers ?? LowLevelKeyboardHook.CurrentModifiers) &&
            (button!=null ? spec.MouseButton==button : !spec.IsMouse && spec.Key==key);
        var settings=App.Config.Settings;
        bool full=Match(settings.FullScreenHotkey,"F11");
        bool exit=!full && Picture?.IsFullScreen?.Invoke()==true && Match(settings.ExitFullScreenHotkey);
        bool look=!full && !exit && Match(settings.LockHotkey,"Ctrl+Alt+Q");
        if (!full && !exit && !look) return false;
        int version=_revision;
        _surface.Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>
        {
            if (version!=_revision || !Selected || ForegroundScope() is not {} active || !active.SameOwner(scope)) return;
            if (look)
            {
                if (Looking || _startingLook) StopLook();
                else if (Current(scope)) _=StartLookAsync(scope);
                else LogBus.Warn("自由视角","请先点击画面接管键鼠");
                return;
            }
            if (full || Picture?.IsFullScreen?.Invoke()==true)
            {
                StopLook();
                Picture?.ToggleScreen?.Invoke();
            }
        }));
        return true;
    }

    internal bool LocalKey(NativeManualScope scope,LowLevelKeyboardHook.ScanEvent key,NativeManualEvent evt,bool repeat,uint modifiers)
    {
        if (key.VirtualKey==0x1B && (!_esc.IsIdle || key.Down && !repeat && modifiers==0 &&
            (Looking || Picture?.IsFullScreen?.Invoke()==true)))
        {
            if (key.Down)
            {
                if (_esc.Down(true,Environment.TickCount64,out var started) && started)
                    _=HoldEscapeAsync(scope,++_escapeSerial);
            }
            else
            {
                ++_escapeSerial;
                _esc.Up(Environment.TickCount64,out var action);
                if (action==RdpEscapeAction.SendRemote && Current(scope))
                {
                    QueueKeyboard(scope,evt with {Action=NativeManualAction.KeyDown},false);
                    QueueKeyboard(scope,evt,false);
                }
                else if (action==RdpEscapeAction.ExitLocal) QueueExit(scope);
            }
            return true;
        }
        if (!key.Down) return _localKeys.Remove(key.VirtualKey);
        if (repeat) return _localKeys.Contains(key.VirtualKey);
        if (!RouteShortcut(null,key.VirtualKey,scope,modifiers)) return false;
        _localKeys.Add(key.VirtualKey);
        return true;
    }

    private async Task HoldEscapeAsync(NativeManualScope scope,int serial)
    {
        await Task.Delay(RdpEscapeGesture.HoldMilliseconds);
        if (serial==_escapeSerial && _esc.Hold()) QueueExit(scope);
    }

    private void QueueExit(NativeManualScope scope) =>
        _surface.Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>
        {
            if (!Current(scope)) return;
            StopLook();
            if (Picture?.IsFullScreen?.Invoke()==true) Picture.ToggleScreen?.Invoke();
        }));

    private bool HandleLocalButton(MouseButtonEventArgs e,bool down)
    {
        var b=e.ChangedButton;
        if (!down && _localButtons.Remove(b)) return e.Handled=true;
        if (down && ForegroundScope() is {} scope && MapMouse(e,scope,out _) &&
            RouteShortcut(b switch { MouseButton.XButton1=>"X1", MouseButton.XButton2=>"X2", _=>b.ToString() },0,scope))
        {
            _localButtons.Add(b);
            return e.Handled=true;
        }
        if (!Looking) return false;
        if (LookValid() && b is MouseButton.Left or MouseButton.Middle or MouseButton.Right)
        {
            // Use the same picture transform as desktop clicks, not accumulated
            // raw deltas. An out-of-picture release still has to reach the peer.
            bool mapped = MapMouse(e, _lookScope, out var pixel);
            if (mapped || !down)
                _lookQueue?.EnqueueButton(b.ToString().ToLowerInvariant(), down,
                    mapped ? new Relay.LookPointerTarget(pixel.X, pixel.Y, _lookScope.Width, _lookScope.Height) : null);
        }
        return e.Handled=true;
    }

    private async Task StartLookAsync(NativeManualScope scope)
    {
        int version=++_revision;
        _startingLook=true;
        try
        {
            if (Picture?.FindLookRelay(scope) is not { IsConnected:true } relay)
            {
                LogBus.Warn("自由视角","未找到当前本机会话的输入代理");
                return;
            }
            var input=new SessionInput(relay,ownsRelay:false);
            var result=await input.CheckUsableAsync();
            if (version!=_revision || !Current(scope) || !ReferenceEquals(relay,Picture?.FindLookRelay(scope))) return;
            if (!result.usable) { LogBus.Warn("自由视角",result.message); return; }
            if (_window==null || !PointerInside(scope) || CursorClip.IsClipped) return;
            var motion=RawMouseInput.TryCreate(_window);
            if (motion==null) return;
            _motion=motion;
            motion.Moved=OnRelativeMotion;
            _lookPointer = new(_surface, CursorClip.Clip, () => Picture?.ReadVisiblePictureBounds(_surface) ?? Rect.Empty);
            if (!motion.Start() || !_lookPointer.Update())
            {
                StopLook();
                LogBus.Warn("自由视角","无法启用相对位移或限制鼠标范围，保留桌面模式");
                return;
            }
            if (version!=_revision) return;
            if (!Current(scope)) { Relock(); return; }
            if (!NativeManualKeyboard.AcceptPointer(this, scope))
            {
                if (_startingLook && version == _revision) Relock();
                return;
            }
            var pointerOwner = _lookPointer;
            _lookWatch = NativeManualKeyboard.WatchPointer(pointerOwner);
            _lookScope=scope;
            _lookInput=input;
            double speed=App.Config.Settings.LookSensitivity;
            _lookQueue=new LookInputQueue(()=>input,()=>speed>0?speed:Models.AppSettings.DefaultLookSensitivity,
                previousCapture:_priorCapture);
            _lastMotion=Environment.TickCount64;
            ApplicationLog.Write("rdp-debug","SoulLink RDP 进入自由视角");
            Picture?.RefreshConnectionInfo();
        }
        catch (Exception ex)
        {
            if (version==_revision) StopLook();
            App.AppendErrorLog("NativeRdp.FreeLook",ex);
        }
        finally { if (version==_revision) _startingLook=false; }
    }

    private bool LookValid() => _lookInput?.Relay.IsConnected==true && _lookQueue?.Completion.IsCompleted==false &&
        Current(_lookScope) && Environment.TickCount64-Math.Max(_lastMotion,LastKeyboardInputAt)<45000 &&
        NativeManualKeyboard.AcceptPointer(this, _lookScope);

    private bool MaintainLook(bool refreshBounds)
    {
        if (!LookValid())
        {
            if (!Looking) return false;
            if (Current(_lookScope))
                StopLook(_lookInput?.Relay.IsConnected != true ? "相对输入通道断开" :
                    _lookQueue?.Completion.IsCompleted != false ? "相对输入已结束" : "空闲超时");
            else RelockForInput("前台焦点或画面接管已失效");
            return false;
        }
        if (_lookPointer is { } pointer && (refreshBounds ? pointer.Update() :
            GetCursorPos(out var position) && pointer.KeepInside(position))) return true;
        // 无法恢复系统裁剪时，不让失去保护的画面继续接收键鼠。
        RelockForInput("鼠标范围已失效");
        return false;
    }

    private void OnRelativeMotion(int dx,int dy)
    {
        if (!Looking || !MaintainLook(refreshBounds: false)) return;
        LastKeyboardInputAt=_lastMotion=Environment.TickCount64;
        _lookQueue?.EnqueueMove(dx,dy);
    }

    private void StopLook(string reason = "切换或释放接管")
    {
        if (Looking) ApplicationLog.Write("rdp-debug", $"SoulLink RDP 退出自由视角（{reason}）");
        ++_revision;
        _startingLook=false;
        if (Looking && GetCursorPos(out var position)) _pointerGesture.BeginPointerTracking(position, true);
        _lookWatch?.Dispose();
        _lookWatch = null;
        _lookPointer?.Dispose();
        _lookPointer=null;
        _motion?.Dispose();
        _motion=null;
        if (_lookQueue!=null)
        {
            _priorCapture=_lookQueue.Completion;
            _lookQueue.Dispose();
            _lookQueue=null;
        }
        _lookInput?.Dispose();
        _lookInput=null;
    }
}
