using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Services;

namespace SoulLink.Rdp.ViewerProof;

// Pure presentation lifetime key, NOT authentication. A future trusted
// same-stream adapter holds the physical Attempt and calls this only after
// activation. A diagnostics epoch or BoundOnly must never reach that adapter.
internal sealed class ViewScope
{
    internal ViewScope(object owner, long shareGeneration) => (Owner, ShareGeneration)=(owner,shareGeneration);
    internal object Owner { get; }
    internal long ShareGeneration { get; }
}

internal delegate void VisualPixelCheck(WriteableBitmap bitmap,ReadOnlySpan<byte> source,int offset,int stride,long revision);
internal delegate void VisualFrameCommit(long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels);

internal sealed class WpfFramePresenter : IDisposable
{
    private const int Limit=4096;
    private static readonly long BitmapCommitPeriod = (Stopwatch.Frequency + 59) / 60;
    private sealed record Frame(ViewScope Scope,long Revision,int Width,int Height,int Stride,byte[]? Pixels,
        int Offset=0,DevSustainFrameBuffers.Lease? Lease=null) : IDisposable
    {
        internal ReadOnlySpan<byte> Buffer=>Lease is {} lease ? lease.Bytes : Pixels;
        internal ReadOnlySpan<byte> ImagePixels=>Buffer.Slice(Offset,Stride*Height);
        public void Dispose()=>Lease?.Dispose();
    }
    private readonly object _gate=new();
    private sealed class EpochMark { internal long Generation; }
    private readonly ConditionalWeakTable<object,EpochMark> _generationByOwner=new();
    private readonly Dispatcher _dispatcher;
    private readonly Image _view;
    private readonly Action<WriteableBitmap,Int32Rect,byte[],int> _writePixels;
    private readonly Action<WriteableBitmap,Int32Rect,byte[],int,int> _writeLeasedPixels;
    private readonly Action? _leaseFallbackStaged,_queueReplacement;
    private readonly VisualFrameCommit? _visualCommit;
    private readonly VisualPixelCheck? _pixelCheck;
    internal Action<WriteableBitmap,Int32Rect,nint,int,int> WriteMappedPixels {get;init;} =
        static (bitmap,rect,pointer,count,stride)=>bitmap.WritePixels(rect,pointer,count,stride,0,0);
    internal Func<WriteableBitmap,bool> TryLockBitmap {get;init;} =
        static bitmap=>bitmap.TryLock(new Duration(TimeSpan.Zero));
    private bool _leasePathFaulted;
    private NativeTabConnectTiming? _connectTiming;
    private ViewScope? _scope;
    // Keep the last presentable snapshot even when the next sweep has started.
    // Together with the native reader these two slots fit in the existing three leases.
    private Frame? _queued, _assembling, _inFlight;
    private byte[]? _stage, _spare, _reserve;
    private WriteableBitmap? _pixels,_alternate;
    private Frame? _failedPaint;
    private bool _retriedFailedPaint,_presentationVisible=true,_pipelineBlocked,_foregroundFrozen;
    private long _inputSerial;
    private long _requirePaint;
    private bool _posted,_clear,_disposed;
    private bool _coalesceBitmaps,_waitingForRendering,_firstVisiblePaint=true;
    private bool _draining;
    private long _paintEpoch;
    private long _nextBitmapCommit;
    private readonly BitmapSweep _sweep = new();
    internal Func<long>? BitmapClock { get; init; }
    private long BitmapTime => BitmapClock?.Invoke() ?? Environment.TickCount64;
    private long _highestRevision;
    private long? _visibleRevision;

    internal WpfFramePresenter(Image view,Action<WriteableBitmap,Int32Rect,byte[],int>? localBlit=null,
        NativeTabConnectTiming? connectTiming=null,VisualFrameCommit? visualCommit=null,
        Action<WriteableBitmap,Int32Rect,byte[],int,int>? writeLeasedPixels=null,
        Action? leaseFallbackStaged=null,Action? queueReplacement=null,
        VisualPixelCheck? pixelCheck=null)
    {
        _view=view;
        _leaseFallbackStaged=leaseFallbackStaged;
        _queueReplacement=queueReplacement;
        _visualCommit=visualCommit;
        _pixelCheck=pixelCheck;
        _writeLeasedPixels=writeLeasedPixels??((bitmap,rect,bytes,stride,offset)=>bitmap.WritePixels(rect,bytes,stride,offset));
        _connectTiming=connectTiming;
        // Internal backend seam for the isolated non-network renderer.
        _writePixels=localBlit??((bitmap,rect,bytes,stride)=>bitmap.WritePixels(rect,bytes,stride,0));
        _dispatcher=view.Dispatcher;
        _dispatcher.VerifyAccess();
        _view.Stretch=Stretch.None;
        _view.SnapsToDevicePixels=true;
        _view.Focusable=true;
    }

    // Main/UI actor only. Never receives bytes from a network endpoint itself.
    internal ViewScope BindPresentation(object upstreamOwner,long shareGeneration)
    {
        _dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(upstreamOwner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(shareGeneration);
        ViewScope scope;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            var epoch=_generationByOwner.GetValue(upstreamOwner,static _=>new EpochMark());
            if (shareGeneration<=epoch.Generation)
                throw new InvalidOperationException("A presentation scope cannot move backwards or reuse a retired share.");
            epoch.Generation=shareGeneration;
            scope=new ViewScope(upstreamOwner,shareGeneration);
            ReleasePending();
            _scope=scope; _stage=_spare=_reserve=null; _clear=false; _highestRevision=0;
            _leasePathFaulted=false; _retriedFailedPaint=false;
            _presentationVisible=true; _pipelineBlocked=false; _foregroundFrozen=false; _inputSerial++; _requirePaint=0;
            _firstVisiblePaint=true;
            _nextBitmapCommit=0;
            _visibleRevision=null;
            if (_waitingForRendering) _posted=false;
        }
        StopWaitingForRendering();
        ClearImage();
        return scope;
    }

    internal bool IsCurrent(ViewScope scope)
    {
        lock (_gate) return !_disposed && ReferenceEquals(_scope,scope);
    }

    private long _nativeCommits;
    internal long NativeCommits => Interlocked.Read(ref _nativeCommits);
    private long _heldUpdates, _promotedUpdates, _quietFlushes;

    // Cumulative per-view counters. No pixel contents and no additional timer.
    internal (long Commits, long Held, long Promoted, long Quiet) ReadPaintCounts()
    {
        lock (_gate) return (NativeCommits, _heldUpdates, _promotedUpdates, _quietFlushes);
    }

    // Pair from one lock: the same active/visible painted scope names the serial and exact frame.
    internal (long Serial,long Painted)? ReadManualPresented(ViewScope scope)
    {
        lock(_gate) return !_disposed && ReferenceEquals(_scope,scope) && !_pipelineBlocked &&
            _presentationVisible && _failedPaint==null && _visibleRevision is { } painted &&
            painted>=_requirePaint ? (_inputSerial,painted) : null;
    }

    internal long? InputSerial(ViewScope scope)
    {
        lock (_gate) return !_disposed && ReferenceEquals(_scope,scope) && !_pipelineBlocked &&
            _presentationVisible && _failedPaint==null && _visibleRevision is { } revision &&
            revision>=_requirePaint ? _inputSerial : null;
    }

    internal readonly record struct NativeViewStatus(bool Attached,bool Visible,long? Painted,long? Failed,bool PendingRecovery);
    internal NativeViewStatus InspectPresentation(ViewScope scope)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return default;
            return new(true,_presentationVisible,_visibleRevision,_failedPaint?.Revision,
                _visibleRevision is { } current && current<_requirePaint);
        }
    }

    internal bool HasPendingPaint(ViewScope scope)
    {
        lock(_gate)return !_disposed && ReferenceEquals(_scope,scope) &&
            (_queued!=null || _assembling!=null || ReferenceEquals(_inFlight?.Scope,scope));
    }

    // Preserve only the existing painted front: no pixel copy and no mutation
    // of the shown bitmap. The caller settles any already-issued paint first.
    internal void SetForegroundFrozen(ViewScope scope,bool freeze)
    {
        lock(_gate)
        {
            if(_disposed || !ReferenceEquals(_scope,scope) || _foregroundFrozen==freeze)return;
            _foregroundFrozen=freeze;
            if(!freeze)return;
            _presentationVisible=false;
            _firstVisiblePaint=true;
            _inputSerial++; _paintEpoch++;
            ReleasePending();
            _retriedFailedPaint=false; _stage=_spare=_reserve=null;
        }
        if (_dispatcher.CheckAccess()) _alternate=null;
        DrainRenderingWait();
    }

    // Pauses native presentation, not codec work or network ingress.
    internal bool SetPresentationVisible(ViewScope scope,bool visible)
    {
        bool post=false;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope) || visible && _foregroundFrozen) return false;
            if (_presentationVisible==visible) return true;
            _presentationVisible=visible;
            if (!visible)
            {
                _inputSerial++; _paintEpoch++;
                _firstVisiblePaint=true;
                _nextBitmapCommit=0;
            }
            else if (_queued!=null || _assembling!=null) post=RequestPaint();
        }
        if (!visible) DrainRenderingWait();
        if (post) PostPaint();
        return true;
    }

    internal void SetBitmapCoalescing(ViewScope scope, bool enabled)
    {
        _dispatcher.VerifyAccess();
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope, scope) || _coalesceBitmaps == enabled) return;
            _coalesceBitmaps = enabled;
            _sweep.Reset();
            if (!enabled)
            {
                // A visibility change is not a frame boundary. Preserve the ready
                // frame or the painted front, never promote an unfinished scan.
                _assembling?.Dispose();
                _assembling = null;
                _nextBitmapCommit = 0;
            }
        }
        if (!enabled) DrainRenderingWait();
    }

    // Retire pending old output, keep the actual front buffer, revoke input.
    internal void MarkStale(ViewScope scope)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return;
            ReleasePending();
            _retriedFailedPaint=false;
            _pipelineBlocked=true; _inputSerial++; _paintEpoch++;
        }
    }

    // First valid-frame recovery cannot re-enable input against old pixels.
    internal void RecoverAfterPaint(ViewScope scope,long latestCommit)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return;
            _requirePaint=latestCommit; _pipelineBlocked=false;
        }
    }

    internal bool RetryLocalPaintOnce(ViewScope scope)
    {
        if (_dispatcher.HasShutdownStarted) return false;
        bool post;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope) || !_presentationVisible ||
                _pipelineBlocked || _retriedFailedPaint || _queued!=null || _failedPaint is not { } frame)
                return false;
            _retriedFailedPaint=true; _queued=frame; post=RequestPaint();
        }
        if (post) PostPaint();
        return true;
    }
    internal long StagingAllocations { get; private set; }

    internal long? VisibleRevision(ViewScope scope)
    {
        lock (_gate) return !_disposed && ReferenceEquals(_scope,scope) ? _visibleRevision : null;
    }

    // Full immutable top-down BGRA snapshots only. Candidate producers must
    // first prove full coverage in rdp_bitmap24::Surface::complete_frame(Key).
    // Bytes alone, even the right length, do not establish coverage/auth.
    internal static bool ValidLayout(int width,int height,int stride,int bytes) =>
        width is >=1 and <=Limit && height is >=1 and <=Limit && stride==width*4 && stride*height==bytes;

    internal bool PostCompleted(ViewScope scope,long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels)
    {
        if (!ValidLayout(width,height,stride,pixels.Length) || revision<=0 || _dispatcher.HasShutdownStarted) return false;
        bool post;
        lock (_gate)
        {
            if (!CanQueue(scope,revision)) return false;
            bool building = Prepare(pixels,width,height);
            if (Stage(pixels) is not { } buffer) return false;
            post=Queue(new Frame(scope,revision,width,height,stride,buffer),building);
        }
        if (post) PostPaint();
        return true;
    }

    internal bool PostLeased(ViewScope scope,EnduranceFrame source)
    {
        if(source.SourceOffset!=48 || !source.IsBounded || _dispatcher.HasShutdownStarted)return false;
        bool post;
        lock(_gate)
        {
            if(_leasePathFaulted || !CanQueue(scope,source.Revision) || source.TakeLease() is not {} lease)
                return false;
            Frame queued;
            try
            {
                queued=new Frame(scope,source.Revision,source.Width,source.Height,source.Width*4,
                    lease.Pointer==0?lease.Data:null,source.SourceOffset,lease);
                post=Queue(queued,Prepare(queued.ImagePixels,queued.Width,queued.Height));
            }
            catch(Exception)
            {
                lease.Dispose();
                throw;
            }
        }
        if (post) PostPaint();
        return true;
    }

    private bool CanQueue(ViewScope scope,long revision)=>
        !_disposed && !_foregroundFrozen &&
        ReferenceEquals(_scope,scope) && revision>_highestRevision;

    private byte[]? Stage(ReadOnlySpan<byte> pixels)
    {
        // The dispatcher may be writing one snapshot while the queue retains another.
        // Reuse only staging buffers no candidate owns until that write returns.
        ref var storage=ref _stage;
        if (InUse(storage)) storage=ref _spare;
        if (InUse(storage)) storage=ref _reserve;
        if (InUse(storage)) return null;
        if(storage==null || storage.Length<pixels.Length)
        {
            try { storage=new byte[pixels.Length]; }
            catch(OutOfMemoryException) { return null; }
            StagingAllocations++;
        }
        pixels.CopyTo(storage);
        return storage;
    }

    private bool InUse(byte[]? pixels) => pixels!=null &&
        (pixels==_queued?.Pixels || pixels==_assembling?.Pixels || pixels==_inFlight?.Pixels || pixels==_failedPaint?.Pixels);

    private bool Prepare(ReadOnlySpan<byte> pixels, int width, int height)
    {
        var boundary = _coalesceBitmaps
            ? _sweep.Observe(pixels, width, height, BitmapTime)
            : BitmapBoundary.Complete;
        bool promote = boundary == BitmapBoundary.PreviousComplete && _assembling != null;
        if (boundary != BitmapBoundary.Complete) _heldUpdates++;
        if (promote) _promotedUpdates++;
        bool discardReady = boundary == BitmapBoundary.Complete || promote || _failedPaint != null;
        if (discardReady && _queued != null || !promote && _assembling != null)
            _queueReplacement?.Invoke();
        if (discardReady)
        {
            ReleaseReady();
            if (promote)
            {
                _queued = _assembling;
                _assembling = null;
            }
        }
        _assembling?.Dispose();
        _assembling = null;
        return boundary != BitmapBoundary.Complete;
    }

    private bool Queue(Frame frame, bool building)
    {
        _highestRevision=frame.Revision;
        if (building) _assembling=frame;
        else _queued=frame;
        _retriedFailedPaint=false;
        return _presentationVisible && RequestPaint();
    }

    // A retry may point to the same failed frame as the pending queue.
    private void ReleaseReady()
    {
        _queued?.Dispose();
        if(!ReferenceEquals(_queued,_failedPaint))_failedPaint?.Dispose();
        _queued=null;
        _failedPaint=null;
    }

    private void ReleasePending()
    {
        ReleaseReady();
        _assembling?.Dispose();
        _assembling=null;
        _sweep.Reset();
    }

    internal bool EndPresentation(ViewScope scope)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return false;
            ReleasePending();
            _scope=null; _stage=_spare=_reserve=null; _clear=true;
            _visibleRevision=null;
        }
        PostPaint(drain:true);
        return true;
    }

    private bool RequestPaint()
    {
        if (_posted) return false;
        _posted=true;
        return true;
    }

    private void PostPaint(bool drain=false)
    {
        if (!_dispatcher.HasShutdownStarted)
        {
            Action callback=drain?Drain:SchedulePaint;
            _dispatcher.BeginInvoke(callback, DispatcherPriority.Render);
        }
    }

    private void SchedulePaint()
    {
        if (_draining) { Drain(); return; }
        bool waitForRendering;
        lock (_gate)
        {
            if (_waitingForRendering) return;
            waitForRendering = _coalesceBitmaps && (!_firstVisiblePaint || _queued == null) && !_clear &&
                !_retriedFailedPaint && !_disposed && _presentationVisible && (_queued != null || _assembling != null);
        }
        if (waitForRendering)
        {
            // Keep the latest complete bitmap until WPF is about to compose it.
            _waitingForRendering = true;
            CompositionTarget.Rendering += OnRendering;
            return;
        }
        Drain();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            // Keep the latest bitmap through the display interval, even on high-refresh monitors.
            if (_coalesceBitmaps && _presentationVisible && (_queued != null || _assembling != null) &&
                (Stopwatch.GetTimestamp() < _nextBitmapCommit ||
                 _queued == null && _sweep.Waiting(BitmapTime))) return;
        }
        Drain();
    }

    private void StopWaitingForRendering()
    {
        if (!_waitingForRendering) return;
        _waitingForRendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void DrainRenderingWait()
    {
        if (!_dispatcher.CheckAccess() || !_waitingForRendering) return;
        StopWaitingForRendering();
        PostPaint(drain:true);
    }

    // Only the already validated initial bitmap can be committed offscreen.
    // Do not enable ongoing painting or grant manual input to a hidden tab.
    internal void CommitHiddenFirstFrame(ViewScope scope) => DrainCore(scope);

    private void Drain() => DrainCore(null);

    private void DrainCore(ViewScope? hiddenFirst)
    {
        _dispatcher.VerifyAccess();
        if (_draining)
        {
            lock (_gate) _posted=false;
            return;
        }
        Frame? frame=null;
        bool clear,post=false,retained=false;
        long epoch;
        lock (_gate)
        {
            if (hiddenFirst != null && (!ReferenceEquals(_scope,hiddenFirst) || _presentationVisible ||
                _foregroundFrozen || _pipelineBlocked || _visibleRevision != null || _queued == null || _clear)) return;
            _posted=false;
            if (_disposed) return;
            clear=_clear; _clear=false;
            epoch=_paintEpoch;
            if (_presentationVisible || hiddenFirst != null)
            {
                if (_queued == null && _assembling != null)
                {
                    if (_sweep.Waiting(BitmapTime)) post=RequestPaint();
                    else
                    {
                        _queued=_assembling;
                        _assembling=null;
                        _sweep.Finish();
                        _quietFlushes++;
                    }
                }
                _inFlight=frame=_queued;
                _queued=null;
            }
        }

        _draining=true;
        try
        {
            StopWaitingForRendering();
            if (clear) ClearImage();
            if (frame != null) Paint(frame,epoch,ref retained);
        }
        finally
        {
            if (!retained) frame?.Dispose();
            lock (_gate)
            {
                _inFlight=null;
                if (!_disposed && (_clear || _presentationVisible && (_queued!=null || _assembling!=null && _failedPaint==null)))
                    post |= RequestPaint();
            }
            _draining=false;
            if (post) PostPaint();
        }
    }

    private bool CanCommit(Frame frame,long epoch) =>
        !_disposed && ReferenceEquals(_scope,frame.Scope) && _paintEpoch==epoch;

    private void Paint(Frame frame,long epoch,ref bool retained)
    {
        NativeTabConnectTiming? firstCommit;
        WriteableBitmap? bitmap=null;
        bool settingSource=false;
        try
        {
            // The displayed bitmap stays unchanged until the full write succeeds.
            bitmap=_alternate is { } reusable && reusable.PixelWidth==frame.Width && reusable.PixelHeight==frame.Height
                ? reusable : new WriteableBitmap(frame.Width,frame.Height,96,96,PixelFormats.Bgra32,null);
            var rectangle=new Int32Rect(0,0,frame.Width,frame.Height);
            // WritePixels takes a blocking write lock. The compositor can still own
            // the previous back buffer on display wake. Never wait for it on the UI
            // thread or post a tight dispatcher retry loop while it is unavailable.
            if (!TryLockBitmap(bitmap))
            {
                lock (_gate)
                {
                    if (!CanCommit(frame,epoch) || !_presentationVisible) return;
                    if (_queued == null)
                    {
                        _queued=frame;
                        retained=true;
                    }
                    _posted=true;
                }
                _waitingForRendering=true;
                CompositionTarget.Rendering+=OnRendering;
                return;
            }
            try
            {
                if(frame.Lease==null)_writePixels(bitmap,rectangle,frame.Pixels!,frame.Stride);
                else if(frame.Lease.Pointer!=0)
                    WriteMappedPixels(bitmap,rectangle,frame.Lease.Pointer+frame.Offset,checked(frame.Stride*frame.Height),frame.Stride);
                else _writeLeasedPixels(bitmap,rectangle,frame.Pixels!,frame.Stride,frame.Offset);
            }
            finally { bitmap.Unlock(); }

            lock (_gate) if (!CanCommit(frame,epoch)) return;
            settingSource=true;
            _view.Source=bitmap;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OutOfMemoryException or System.Runtime.InteropServices.COMException)
        {
            if (settingSource) RestoreSource(frame,bitmap!);
            PaintFailed(frame,epoch);
            return;
        }

        bool committed;
        lock (_gate)
        {
            committed=CanCommit(frame,epoch);
            firstCommit=null;
            if (committed)
            {
                _visibleRevision=frame.Revision;
                _firstVisiblePaint=false;
                if (_coalesceBitmaps)
                {
                    var now=Stopwatch.GetTimestamp();
                    // Keep the deadline in phase when this composition tick is late.
                    // After an idle interval, start a fresh period without catching up.
                    var previousDeadline=now>=_nextBitmapCommit && now-_nextBitmapCommit<BitmapCommitPeriod
                        ? _nextBitmapCommit : now;
                    _nextBitmapCommit=previousDeadline+BitmapCommitPeriod;
                }
                _failedPaint=null;
                Interlocked.Increment(ref _nativeCommits);
                firstCommit=_connectTiming;
                _connectTiming=null;
            }
        }
        if (!committed)
        {
            RestoreSource(frame,bitmap);
            return;
        }
        _alternate=_pixels;
        _pixels=bitmap;
        _visualCommit?.Invoke(frame.Revision,frame.Width,frame.Height,frame.Stride,frame.ImagePixels);
        _pixelCheck?.Invoke(bitmap,frame.Buffer,frame.Offset,frame.Stride,frame.Revision);
        firstCommit?.Record(NativeTabConnectStage.WpfCommit);
        firstCommit?.Finish();
    }

    private void RestoreSource(Frame frame,WriteableBitmap bitmap)
    {
        // Source changes can reenter application code. Restore the former front only
        // if this operation still owns Source, before WPF can compose the old scope.
        if (!ReferenceEquals(_view.Source,bitmap)) return;
        bool active;
        lock (_gate) active=!_disposed && ReferenceEquals(_scope,frame.Scope);
        _view.Source=active?_pixels:null;
    }

    private void PaintFailed(Frame frame,long epoch)
    {
        _alternate=null; // its contents may be partially blitted
        bool post=false;
        lock (_gate)
        {
            if (!CanCommit(frame,epoch)) return;
            _inputSerial++;
            _requirePaint=Math.Max(_requirePaint,frame.Revision);
            if (frame.Lease!=null) _leasePathFaulted=true;
            if (_queued!=null) return; // A newer complete candidate is already pending.
            if (frame.Lease==null) _failedPaint=frame;
            // Keep the former front and retry once through the established staging writer.
            else if (Stage(frame.ImagePixels) is { } buffer)
            {
                _queued=_failedPaint=frame with { Pixels=buffer,Offset=0,Lease=null };
                _retriedFailedPaint=true;
                _leaseFallbackStaged?.Invoke();
                post=RequestPaint();
            }
        }
        if (post) PostPaint();
    }

    private void ClearImage() { _view.Source=null; _pixels=null; _alternate=null; }

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        lock (_gate)
        {
            if (_disposed) return;
            ReleasePending();
            _disposed=true; _scope=null; _stage=_spare=_reserve=null; _visibleRevision=null;
        }
        StopWaitingForRendering();
        ClearImage();
    }
}
