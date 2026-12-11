using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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

internal delegate void VisualFrameCommit(long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels);

internal sealed class WpfFramePresenter : IDisposable
{
    private const int Limit=4096;
    private static readonly long BitmapCommitPeriod = (Stopwatch.Frequency + 59) / 60;
    private sealed record Frame(ViewScope Scope,long Revision,int Width,int Height,int Stride,byte[] Pixels,
        int Offset=0,DevSustainFrameBuffers.Lease? Lease=null) : IDisposable
    {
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
    private readonly Action<WriteableBitmap,byte[],int,int,long>? _pixelCheck;
    private bool _leasePathFaulted;
    private NativeTabConnectTiming? _connectTiming;
    private ViewScope? _scope;
    private Frame? _queued;
    private byte[]? _stage;
    private WriteableBitmap? _pixels,_alternate;
    private Frame? _failedPaint;
    private bool _retriedFailedPaint,_presentationVisible=true,_pipelineBlocked,_foregroundFrozen;
    private long _inputSerial;
    private long _requirePaint;
    private bool _posted,_clear,_disposed;
    private bool _coalesceBitmaps,_waitingForRendering,_firstVisiblePaint=true;
    private long _nextBitmapCommit;
    private long _highestRevision;
    private long? _visibleRevision;

    internal WpfFramePresenter(Image view,Action<WriteableBitmap,Int32Rect,byte[],int>? localBlit=null,
        NativeTabConnectTiming? connectTiming=null,VisualFrameCommit? visualCommit=null,
        Action<WriteableBitmap,Int32Rect,byte[],int,int>? writeLeasedPixels=null,
        Action? leaseFallbackStaged=null,Action? queueReplacement=null,
        Action<WriteableBitmap,byte[],int,int,long>? pixelCheck=null)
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
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            var epoch=_generationByOwner.GetValue(upstreamOwner,static _=>new EpochMark());
            if (shareGeneration<=epoch.Generation)
                throw new InvalidOperationException("A presentation scope cannot move backwards or reuse a retired share.");
            epoch.Generation=shareGeneration;
            var scope=new ViewScope(upstreamOwner,shareGeneration);
            ReleasePending();
            _scope=scope; _stage=null; _clear=false; _highestRevision=0;
            _leasePathFaulted=false; _retriedFailedPaint=false;
            _presentationVisible=true; _pipelineBlocked=false; _foregroundFrozen=false; _inputSerial++; _requirePaint=0;
            _firstVisiblePaint=true;
            _nextBitmapCommit=0;
            if (_waitingForRendering)
            {
                StopWaitingForRendering();
                _posted=false;
            }
            ClearImage();
            return scope;
        }
    }

    internal bool IsCurrent(ViewScope scope)
    {
        lock (_gate) return !_disposed && ReferenceEquals(_scope,scope);
    }

    internal long NativeCommits { get; private set; }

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
        lock(_gate)return !_disposed && ReferenceEquals(_scope,scope) && _queued!=null;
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
            _inputSerial++;
            ReleasePending();
            _retriedFailedPaint=false; _stage=null; _alternate=null;
            DrainRenderingWait();
        }
    }

    // Pauses native presentation, not codec work or network ingress.
    internal bool SetPresentationVisible(ViewScope scope,bool visible)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope) || visible && _foregroundFrozen) return false;
            if (_presentationVisible==visible) return true;
            _presentationVisible=visible;
            if (!visible)
            {
                _inputSerial++;
                _firstVisiblePaint=true;
                _nextBitmapCommit=0;
                DrainRenderingWait();
            }
            else if (_queued!=null && !_dispatcher.HasShutdownStarted) Wake();
            return true;
        }
    }

    internal void SetBitmapCoalescing(ViewScope scope, bool enabled)
    {
        _dispatcher.VerifyAccess();
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope, scope) || _coalesceBitmaps == enabled) return;
            _coalesceBitmaps = enabled;
            if (!enabled)
            {
                _nextBitmapCommit = 0;
                DrainRenderingWait();
            }
        }
    }

    // Retire pending old output, keep the actual front buffer, revoke input.
    internal void MarkStale(ViewScope scope)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return;
            ReleasePending();
            _retriedFailedPaint=false;
            _pipelineBlocked=true; _inputSerial++;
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
        lock (_gate)
        {
            if (_disposed || _dispatcher.HasShutdownStarted || !ReferenceEquals(_scope,scope) || !_presentationVisible ||
                _pipelineBlocked || _retriedFailedPaint || _queued!=null || _failedPaint is not { } frame)
                return false;
            _retriedFailedPaint=true; _queued=frame; Wake(); return true;
        }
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
        if (!ValidLayout(width,height,stride,pixels.Length) || revision<=0) return false;
        lock (_gate)
        {
            if (!CanQueue(scope,revision) || !Stage(pixels)) return false;
            Queue(new Frame(scope,revision,width,height,stride,_stage!));
            return true;
        }
    }

    internal bool PostLeased(ViewScope scope,EnduranceFrame source)
    {
        if(source.SourceOffset!=48 || !source.IsBounded)return false;
        lock(_gate)
        {
            if(_leasePathFaulted || !CanQueue(scope,source.Revision) || source.TakeLease() is not {} lease)
                return false;
            Frame queued;
            try
            {
                queued=new Frame(scope,source.Revision,source.Width,source.Height,source.Width*4,
                    lease.Data,source.SourceOffset,lease);
            }
            catch(Exception)
            {
                lease.Dispose();
                throw;
            }
            Queue(queued);
            return true;
        }
    }

    private bool CanQueue(ViewScope scope,long revision)=>
        !_disposed && !_foregroundFrozen && !_dispatcher.HasShutdownStarted &&
        ReferenceEquals(_scope,scope) && revision>_highestRevision;

    private bool Stage(ReadOnlySpan<byte> pixels)
    {
        if(_stage==null || _stage.Length<pixels.Length)
        {
            try { _stage=new byte[pixels.Length]; }
            catch(OutOfMemoryException) { return false; }
            StagingAllocations++;
        }
        // The gate covers both pixels.CopyTo and the synchronous WPF writer.
        pixels.CopyTo(_stage);
        return true;
    }

    private void Queue(Frame frame)
    {
        if(_queued!=null)_queueReplacement?.Invoke();
        ReleasePending();
        _highestRevision=frame.Revision;
        _queued=frame;
        _retriedFailedPaint=false;
        if(_presentationVisible)Wake();
    }

    // A retry may point to the same failed frame as the pending queue.
    private void ReleasePending()
    {
        _queued?.Dispose();
        if(!ReferenceEquals(_queued,_failedPaint))_failedPaint?.Dispose();
        _queued=null;
        _failedPaint=null;
    }

    internal bool EndPresentation(ViewScope scope)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_scope,scope)) return false;
            ReleasePending();
            _scope=null; _stage=null; _clear=true;
            _visibleRevision=null;
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(Drain, DispatcherPriority.Render);
            return true;
        }
    }

    private void Wake()
    {
        if (_posted) return;
        _posted=true;
        _dispatcher.BeginInvoke(SchedulePaint,DispatcherPriority.Render);
    }

    private void SchedulePaint()
    {
        lock (_gate)
        {
            if (_waitingForRendering) return;
            if (_coalesceBitmaps && !_firstVisiblePaint && !_clear && !_retriedFailedPaint && !_disposed &&
                _presentationVisible && _queued != null)
            {
                // Keep only the latest complete bitmap until WPF is about to compose it.
                _waitingForRendering = true;
                CompositionTarget.Rendering += OnRendering;
                return;
            }
        }
        Drain();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            // Keep the latest bitmap through the display interval, even on high-refresh monitors.
            if (_coalesceBitmaps && _presentationVisible && _queued != null &&
                Stopwatch.GetTimestamp() < _nextBitmapCommit) return;
        }
        Drain();
    }

    private void StopWaitingForRendering()
    {
        if (!_waitingForRendering) return;
        CompositionTarget.Rendering -= OnRendering;
        _waitingForRendering = false;
    }

    private void DrainRenderingWait()
    {
        if (!_waitingForRendering || !_dispatcher.CheckAccess()) return;
        StopWaitingForRendering();
        if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(Drain, DispatcherPriority.Render);
    }

    private void Drain()
    {
        _dispatcher.VerifyAccess();
        NativeTabConnectTiming? firstCommit=null;
        lock (_gate)
        {
            StopWaitingForRendering();
            _posted=false;
            if (_disposed) return;
            if (_clear) { _clear=false; ClearImage(); }
            if (!_presentationVisible) return;
            var frame=_queued; _queued=null;
            if(frame==null)return;
            if(!ReferenceEquals(_scope,frame.Scope))
            {
                frame.Dispose();
                return;
            }
            // UI actor and queue gate deliberately share lifetime at commit.
            // A simultaneous disconnect cannot publish a stale frame afterwards.
            try
            {
                // Never write into the currently shown front buffer. A
                // blitter can fail after writing only part of the new image.
                var bitmap=_alternate;
                if (bitmap==null || bitmap.PixelWidth!=frame.Width || bitmap.PixelHeight!=frame.Height)
                    bitmap=new WriteableBitmap(frame.Width,frame.Height,96,96,PixelFormats.Bgra32,null);
                var rectangle=new Int32Rect(0,0,frame.Width,frame.Height);
                if(frame.Lease==null)_writePixels(bitmap,rectangle,frame.Pixels,frame.Stride);
                else _writeLeasedPixels(bitmap,rectangle,frame.Pixels,frame.Stride,frame.Offset);
                _view.Source=bitmap;
                _alternate=_pixels;
                _pixels=bitmap;
                _visibleRevision=frame.Revision;
                _firstVisiblePaint=false;
                if (_coalesceBitmaps)
                {
                    var now = Stopwatch.GetTimestamp();
                    // Keep the deadline in phase when this composition tick is late.
                    // After an idle interval, start a fresh period without catching up.
                    var previousDeadline = now >= _nextBitmapCommit && now - _nextBitmapCommit < BitmapCommitPeriod
                        ? _nextBitmapCommit : now;
                    _nextBitmapCommit = previousDeadline + BitmapCommitPeriod;
                }
                _failedPaint=null;
                NativeCommits++;
                _visualCommit?.Invoke(frame.Revision,frame.Width,frame.Height,frame.Stride,
                    frame.Pixels.AsSpan(frame.Offset,frame.Stride*frame.Height));
                _pixelCheck?.Invoke(bitmap,frame.Pixels,frame.Offset,frame.Stride,frame.Revision);
                firstCommit=_connectTiming;
                firstCommit?.Record(NativeTabConnectStage.WpfCommit);
                _connectTiming=null;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or OutOfMemoryException)
            {
                _alternate=null; // its contents may be partially blitted
                _inputSerial++; _requirePaint=frame.Revision;
                if(frame.Lease==null)
                {
                    _failedPaint=frame;
                }
                else
                {
                    _leasePathFaulted=true;
                    // Retry through the established zero-offset staging writer once.
                    // Preserve the old visible bitmap through both failed attempts.
                    if(Stage(frame.Pixels.AsSpan(frame.Offset)))
                    {
                        var fallback=frame with { Pixels=_stage!, Offset=0, Lease=null };
                        _queued=_failedPaint=fallback;
                        _retriedFailedPaint=true;
                        _leaseFallbackStaged?.Invoke();
                        if(!_dispatcher.HasShutdownStarted)Wake();
                    }
                }
            }
            finally { frame.Dispose(); }
        }
        firstCommit?.Finish();
    }

    private void ClearImage() { _view.Source=null; _pixels=null; _alternate=null; _visibleRevision=null; }

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        lock (_gate)
        {
            StopWaitingForRendering();
            ReleasePending();
            _disposed=true; _scope=null; _stage=null; ClearImage();
        }
    }
}
