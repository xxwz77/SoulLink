#if NATIVE_A3_RETAINED_GPU
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;

namespace SoulLink.Services;

internal sealed class NativeGpuTabViewport : Border, INativeSessionOwnerView
{
    private readonly DeviceWindow _deviceWindow;
    private readonly NativeRdpAspectFrame _frame;
    private readonly ScrollViewer _scroll;
    internal DevRdpRasterSize Raster { get; }
    private readonly Border _input = new() { Background = Brushes.Transparent };
    private NativeManualCaptureView? _interaction;
    private bool _keepAutoPicture=true;
    private long _remoteMaskCaptureDeadline;
    private bool _automaticRemotePause, _manualPauseMaskReady;
    private long _remotePauseEpoch;
    private long _backgroundIdleStamp;
    private sealed record OutputSnapshot(DevNativeOutputStatus Status);
    private OutputSnapshot? _output;
    private long _acceptedFrozenStamp;
    private sealed record PictureEvidence(long PolledStamp, long PresentedStamp, ulong PresentedSequence, ulong DecodedEpoch,
        bool NamedLoginObserved, bool Faulted);
    private PictureEvidence _picture = new(0, 0, 0, 0, false, false);
    private sealed record MaskFrameEvidence(long Stamp, long Deadline, long At);
    private MaskFrameEvidence? _maskEvidence;
    private volatile DevGraphicsMode _graphicsMode;
    private volatile bool _reducedApplied;
    private int _codecMask;

    internal NativeGpuTabViewport(DevRdpRasterSize size, string adapterName, Action stop, bool supportsReduced, bool supportsRepaint)
    {
        AdapterName = adapterName;
        SupportsReduced = supportsReduced;
        Focusable = false;
        Background = Brushes.Transparent;
        ClipToBounds = true;
        _deviceWindow = new(stop, supportsRepaint, () => _interaction?.Relock()) { IsHitTestVisible = false };
        var surface = new Grid { Background = Brushes.Black };
        surface.Children.Add(_deviceWindow);
        surface.Children.Add(_input);
        Raster = size;
        _frame = new() { Aspect=(double)size.Width/size.Height,Mode=NativeRdpFit.Complete,Child=surface,ClipToBounds=true };
        _scroll = new ScrollViewer
        {
            Content = _frame,
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Child = _scroll;
    }

    internal string AdapterName { get; }
    internal uint CodecMask => (uint)Volatile.Read(ref _codecMask);
    internal string ActiveCodecs => DescribeCodecs((int)CodecMask);
    internal static string DescribeCodecs(int mask)
    {
        string hardware = AvcName(mask & 7);
        if ((mask & 56) == 0) return hardware;
        string software = (mask & 8) != 0 ? "Progressive 软解" : (mask & 16) != 0 ? "ClearCodec 软解" : "未压缩";
        return (mask & 7) == 0 ? software : $"{hardware} + {software}";
    }
    private static string AvcName(int mask) => mask switch
    {
        1=>"AVC420",2=>"AVC444",3=>"AVC420、AVC444",4=>"AVC444v2",5=>"AVC420、AVC444v2",
        6=>"AVC444、AVC444v2",7=>"AVC420、AVC444、AVC444v2",_=>"等待编码确认"
    };
    internal void ObserveCodecs(uint mask)=>Volatile.Write(ref _codecMask,(int)(mask&63));
    private (NativeRdpFit Fit, DpiScale Dpi)? _appliedFit;
    internal void ApplyFit(NativeRdpFit fit)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        if (_appliedFit is { } old && old.Fit == fit && old.Dpi.Equals(dpi)) return;
        _appliedFit = (fit, dpi);
        _interaction?.Relock();
        bool original = fit.ScaleMode == NativeRdpFit.Original;
        var exact = NativeRdpFrameViewport.ExactDevicePixels(Raster.Width, Raster.Height, dpi);
        _frame.VerticalAlignment = original ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        _frame.Width = original ? exact.Width : double.NaN;
        _frame.Height = original ? exact.Height : double.NaN;
        _frame.Mode=fit.ScaleMode==NativeRdpFit.Cover?NativeRdpFit.Cover:
            !original && (fit.LockAspect || fit.ScaleMode is not (1 or 3))?NativeRdpFit.Complete:NativeRdpFit.Stretch;
        _scroll.HorizontalScrollBarVisibility = _scroll.VerticalScrollBarVisibility =
            original ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _scroll.HorizontalContentAlignment = original ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        _scroll.VerticalContentAlignment = original ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        _frame.InvalidateArrange();
    }
    internal Func<NativeTabLogoffCommand.Owner?>? ReadVerifiedSessionOwner { get; set; }
    NativeTabLogoffCommand.Owner? INativeSessionOwnerView.ReadSessionOwner() => ReadVerifiedSessionOwner?.Invoke();
    internal Task<nint> WindowReady => _deviceWindow.Ready;
    // Positive is the current visible interval. Hidden and shown transitions both
    // change the absolute stamp so a rapid mask toggle cannot preserve authorization.
    internal long PresentationStamp => _deviceWindow.PresentationStamp;
    internal long RetainedRepaintRequest => _deviceWindow.RetainedRepaintRequest;
    internal void RefreshWindowClip()=>_deviceWindow.SyncPositionAndClip();
    internal void SetLocalPresentationAvailable(bool available) => _deviceWindow.SetLocalPresentationAvailable(available);
    internal Rect VisibleContentBounds(FrameworkElement relativeTo)=>
        NativeRdpPictureGeometry.VisibleBounds(_input,relativeTo,new Rect(_input.RenderSize));
    internal DevGraphicsMode GraphicsMode => _graphicsMode;
    internal bool SupportsReduced { get; }
    internal bool ReducedApplied => _reducedApplied;
    internal DevNativeOutputStatus? RemoteOutput => Volatile.Read(ref _output)?.Status;
    internal bool AutomaticRemotePauseRequested => GraphicsMode == DevGraphicsMode.Auto && Volatile.Read(ref _remotePauseEpoch) > 0;
    internal long RemoteMaskCaptureDeadline => Volatile.Read(ref _remoteMaskCaptureDeadline);
    internal (long Stamp, bool Visible, long MaskDeadline) ReadPresentationDemand(long previousVisibleStamp)
    {
        long stamp = PresentationStamp;
        // A rapid hide/show still needs one poll to retire the previous input scope.
        bool visible = stamp > 0 && (previousVisibleStamp == 0 || previousVisibleStamp == stamp);
        // GPU mask evidence requires an actual visible Present. There is no off-screen readback.
        return (stamp, visible, visible ? RemoteMaskCaptureDeadline : 0);
    }
    internal long LastRemoteMaskFrameAt(long deadline) =>
        Volatile.Read(ref _maskEvidence) is { } evidence && evidence.Stamp == PresentationStamp &&
        evidence.Deadline == deadline ? evidence.At : 0;
    internal NativeGpuPictureHealth ReadPictureHealth()
    {
        var evidence = Volatile.Read(ref _picture);
        return new(PresentationStamp, evidence.PolledStamp, evidence.PresentedStamp, evidence.PresentedSequence, evidence.DecodedEpoch,
            evidence.NamedLoginObserved, evidence.Faulted);
    }
    private bool WantsFrozen => RemoteMaskCaptureDeadline <= Environment.TickCount64 &&
        (GraphicsMode is DevGraphicsMode.Hidden or DevGraphicsMode.RemotePause || GraphicsMode == DevGraphicsMode.Auto && !_keepAutoPicture);
    internal NativeTabFreezeState FreezeState
    {
        get
        {
            long stamp = PresentationStamp;
            long displayed = Volatile.Read(ref _picture).PresentedStamp;
            if (WantsFrozen)
                return stamp < 0 && Volatile.Read(ref _acceptedFrozenStamp) == stamp
                    ? NativeTabFreezeState.Retained : NativeTabFreezeState.Settling;
            return stamp > 0 && displayed != 0 && displayed != stamp ? NativeTabFreezeState.Resuming : NativeTabFreezeState.None;
        }
    }
    internal void SetGraphicsMode(DevGraphicsMode mode)
    {
        if (_graphicsMode != mode) SetBackgroundIdle(false);
        _graphicsMode = mode;
        _deviceWindow.SetRenderingFrozen(WantsFrozen);
        PublishRemotePauseIntent();
    }
    internal void SetAutoProtection(bool keepPicture, bool requestRemotePause)
    {
        if(_keepAutoPicture==keepPicture && _automaticRemotePause==requestRemotePause)return;
        _keepAutoPicture=keepPicture;
        _automaticRemotePause=requestRemotePause;
        _deviceWindow.SetRenderingFrozen(WantsFrozen);
        PublishRemotePauseIntent();
    }
    internal void SetRemoteMaskFrameCapture(long deadline)
    {
        if (deadline != RemoteMaskCaptureDeadline)
        {
            Volatile.Write(ref _remoteMaskCaptureDeadline, deadline);
            Volatile.Write(ref _maskEvidence, null);
        }
        _deviceWindow.SetRenderingFrozen(WantsFrozen);
        PublishRemotePauseIntent();
    }

    internal void SetManualPauseMaskReady(bool ready)
    {
        _manualPauseMaskReady=ready;
        PublishRemotePauseIntent();
    }

    private bool _captureInUse;

    internal bool MayPauseBackground => PresentationStamp < 0 &&
        GraphicsMode is DevGraphicsMode.Normal or DevGraphicsMode.Reduced &&
        !_captureInUse && RemoteMaskCaptureDeadline <= Environment.TickCount64 &&
        RemoteOutput is { } output && output.Capabilities.HasFlag(DevNativeOutputCapability.Suppress);

    // Only this hidden interval is eligible. A show/hide cycle must not
    // reuse an idle sample or the previous interval's display authorization.
    internal void SetBackgroundIdle(bool idle)
    {
        long stamp=PresentationStamp;
        long next=idle && stamp<0 && MayPauseBackground ? stamp : 0;
        if (Volatile.Read(ref _backgroundIdleStamp)==next) return;
        Volatile.Write(ref _backgroundIdleStamp,next);
        PublishRemotePauseIntent();
    }

    internal void SetCaptureInUse(bool active)
    {
        if (_captureInUse == active) return;
        _captureInUse = active;
        PublishRemotePauseIntent();
    }

    private void PublishRemotePauseIntent()
    {
        if (_captureInUse || RemoteMaskCaptureDeadline > Environment.TickCount64)
            Volatile.Write(ref _backgroundIdleStamp,0);
        bool requested=Volatile.Read(ref _backgroundIdleStamp)<0 ||
            !_captureInUse && WantsFrozen && (GraphicsMode==DevGraphicsMode.RemotePause && _manualPauseMaskReady ||
                GraphicsMode==DevGraphicsMode.Auto && _automaticRemotePause);
        long previous=Volatile.Read(ref _remotePauseEpoch);
        if ((previous>0)!=requested)
            Volatile.Write(ref _remotePauseEpoch,requested?Math.Abs(previous)+1:-(Math.Abs(previous)+1));
    }

    internal (long Intent,long Clip,bool AllowsAbsentBgi)? ReadRemotePauseIntent()
    {
        long intent=Volatile.Read(ref _remotePauseEpoch), stamp=PresentationStamp;
        // The retained connection's explicit pause outlives local HWND visibility and repaints.
        if (intent<=0 || stamp>=0 || Volatile.Read(ref _acceptedFrozenStamp)!=stamp) return null;
        var mode=GraphicsMode;
        if (mode is DevGraphicsMode.Normal or DevGraphicsMode.Reduced)
            return Volatile.Read(ref _backgroundIdleStamp)==stamp ? (intent,stamp,false) : null;
        return (intent,0L,mode==DevGraphicsMode.Auto);
    }

    internal void ObserveRemoteOutput(DevNativeOutputStatus output)
    {
        if (RemoteOutput != output) Volatile.Write(ref _output, new OutputSnapshot(output));
    }
    internal void ObserveReduced(bool applied) => _reducedApplied = applied;
    // These updates run on the single native owner. UI reads are immutable snapshots, paired by the drawable stamp.
    internal void ObservePicturePoll(long drawableStamp, bool namedLogin)
    {
        var prior = Volatile.Read(ref _picture);
        long observedStamp = drawableStamp > 0 && PresentationStamp == drawableStamp ? drawableStamp : prior.PolledStamp;
        if (observedStamp != prior.PolledStamp || namedLogin && !prior.NamedLoginObserved)
            Volatile.Write(ref _picture, prior with { PolledStamp = observedStamp, NamedLoginObserved = prior.NamedLoginObserved || namedLogin });
    }

    internal void ObservePictureFault()
    {
        var prior = Volatile.Read(ref _picture);
        Volatile.Write(ref _picture, prior with { Faulted = true });
    }
    internal bool ObserveFrozenPoll(long stamp)
    {
        if (stamp >= 0 || Volatile.Read(ref _acceptedFrozenStamp) == stamp) return false;
        Volatile.Write(ref _acceptedFrozenStamp, stamp);
        return true;
    }
    internal bool ObservePresentedPoll(long stamp, ulong sequence, ulong decodedEpoch)
    {
        if (stamp <= 0 || PresentationStamp != stamp || decodedEpoch == 0) return false;
        var prior = Volatile.Read(ref _picture);
        if (sequence <= prior.PresentedSequence) return false;
        Volatile.Write(ref _picture, prior with { PresentedStamp = stamp, PresentedSequence = sequence, DecodedEpoch = decodedEpoch });
        return prior.PresentedStamp != stamp;
    }

    internal void ObserveRemoteMaskFrame(long stamp, long deadline)
    {
        long now = Environment.TickCount64;
        if (stamp > 0 && PresentationStamp == stamp && deadline > now && RemoteMaskCaptureDeadline == deadline)
            Volatile.Write(ref _maskEvidence, new(stamp, deadline, now));
    }
    internal void EnableManualInput(NativeManualInputController controller, Func<NativeManualScope?> scope)
    {
        _interaction = new(_input, controller, scope);
        Tag = _interaction;
    }
    internal NativeManualScope? WorkerScope() => _interaction?.WorkerScope();
    internal void StopManualFromOwner() => _interaction?.StopFromOwner();
    internal void HideForDrain() => _deviceWindow.HideForDrain();

    // The native owner has released all references to the window before this runs.
    internal void ReleaseDeviceWindow()
    {
        _interaction?.Dispose();
        _interaction = null;
        Tag = null;
        _deviceWindow.ReleaseDeviceWindow();
    }

    private sealed class DeviceWindow : HwndHost
    {
        private const uint ChildStyle = 0x40000000 | 0x08000000 | 0x00000004; // WS_CHILD | WS_DISABLED | SS_BLACKRECT
        private const uint ClipChildren = 0x02000000, ClipSiblings = 0x04000000;
        private const uint MoveWithoutCopy = 0x0010 | 0x0004 | 0x0100; // No activate, z-order change or copied client pixels.
        private const uint WmPaint = 0x000f, WmEraseBackground = 0x0014;
        private readonly Action _stop;
        private readonly Action _relock;
        private readonly RenderSubclass? _renderSubclass;
        private readonly TaskCompletionSource<nint> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint _frame, _render, _parking, _retiringFrame;
        private bool _released, _retiring, _frozen, _localTargetAvailable = true;
        private bool? _clipped;
        private Rect? _layoutBounds;
        private WindowRect? _renderSize;
        private (WindowRect? Host,WindowRect? Render) _clipRegion;
        private long _presentationStamp;
        private long _paintRevision, _retainedRepaintRequest;

        internal DeviceWindow(Action stop, bool supportsRepaint, Action relock)
        {
            _stop = stop;
            _relock = relock;
            if (supportsRepaint) _renderSubclass = RenderPaint;
            Focusable = false;
            KeyboardNavigation.SetIsTabStop(this, false);
            IsEnabledChanged += (_, _) => UpdateClip();
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible) _layoutBounds = null;
                UpdateClip();
            };
        }

        internal Task<nint> Ready => _ready.Task;
        internal long PresentationStamp => Volatile.Read(ref _presentationStamp);
        internal long RetainedRepaintRequest => Volatile.Read(ref _retainedRepaintRequest);

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            _frame = CreateWindowEx(4, "STATIC", null, ChildStyle | ClipChildren | ClipSiblings, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
            if (_frame == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            // Never give the native owner the HwndHost-owned handle. The child can be
            // parked while a cancelled owner drains, even if WPF tears down its host.
            if (!_released && !_ready.Task.IsCompleted)
            {
                _parking = CreateWindowEx(0x08000080, "STATIC", null, 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
                if (_parking != 0)
                    _render = CreateWindowEx(4, "STATIC", null, ChildStyle | 0x10000000, 0, 0, 1, 1, _frame, 0, 0, 0);
                if (_render != 0 && (_renderSubclass == null || SetWindowSubclass(_render, _renderSubclass, 1, 0)) &&
                    UpdateClip()) _ready.TrySetResult(_render);
                else _ready.TrySetException(new Win32Exception(Marshal.GetLastWin32Error()));
            }
            return new(this, _frame);
        }

        protected override void OnWindowPositionChanged(Rect bounds)
        {
            if (_frame == 0 || _retiring) return;
            bool moved = false;
            // Both HWNDs are owned by this dispatcher. Commit the host position before
            // reading its client bounds or applying either region.
            if (_layoutBounds != bounds && SetWindowPos(_frame, 0, (int)bounds.X, (int)bounds.Y,
                (int)bounds.Width, (int)bounds.Height, MoveWithoutCopy))
            {
                _layoutBounds = bounds;
                moved = true;
            }
            if (_render != 0 && GetClientRect(_frame, out var size) && _renderSize != size &&
                SetWindowPos(_render, 0, 0, 0, size.Right, size.Bottom, MoveWithoutCopy))
            {
                _renderSize = size;
                moved = true;
            }
            UpdateClip();
            if (moved) RequestRetainedRepaint();
        }

        internal void SyncPositionAndClip()
        {
            if (_frame == 0 || _retiring) return;
            UpdateWindowPos();
            UpdateClip();
        }

        private nint RenderPaint(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            if (message == WmEraseBackground) return 1;
            if (message == WmPaint)
            {
                // The owner presents this child through DXGI. Don't give STATIC
                // a chance to paint a class brush over the redirection surface.
                if (GetUpdateRect(hwnd, 0, false)) RequestRetainedRepaint();
                ValidateRect(hwnd, 0);
                return 0;
            }
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        protected override nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x0084) // WM_NCHITTEST: allow WPF to receive the pointer over the disabled HWND.
            {
                handled = true;
                return -1; // HTTRANSPARENT
            }
            return base.WndProc(hwnd, message, wParam, lParam, ref handled);
        }

        internal bool UpdateClip()
        {
            if (_render == 0 || _frame == 0) return false;
            var next=CurrentClip();
            bool hidden=next.Render is {IsEmpty:true};
            if (_clipped==hidden && _clipRegion==next) return true;
            if (hidden)
            {
                SetPresentationAllowed(false);
                Volatile.Write(ref _retainedRepaintRequest, 0);
                if (hidden) ShowWindow(_frame, 0);
            }
            // DXGI presents to the nested render HWND. Clip both its surface and
            // the static host to avoid either one covering the surrounding WPF UI.
            if (!ApplyRegion(_render,next.Render) || !ApplyRegion(_frame,next.Host))
            {
                ShowWindow(_render,0);
                ShowWindow(_frame, 0);
                _stop();
                return false;
            }
            bool wasHidden = _clipped == true;
            _clipped=hidden;
            _clipRegion=next;
            if (!hidden)
            {
                if (wasHidden) ShowWindow(_frame, 4); // SW_SHOWNOACTIVATE
                SetPresentationAllowed(!_frozen);
                RequestRetainedRepaint();
            }
            return true;
        }

        private static bool ApplyRegion(nint window,WindowRect? bounds)
        {
            nint region=bounds is {} clip?CreateRectRgn(clip.Left,clip.Top,clip.Right,clip.Bottom):0;
            if(bounds.HasValue && region==0)return false;
            if(SetWindowRgn(window,region,true)!=0)return true;
            if(region!=0)DeleteObject(region);
            return false;
        }

        private (WindowRect? Host,WindowRect? Render) CurrentClip()
        {
            var empty=(default(WindowRect),default(WindowRect));
            if(_retiring || !_localTargetAvailable || !IsEnabled || !IsVisible || !GetWindowRect(_frame,out var host) ||
                !GetWindowRect(_render,out var child))return empty;
            var screen = NativeRdpPictureGeometry.VisibleScreenPixels(this);
            if (screen.IsEmpty) return empty;
            var visible = host.Intersect(child).Intersect(new(screen.X, screen.Y, screen.X + screen.Width, screen.Y + screen.Height));
            return (host.LocalRegion(visible),child.LocalRegion(visible));
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            SetPresentationAllowed(false);
            Volatile.Write(ref _retainedRepaintRequest, 0);
            _stop();
            _ready.TrySetCanceled();
            if (_frame == hwnd.Handle) _frame = 0;
            _clipped = null;
            _clipRegion=default;
            _layoutBounds = null;
            _renderSize = null;
            if (_render != 0 && !_released && _retiringFrame == 0)
            {
                ShowWindow(_render, 0);
                // Retain the hidden frame as well if parking fails. Drain releases both.
                if (SetParent(_render, _parking) == 0)
                {
                    ShowWindow(hwnd.Handle, 0);
                    _retiringFrame = hwnd.Handle;
                    return;
                }
            }
            DestroyWindow(hwnd.Handle);
        }

        internal void ReleaseDeviceWindow()
        {
            VerifyAccess();
            SetPresentationAllowed(false);
            _released = true;
            _ready.TrySetCanceled();
            if (_render != 0 && _renderSubclass != null) RemoveWindowSubclass(_render, _renderSubclass, 1);
            if (_render != 0) DestroyWindow(_render);
            if (_parking != 0) DestroyWindow(_parking);
            _render = _parking = 0;
            Dispose();
            // Dispose may have run earlier during WPF teardown while the owner was live.
            if (_frame != 0) DestroyWindow(_frame);
            if (_retiringFrame != 0) DestroyWindow(_retiringFrame);
            _frame = _retiringFrame = 0;
        }

        internal void HideForDrain()
        {
            VerifyAccess();
            _retiring = true;
            UpdateClip();
        }

        internal void SetRenderingFrozen(bool frozen)
        {
            VerifyAccess();
            if (_frozen == frozen) return;
            _frozen = frozen;
            SetPresentationAllowed(!frozen && _clipped==false && !_retiring && _frame!=0 && _render!=0);
            RequestRetainedRepaint();
        }

        internal void SetLocalPresentationAvailable(bool available)
        {
            VerifyAccess();
            if (_localTargetAvailable == available) return;
            _localTargetAvailable = available;
            UpdateClip();
        }

        private void RequestRetainedRepaint()
        {
            if (_clipped == false && !_retiring && _render != 0 && _renderSubclass != null)
                Volatile.Write(ref _retainedRepaintRequest, ++_paintRevision);
        }

        private void SetPresentationAllowed(bool allowed)
        {
            long old = PresentationStamp;
            if ((old > 0) == allowed) return;
            long next = Math.Abs(old) + 1;
            Volatile.Write(ref _presentationStamp, allowed ? next : -next);
            // Scrolling out or a fully covering window can leave WPF focus unchanged.
            if (!allowed) _relock();
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct WindowRect(int Left,int Top,int Right,int Bottom)
        {
            internal bool IsEmpty=>Right<=Left || Bottom<=Top;
            internal WindowRect Intersect(WindowRect other)=>new(Math.Max(Left,other.Left),Math.Max(Top,other.Top),
                Math.Min(Right,other.Right),Math.Min(Bottom,other.Bottom));
            internal WindowRect? LocalRegion(WindowRect screen)
            {
                var clipped=Intersect(screen);
                if(clipped.IsEmpty)return default(WindowRect);
                return clipped==this?null:new(clipped.Left-Left,clipped.Top-Top,clipped.Right-Left,clipped.Bottom-Top);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowEx(uint extended, string windowClass, string? text, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hwnd);
        [DllImport("user32.dll")]
        private static extern nint SetParent(nint hwnd, nint parent);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hwnd, int command);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(nint hwnd, out WindowRect rect);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hwnd,out WindowRect rect);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
        [DllImport("user32.dll")]
        private static extern bool GetUpdateRect(nint hwnd, nint update, bool erase);
        [DllImport("user32.dll")]
        private static extern bool ValidateRect(nint hwnd, nint update);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint RenderSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(nint hwnd, RenderSubclass callback, nuint id, nuint data);
        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(nint hwnd, RenderSubclass callback, nuint id);
        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
        [DllImport("gdi32.dll")]
        private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint region);
    }
}
#endif
