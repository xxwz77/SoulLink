using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private const uint EscapeKey = 0x1B;
    private readonly RdpEscapeGesture _escapeGesture = new();
    private LowLevelKeyboardHook? _rdpEscapeHook;
    private EscapePress? _escapePress;
    private CancellationTokenSource? _escapeHold;
    private volatile int _escapeContext;

    private sealed record EscapePress(RdpConsole Console, int Generation, int Context, int FocusContext,
        int CaptureId, bool FullScreen, bool Looking);

    private void InstallRdpEscapeHook()
    {
        if (_rdpEscapeHook?.IsHooked == true)
        {
            // Put this hook back at the front of the chain without losing the physical key-up.
            if (_rdpEscapeHook.Rearm()) return;
        }

        // Only the hook thread touches these two fields after installation.
        // null = idle, false = the original down was delivered to Windows.
        bool? owned = LowLevelKeyboardHook.IsPhysicalKeyDown((int)EscapeKey) ? false : null;
        EscapePress? origin = null;
        _rdpEscapeHook = new LowLevelKeyboardHook
        {
            HandlePhysicalKey = (key, down, modifiers) =>
            {
                if (key != EscapeKey) return false;
                if (down)
                {
                    if (owned.HasValue) return owned.Value;
                    owned = false;
                    var target = _hookTarget;
                    if (target == null || modifiers != 0 || LowLevelKeyboardHook.ReadPhysicalModifiers() != 0) return false;
                    bool looking = target.CanReceiveHook(requireCapture: true);
                    if (!looking && (!_isFullScreen || !ReferenceEquals(ReadHookTarget(), target))) return false;
                    origin = new(target, target.ConnectionGeneration, _escapeContext, target.HotkeyContext,
                        target.FreeLookCaptureId, _isFullScreen, looking);
                    owned = true;
                    PostEscapeEdge(origin, true);
                    return true;
                }
                bool handled = owned == true;
                owned = null;
                var completed = origin;
                origin = null;
                if (handled && completed != null) PostEscapeEdge(completed, false);
                return handled;
            }
        };
        _rdpEscapeHook.Install();
    }

    private void PostEscapeEdge(EscapePress press, bool down)
    {
        long now = Environment.TickCount64;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (press.Context != _escapeContext) return;
            bool current = Environment.TickCount64 - now <= InputSnapshot<RdpConsole>.ExpiryMs &&
                ReferenceEquals(GetRdpEscapeTarget(), press.Console) && press.Generation == press.Console.ConnectionGeneration &&
                press.FullScreen == _isFullScreen && press.Looking == press.Console.IsLooking &&
                (press.Looking ? press.CaptureId == press.Console.FreeLookCaptureId : press.FocusContext == press.Console.HotkeyContext);
            if (down)
            {
                if (!current || !_escapeGesture.Down(true, now, out var started) || !started) return;
                _escapePress = press;
                _escapeHold = new CancellationTokenSource();
                _ = FinishEscapeHoldAsync(press, _escapeHold.Token);
                return;
            }
            _escapeGesture.Up(now, out var action);
            bool same = ReferenceEquals(press, _escapePress);
            ClearEscapePress();
            if (current && same && action != RdpEscapeAction.None) ApplyEscapeAction(press, action);
        }));
    }

    private async Task FinishEscapeHoldAsync(EscapePress press, CancellationToken ct)
    {
        try
        {
            await Task.Delay(RdpEscapeGesture.HoldMilliseconds, ct).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_escapePress, press) || !_escapeGesture.Hold()) return;
                if (!press.Console.CanReceiveHook(requireCapture: press.Looking)) { ClearEscapePress(); return; }
                ClearEscapePress();
                ApplyEscapeAction(press, RdpEscapeAction.ExitLocal);
            }, DispatcherPriority.Input, ct);
        }
        catch (OperationCanceledException) { }
    }

    private void CancelRdpEscape()
    {
        _escapeContext++;
        _escapeGesture.Up(Environment.TickCount64, out _);
        ClearEscapePress();
    }

    private void ClearEscapePress()
    {
        _escapePress = null;
        var hold = _escapeHold;
        _escapeHold = null;
        hold?.Cancel();
        hold?.Dispose();
    }

    private RdpConsole? GetRdpEscapeTarget()
    {
        // Escape must still release the selected capture during a native child focus transition.
        if (IsLoaded && IsVisible && ViewPage.IsVisible && !NativeHotkey.HotkeysSuppressed &&
            _viewing?.Console is { OwnsForegroundFreeLook: true } captured)
            return captured;

        var console = GetRdpHotkeyTarget();
        return _isFullScreen ? console : null;
    }

    private void ApplyEscapeAction(EscapePress press, RdpEscapeAction action)
    {
        if (press.Context != _escapeContext ||
            !ReferenceEquals(GetRdpEscapeTarget(), press.Console) ||
            press.Generation != press.Console.ConnectionGeneration ||
            press.FullScreen != _isFullScreen || press.Looking != press.Console.IsLooking ||
            (press.Looking && press.CaptureId != press.Console.FreeLookCaptureId)) return;

        if (action == RdpEscapeAction.SendRemote)
        {
            if (press.Looking || press.FocusContext == press.Console.HotkeyContext)
                _ = SendRemoteEscapeAsync(press.Console);
            return;
        }

        if (press.Looking) press.Console.SetInputMode(ConsoleInputMode.Pointer);
        if (press.FullScreen && (press.Looking || press.FocusContext == press.Console.HotkeyContext))
            ExitFullScreen("EscapeHold");
    }

    private static async Task SendRemoteEscapeAsync(RdpConsole console)
    {
        if (!await console.TrySendRemoteEscapeAsync()) RdpConsole.Debug("远端 Esc 未发送：RDP 输入不可用");
    }
}
