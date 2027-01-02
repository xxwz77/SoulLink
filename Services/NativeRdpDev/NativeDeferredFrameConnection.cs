using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Rdp.ViewerProof;

namespace SoulLink.Services;

// Owns only its verified RDP stream, paint and optional manual input. It cannot
// route input to another account or serve as an agent/scheduler delivery path.
internal sealed class NativeDeferredFrameConnection : INativeRdpConnection
{
    private readonly ContentControl _mount;
    private readonly NativeRdpFrameViewport _viewport;
    private readonly WpfFramePresenter _presenter;
    private readonly NativeTabPresentation _presentation;
    private readonly ViewScope _view;
    private IDisposable? _fit;
    private readonly Window? _owner;
    private readonly IDevEnduranceSession _native;
    private readonly IExactNativeManualInput? _manual;
    private readonly NativeManualInputController? _controller;
    private readonly NativeTabInputTiming? _timing;
    private readonly NativeTabVisualInputTiming? _visualTiming;
    private readonly Action? _wakeReader;
    private readonly NativeTabConnectTiming? _connectTiming;
    private readonly IExactWindowsSessionHint? _remoteHint;
    private readonly RdpSessionOperation.Session? _expectedWindowsLogin;
    private NativeTabLogoffCommand.Owner? _windowsOwner;
    private RdpSessionOperation.Session? _windowsReconnectLogin;
    private NativeBgiRemoteIdle? _remoteIdle;
    private long _nextWindowsCheck;
    private readonly NativeManualCaptureView? _interaction;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly Task _running;
    private readonly NativeCpuTransportHealth _health;
    private readonly Func<ValueTask>? _retireWorker;
    private readonly TaskCompletionSource<NativeTabDisconnect> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NativeTabCopySample? _copySample;
    private readonly bool _leasePresentation,_readOnlyGfx;
    private int _disposed,_manualBlockedForVisual,_sameStreamInputConfirmed;
    public NativePeerProof Binding {get;}
    public DevRdpRasterSize? NegotiatedSize {get;}
    public Task<NativeTabDisconnect> Disconnected=>_ended.Task;
    public RdpSessionOperation.Session? WindowsReconnectLogin=>Volatile.Read(ref _windowsReconnectLogin);
    public RdpSessionOperation.Session? CurrentWindowsLogin=>Volatile.Read(ref _windowsOwner)?.Windows;
    public void ConfirmSameStreamInput()
    {
        Volatile.Write(ref _sameStreamInputConfirmed,1);
        if (!_mount.Dispatcher.HasShutdownStarted)
            _ = _mount.Dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed)==0 && ReferenceEquals(_mount.Content,_viewport)) SyncViewportDemand();
            },DispatcherPriority.Background);
    }

    private bool CanUseConfirmedWindowsLogin() => _expectedWindowsLogin == null ||
        Volatile.Read(ref _sameStreamInputConfirmed) != 0 && CurrentWindowsLogin is { } actual &&
        RdpReconnectSession.SameLogin(actual,_expectedWindowsLogin);

    internal NativeDeferredFrameConnection(ContentControl mount,NativePeerProof proof,DevRdpRasterSize raster,
        IDevEnduranceSession native,EnduranceFrame first,NativeTabConnectTiming? connectTiming=null,bool readOnlyGfx=false,
        bool cpuGfx=false,TimeSpan pollTimeout=default,TimeSpan paintWarning=default,Func<ValueTask>? retireWorker=null,
        RdpSessionOperation.Session? expectedWindowsLogin=null,TimeSpan manualPollTimeout=default,Action<bool>? clipboardAccess=null)
    {
        mount.Dispatcher.VerifyAccess();
        if(!first.IsBounded || first.Width!=raster.Width || first.Height!=raster.Height || first.Attempt!=native.Attempt)
            throw new InvalidOperationException("Incomplete owned first frame");
        (_mount,Binding,NegotiatedSize,_native)=(mount,proof,raster,native);
        _expectedWindowsLogin=expectedWindowsLogin;
        _retireWorker=retireWorker;
        _health=new(Environment.TickCount64,pollTimeout,paintWarning);
        _timing=NativeTabInputTiming.Create(proof.TransportId);
        _wakeReader=(native as IDevInputWakeHint)?.WakeOnInput;
        bool exactA3=BoundDevA3.IsInstalledAcceptanceHost && proof.Approval.Target.Profile=="A3";
        if(exactA3)
        {
            _visualTiming=NativeTabVisualInputTiming.Create(proof.TransportId);
        }
        if (!readOnlyGfx || exactA3)
        {
            _copySample=NativeTabCopySample.Create(proof.TransportId,raster.Width,raster.Height);
            _copySample?.FirstNativePacket(first.SourceOffset);
        }
        _readOnlyGfx=readOnlyGfx;
        // Reuse the bounded decoder lease for CPU bitmaps. The presenter falls back to
        // staging on a rejected layout or a failed WPF blit without losing the front image.
        _leasePresentation=readOnlyGfx || Environment.GetEnvironmentVariable("SOULLINK_RDP_LEASE_PRESENT")!="0";
        _connectTiming=connectTiming;
        var image=new Image();
        int retainedGfxPaints=0;
        _viewport=new(image,readOnlyGfx){IsCpuGfx=cpuGfx};
        _presenter=new(image,(bitmap,rect,bytes,stride)=>WriteBitmap(bitmap,rect,bytes,stride,0),
            connectTiming,ObserveCommitted,WriteBitmap,
            _copySample==null?null:_copySample.StageFallback,_copySample==null?null:_copySample.QueueReplacement,
            _copySample==null?null:_copySample.CheckPixels){WriteMappedPixels=WriteMappedBitmap};
        void ObserveCommitted(long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels)
        {
            _health.Painted(Environment.TickCount64,revision);
            if(cpuGfx && native is DevSustainSession session)_viewport.CodecMask=session.CodecMask;
            _visualTiming?.Committed(revision,width,height,stride,pixels);
            _viewport.RemoteMaskFrame.ObserveCommitted(width,height,stride,pixels);
        }
        void WriteBitmap(System.Windows.Media.Imaging.WriteableBitmap bitmap,Int32Rect rect,byte[] bytes,int stride,int offset)
        {
            try
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                bitmap.WritePixels(rect,bytes,stride,offset);
                _health.Blit(System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks / 10);
                OnWritten();
            }
            finally { _presentation!.ObserveBlitAttempt(); }
        }
        void WriteMappedBitmap(System.Windows.Media.Imaging.WriteableBitmap bitmap,Int32Rect rect,nint pixels,int count,int stride)
        {
            try
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                bitmap.WritePixels(rect,pixels,count,stride,0,0);
                _health.Blit(System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks / 10);
                OnWritten();
            }
            finally { _presentation!.ObserveBlitAttempt(); }
        }
        void OnWritten()
        {
            _copySample?.WpfWrite();
            if((readOnlyGfx || cpuGfx) && retainedGfxPaints<2)
                ApplicationLog.Write("rdp-native-startup",
                    $"gfx_retained attempt={native.Attempt.Id:N} stage=wpf-painted count={++retainedGfxPaints}");
        }
        if(native is IExactWindowsSessionHint windows)
        {
            _remoteHint=windows;
            _viewport.ReadNativeLogoff=()=>!_lifetime.IsCancellationRequested &&
                Volatile.Read(ref _windowsOwner) is {} owner && windows.ReadWindowsSessionHint()==owner.Wire?owner:null;
        }
        _view=_presenter.BindPresentation(this,1);
        _viewport.CommitInitialFrame=()=>
        {
            if (CanUseConfirmedWindowsLogin()) _presenter.CommitHiddenFirstFrame(_view);
        };
        if(!readOnlyGfx && native is IExactNativeManualInput {SupportsVerifiedManualInput:true} manual &&
            first.Attempt.Id==proof.TransportId)
        {
            _manual=manual;
            _controller=new(first.Attempt.Id,timing:_timing,visualTiming:_visualTiming,wakeReader:_wakeReader,
                manualPollTimeout:manualPollTimeout) { ClipboardAccess = clipboardAccess };
            _interaction=new(image,_controller,()=>
                CanUseConfirmedWindowsLogin() && Volatile.Read(ref _manualBlockedForVisual)==0 &&
                _presenter.ReadManualPresented(_view) is {} mark
                    ? manual.ReadManualScope(mark.Serial,(ulong)mark.Painted) : null);
            _viewport.Tag=_interaction;
        }
        _presentation=new(mount,plan=>
        {
            bool confirmed=CanUseConfirmedWindowsLogin();
            _health.SetDrawing(confirmed && plan.Draw);
            Volatile.Write(ref _manualBlockedForVisual,confirmed && plan.Manual?0:1);
            if(!confirmed || !plan.Manual)_interaction?.Relock();
            _presenter.SetForegroundFrozen(_view,plan.Freeze);
            _presenter.SetPresentationVisible(_view,confirmed && (plan.Draw || plan.CaptureMask));
            // GFX buffers already represent completed frames. BitmapSweep only applies to rectangle updates.
            _presenter.SetBitmapCoalescing(_view,plan.CoalesceBitmaps && !readOnlyGfx && !cpuGfx);
            image.Visibility=confirmed && (plan.Draw || !plan.ConcealUnconfirmedMask && plan.Freeze && _presenter.VisibleRevision(_view)>0)
                ?Visibility.Visible:Visibility.Hidden;
            image.IsHitTestVisible=confirmed && plan.Manual && !readOnlyGfx;
        },()=>_presenter.VisibleRevision(_view)??0,()=>_presenter.NativeCommits,()=>_presenter.HasPendingPaint(_view));
        if (expectedWindowsLogin != null) _mount.Visibility=Visibility.Collapsed;
        _mount.Content=_viewport;
        _owner = Window.GetWindow(_mount);
        if (_owner != null) _owner.StateChanged += OwnerStateChanged;
        _mount.IsVisibleChanged+=VisibleChanged;
        Fit(raster);
        SyncViewportDemand();
        Post(first);
        _running=Task.Run(RunAsync);
    }

    // The lifecycle already wakes once per second off the Dispatcher. Never call
    // a presenter, take the native operation lock or send a second poll here.
    public void CheckTransportHealth()
    {
        if (_ended.Task.IsCompleted || _lifetime.IsCancellationRequested) return;
        var original = WindowsReconnectLogin;
        bool disconnected = false;
        if (original != null && !WtsSessionQuery.IsActive(original.Id))
        {
            try
            {
                // WTSConnected, a failed query and a recycled ID are not proof of disconnection.
                disconnected = RdpSessionOperation.Inspect(original.Id, requireActualDisconnectedState:true) is { State:"Disc" } same
                    && RdpReconnectSession.SameLogin(same, original);
            }
            catch (SystemException) { /* Unknown session state leaves the current connection alone. */ }
        }
        long now = Environment.TickCount64;
        var notice = _health.Check(now, disconnected);
        if (notice == NativeCpuTransportHealth.Notice.None || _ended.Task.IsCompleted) return;
        WriteHealth(notice.ToString(), now);
        if (notice == NativeCpuTransportHealth.Notice.PaintDelayed)
        {
            // Only a previously failed local write is retried. A pending render or
            // slow desktop remains on its current transport without another dial.
            _presenter.RetryLocalPaintOnce(_view);
        }
        if (notice is NativeCpuTransportHealth.Notice.SessionDisconnected or NativeCpuTransportHealth.Notice.PollStalled &&
            _ended.TrySetResult(NativeTabDisconnect.TransportLost))
        {
            Volatile.Write(ref _manualBlockedForVisual,1);
            _lifetime.Cancel();
            _wakeReader?.Invoke();
        }
    }

    private void WriteHealth(string reason,long now) =>
        ApplicationLog.Write("rdp-native-startup",
            $"attempt={_native.Attempt.Id:N} stage=cpu-health reason={reason} session={WindowsReconnectLogin?.Id ?? 0} renderer={(_readOnlyGfx || _viewport.IsCpuGfx ? "gfx" : "bitmap")} {_health.Describe(now)}");

    private void VisibleChanged(object sender, DependencyPropertyChangedEventArgs changed) => SyncViewportDemand();

    private void OwnerStateChanged(object? sender, EventArgs args)
    {
        if (_owner != null) NativeRdpWindowVisibility.Invalidate(_owner);
        SyncViewportDemand();
    }

    private void SyncViewportDemand()
    {
        bool visible = CanUseConfirmedWindowsLogin() && _mount.IsVisible &&
            _owner is { IsVisible: true, WindowState: not WindowState.Minimized };
        _presentation.SetViewportVisible(visible && NativeRdpWindowVisibility.CanPresent(_mount));
        if (!visible)
        {
            _fit?.Dispose();
            _fit = null;
        }
        else if (_fit == null && NegotiatedSize is { } raster)
        {
            _fit = TickHub.RegisterVisualFrames(4, _ =>
            {
                if (NativeRdpWindowVisibility.CanPresent(_mount)) Fit(raster);
            });
            Fit(raster);
        }
    }

    private void Fit(DevRdpRasterSize valid)
    {
        _presentation.SettleForegroundFreeze();
        var binding=NativeRdpViewportBinding.FromVisual(_viewport);
        if(_viewport.Apply(binding?.Preferences()??default,valid.Width,valid.Height))_interaction?.Relock();
        binding?.ReportRaster(valid.Width,valid.Height);
        _interaction?.Refresh();
    }

    private bool Post(EnduranceFrame frame)
    {
        if(frame.Attempt!=_native.Attempt || NegotiatedSize is not {} raster ||
            frame.Width!=raster.Width || frame.Height!=raster.Height ||
            !frame.IsBounded)return false;
        _health.BeginPost(frame.Revision, System.Diagnostics.Stopwatch.GetTimestamp());
        var pixels=frame.Packet[frame.SourceOffset..];
        _visualTiming?.Received(frame.Revision,frame.Width,frame.Height,frame.Width*4,pixels);
        bool staged;
        if(_leasePresentation && _presenter.PostLeased(_view,frame))
        {
            _copySample?.LeaseQueued();
            staged=true;
        }
        else
        {
            staged=_presenter.PostCompleted(_view,frame.Revision,frame.Width,frame.Height,frame.Width*4,pixels);
            if(staged)_copySample?.StageWrite();
        }
        if(staged)_health.Posted(Environment.TickCount64,frame.Revision);
        return staged;
    }

    private async Task RunAsync()
    {
        var result=NativeTabDisconnect.Unknown;
        try { result=await Pump().ConfigureAwait(false); }
        finally
        {
            Volatile.Write(ref _manualBlockedForVisual,1);
            Volatile.Write(ref _windowsOwner,null);
            _remoteIdle?.Dispose();
            _ended.TrySetResult(result);
            WriteHealth("receive-ended", Environment.TickCount64);
            _presentation.Dispose();
            _presenter.EndPresentation(_view);
            _interaction?.StopFromOwner();
            if(_manual!=null && _controller!=null)_controller.Pump(static()=>null,_manual);
            _timing?.Flush();
            _connectTiming?.Finish();
        }
    }

    private async Task<NativeTabDisconnect> Pump()
    {
        Func<NativeManualScope?>? readManualScope = _interaction is { } interaction
            ? () => CanUseConfirmedWindowsLogin()?interaction.WorkerScope():null : null;
        string? reportedOutput=null;
        bool sampleOutput=_remoteHint!=null && InputTrace.Enabled &&
            Environment.GetEnvironmentVariable("SOULLINK_RDP_OUTPUT_SAMPLE")=="1";
        long lastOutputSample=0;
        long acceptedSamplePdus=0;
        long publishedSampleFrames=0;
        try
        {
            while(!_lifetime.IsCancellationRequested)
            {
                RefreshWindowsOwner();
                if(_manual!=null && _controller!=null && readManualScope!=null &&
                    !_controller.Pump(readManualScope,_manual))
                    return NativeTabDisconnect.Ended;
                var plan=_presentation.PlanPoll();
                if(_controller!=null)
                    plan=plan with {PollWaitMs=_controller.PollWaitMs(Volatile.Read(ref _manualBlockedForVisual)==0)};
                if(_copySample!=null)plan=plan with {Accounting=_copySample.Native};
                bool requestedRemotePause=plan.RequestsRemotePause;
                if(_remoteIdle!=null)
                {
                    var hint=plan.RequestsRemotePause?_remoteHint?.ReadWindowsSessionHint():null;
                    plan=plan with {IdleProof=_remoteIdle.Observe(plan,hint,_lifetime.Token)};
                }
                var next=await (_timing==null?_native.ReadNextAsync(plan,_lifetime.Token):
                    _timing.ReadFrameAsync(_native,plan,_lifetime.Token)).ConfigureAwait(false);
                using var frame=next.Frame;
                if(next.Attempt!=_native.Attempt)return NativeTabDisconnect.Unknown;
                _remoteIdle?.ObserveOutput(next.Output?.State);
                _health.Poll(Environment.TickCount64,next.AcceptedPdus,
                    _native is DevSustainSession session ? session.DecodedSequence : frame?.Revision ?? 0);
                if(InputTrace.Enabled && (requestedRemotePause || reportedOutput!=null))
                {
                    string stage=requestedRemotePause
                        ?plan.IdleProof.HasValue?"idle-proof":"local-only"
                        :"normal";
                    var output=next.Output;
                    string sample=$"request={stage} state={output?.State.ToString()??"Unavailable"}";
                    if(!string.Equals(reportedOutput,sample,StringComparison.Ordinal))
                        InputTrace.Write("NATIVE_RDP_OUTPUT",$"attempt={_native.Attempt.Id:N} {sample} caps={output?.Capabilities} commands={output?.Commands} bitmap_pdus={output?.BitmapUpdates}");
                    reportedOutput=requestedRemotePause || output?.MayBeSuppressing==true?sample:null;
                }
                if(sampleOutput)
                {
                    // The native poll exposes the cumulative count when it
                    // changes and zero on polls with no newly accepted PDU.
                    acceptedSamplePdus=Math.Max(acceptedSamplePdus,next.AcceptedPdus);
                    if(frame!=null)publishedSampleFrames++;
                    long tick=TimeProvider.System.GetTimestamp();
                    if(lastOutputSample==0 || TimeProvider.System.GetElapsedTime(lastOutputSample,tick)>=TimeSpan.FromSeconds(1))
                    {
                        lastOutputSample=tick;
                        var output=next.Output;
                        var paint=_presenter.ReadPaintCounts();
                        InputTrace.Write("NATIVE_RDP_OUTPUT_SAMPLE",FormattableString.Invariant(
                            $"attempt={_native.Attempt.Id:N} tick={tick} tick_hz={TimeProvider.System.TimestampFrequency} visible={plan.Visible} remote={requestedRemotePause} state={output?.State} commands={output?.Commands} bitmap_pdus={output?.BitmapUpdates} accepted_pdus={acceptedSamplePdus} published_frames={publishedSampleFrames} wpf_commits={paint.Commits} bitmap_held={paint.Held} prior_promotions={paint.Promoted} quiet_flushes={paint.Quiet}"));
                    }
                }
                if(next.Kind==EndurancePollKind.Ended)
                {
                    ApplicationLog.Write("rdp-native-startup",
                        $"画面接收结束 · {(_readOnlyGfx || _viewport.IsCpuGfx ? "CPU GFX" : "CPU 位图")}，{(plan.Visible ? "显示中" : "未渲染")}。"
                        + $"attempt={_native.Attempt.Id:N} stage=poll-ended native=0x{next.Stop:X} pdus={next.AcceptedPdus}");
                    if (_lifetime.IsCancellationRequested) return NativeTabDisconnect.Ended;
                    if (next.GraphicsFailure) return NativeTabDisconnect.GraphicsUnavailable;
                    if (next.Unsupported) return NativeTabDisconnect.Unsupported;
                    return next.Stop is 6
#if NATIVE_RDP_CONNECTION_WORKER
                        or NativeRdpWorkerBitmap.WorkerPollFailed
#endif
                        ? NativeTabDisconnect.TransportLost : NativeTabDisconnect.Ended;
                }
                if (_presentation.Accept(next, Post) && !_mount.Dispatcher.HasShutdownStarted)
                    _ = _mount.Dispatcher.InvokeAsync(_presentation.SettleForegroundFreeze, DispatcherPriority.Background);
                _copySample?.ReportIfDue();
                _timing?.FlushIfDue();
                _visualTiming?.Publish();
            }
            return NativeTabDisconnect.Ended;
        }
        catch(OperationCanceledException){return NativeTabDisconnect.Ended;}
        catch(Exception error)
        {
            ApplicationLog.Write("rdp-native-startup",
                $"画面接收发生异常，已停止当前接收任务。attempt={_native.Attempt.Id:N} error={error.GetType().Name} code=0x{error.HResult:X8}");
            return NativeTabDisconnect.Unknown;
        }
    }

    private void RefreshWindowsOwner()
    {
        var hint=_remoteHint?.ReadWindowsSessionHint();
        var owner=Volatile.Read(ref _windowsOwner);
        if(owner!=null && owner.Wire==hint)return;
        if(owner!=null)
        {
            Volatile.Write(ref _windowsOwner,null);
            _remoteIdle?.Dispose();
            _remoteIdle=null;
            _presentation.SetVerifiedRemoteOwner(false);
        }
        if(hint is not {} exact || Environment.TickCount64<_nextWindowsCheck)return;
        _nextWindowsCheck=Environment.TickCount64+1000;
        try
        {
            owner=NativeTabLogoffCommand.Prepare(Binding,exact,SessionService.CurrentSessionId,
                WtsSessionQuery.WTSGetActiveConsoleSessionId(),RdpSessionOperation.ResolveOwner,
                static id=>RdpSessionOperation.Inspect(id,requireActualDisconnectedState:true));
        }
        catch(SystemException){return;}
        if(owner==null)return;
        _remoteIdle=new(owner,_native.Attempt);
        // Keep the first verified login for comparison after the stream ends.
        Interlocked.CompareExchange(ref _windowsReconnectLogin,owner.Windows,null);
        Volatile.Write(ref _windowsOwner,owner);
        // RemoteAllowed also checks the connected decoder's negotiated capabilities.
        // Legacy software GFX reports none and therefore stays local-only.
        _presentation.SetVerifiedRemoteOwner(true);
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;
        // Revoke input synchronously. The receiver releases the capture once on exit;
        // posting to a congested dispatcher must never precede transport cancellation.
        Volatile.Write(ref _manualBlockedForVisual,1);
        _lifetime.Cancel();
        _wakeReader?.Invoke();
        try
        {
            if (_retireWorker != null && !_running.IsCompleted)
            {
                // Allow an in-flight poll and manual relock to finish first. A stuck parent
                // must not keep the child alive indefinitely. Never free a lease in use.
                var completed = await Task.WhenAny(_running,Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                if (completed != _running)
                {
                    WriteHealth("worker-retire",Environment.TickCount64);
                    await _retireWorker().ConfigureAwait(false);
                }
            }
            await _running.ConfigureAwait(false);
        }
        finally
        {
            try{await _native.DisposeAsync().ConfigureAwait(false);}
            finally
            {
                _lifetime.Dispose();
                if(!_mount.Dispatcher.HasShutdownStarted)
                    await _mount.Dispatcher.InvokeAsync(()=>
                    {
                        _fit?.Dispose();
                        _fit = null;
                        if (_owner != null) _owner.StateChanged -= OwnerStateChanged;
                        _mount.IsVisibleChanged-=VisibleChanged;
                        _interaction?.Dispose();
                        if(ReferenceEquals(_mount.Content,_viewport))_mount.Content=null;
                        _presenter.Dispose();
                    },DispatcherPriority.Background).Task.ConfigureAwait(false);
            }
        }
    }
}
