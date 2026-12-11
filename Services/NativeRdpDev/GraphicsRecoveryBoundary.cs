using System;
namespace SoulLink.Rdp.ViewerProof;

// Current supported route only. Never infer SVC/GFX/AVC444 from a BMP fixture.
internal enum CodecProfile { Bitmap24 }
internal enum DecodeOutcome { PartialCoverage, RecoverableDecodeFailure, OutputBufferCommitted }
internal enum TransportHealth { Attached, Lost }
internal enum GraphicsHealth { Awaiting, Current, Rebuilding, Degraded, MissingOrderedInput }
internal enum PresentationHealth { Awaiting, Current, Pending, Hidden, Stale, RenderFault, Detached }
internal enum CommitResult { Consumed, Stale, MissingOrderedInput, InvalidFrame, CommittedWithoutPaint }
internal enum LocalNotice { None, GraphicsCoverageLost, LocalRenderFault }

internal readonly record struct GraphicsStatus(
    CodecProfile Codec, TransportHealth Transport, GraphicsHealth Graphics, PresentationHealth Presentation,
    long LastOrderedEvent, long? OutputBufferRevision,long? DisplayedRevision,bool StaleDisplayedPixels);

/// <summary>
/// Bound after authenticated activation by the future native actor, currently
/// used only for isolated render proof. Native owns the ordered decoder and
/// reports every commit/rebuild/failure even while the viewer is hidden.
/// No protocol capability, ACK, refresh, transport close, or display claim is
/// made by receiving a local event. The caller must never forge decode evidence.
/// </summary>
internal sealed class GraphicsRecoveryBoundary
{
    private readonly object _gate=new();
    private readonly WpfFramePresenter _presenter;
    private readonly ViewScope _scope;
    private long _ordered;
    private long? _committed,_localQueueFault;
    private GraphicsHealth _graphics=GraphicsHealth.Awaiting;
    private bool _transportLost,_shareRetired,_announcedRecovery;
    private long? _announcedPaintFault;

    internal GraphicsRecoveryBoundary(WpfFramePresenter presenter,ViewScope scope) =>
        (_presenter,_scope)=(presenter,scope);

    internal CommitResult Observe(ViewScope scope,long sequence,DecodeOutcome outcome,
        int width=0,int height=0,int stride=0,ReadOnlySpan<byte> fullCoverage=default)
    {
        lock (_gate)
        {
            if (_transportLost || _shareRetired || !ReferenceEquals(scope,_scope) || !_presenter.IsCurrent(scope) || sequence<=_ordered)
                return CommitResult.Stale;
            if (_graphics==GraphicsHealth.MissingOrderedInput || sequence!=_ordered+1)
            {
                // Gaps can leave codec reference state inconsistent; don't
                // guess or skip missing decode. A fresh real share is required.
                _graphics=GraphicsHealth.MissingOrderedInput; _presenter.MarkStale(scope);
                return CommitResult.MissingOrderedInput;
            }
            switch (outcome)
            {
                case DecodeOutcome.PartialCoverage:
                    _ordered=sequence;
                    _graphics=GraphicsHealth.Rebuilding; _localQueueFault=null;
                    _presenter.MarkStale(scope);
                    return CommitResult.Consumed;
                case DecodeOutcome.RecoverableDecodeFailure:
                    _ordered=sequence;
                    _graphics=GraphicsHealth.Degraded; _localQueueFault=null;
                    _presenter.MarkStale(scope);
                    return CommitResult.Consumed;
                case DecodeOutcome.OutputBufferCommitted:
                    // The complete native output is already committed by
                    // the reference/decode owner; this copy is UI-only.
                    if (!WpfFramePresenter.ValidLayout(width,height,stride,fullCoverage.Length))
                    {
                        _ordered=sequence; _graphics=GraphicsHealth.Degraded;
                        _localQueueFault=null; _presenter.MarkStale(scope);
                        return CommitResult.InvalidFrame;
                    }
                    bool recovering=_graphics!=GraphicsHealth.Current || _localQueueFault!=null;
                    // Proven upstream commit exists independently of whether
                    // Windows could even queue a repaint of it.
                    _ordered=sequence; _committed=sequence; _graphics=GraphicsHealth.Current;
                    _announcedRecovery=false;
                    if (!_presenter.PostCompleted(scope,sequence,width,height,stride,fullCoverage))
                    {
                        _localQueueFault=sequence; _presenter.MarkStale(scope);
                        return CommitResult.CommittedWithoutPaint;
                    }
                    _localQueueFault=null;
                    if (recovering) _presenter.RecoverAfterPaint(scope,sequence);
                    return CommitResult.Consumed;
                default:
                    return CommitResult.InvalidFrame;
            }
        }
    }

    // Deactivation is not transport loss. Revoke old queued output and the WPF
    // input serial immediately; EndPresentation clears the image on Dispatcher.
    internal bool RetireGeneration(ViewScope scope)
    {
        lock (_gate)
        {
            if (_shareRetired || !ReferenceEquals(scope,_scope) || !_presenter.EndPresentation(scope)) return false;
            _shareRetired=true;
            return true;
        }
    }

    /// <summary>Only the owning actual transport may call this indication.</summary>
    internal bool MarkTransportLost(ViewScope scope)
    {
        lock (_gate)
        {
            if (_transportLost || !ReferenceEquals(scope,_scope) || !_presenter.IsCurrent(scope)) return false;
            _transportLost=true;
            _presenter.MarkStale(scope);
            return true;
        }
    }

    internal GraphicsStatus Status()
    {
        lock (_gate)
        {
            var view=_presenter.InspectPresentation(_scope);
            var painted=view.Painted;
            var fault=_localQueueFault??view.Failed;
            bool stale=painted!=null && (_transportLost || _graphics!=GraphicsHealth.Current || fault!=null || view.PendingRecovery);
            var shown=!view.Attached ? PresentationHealth.Detached :
                !view.Visible ? PresentationHealth.Hidden :
                fault!=null ? PresentationHealth.RenderFault :
                stale ? PresentationHealth.Stale :
                _committed==null ? PresentationHealth.Awaiting :
                painted!=_committed ? PresentationHealth.Pending : PresentationHealth.Current;
            return new(CodecProfile.Bitmap24,_transportLost ? TransportHealth.Lost : TransportHealth.Attached,
                _graphics,shown,_ordered,_committed,painted,stale);
        }
    }

    internal LocalNotice TakeLocalNotice()
    {
        lock (_gate)
        {
            if (_transportLost || !_presenter.IsCurrent(_scope)) return LocalNotice.None;
            if (_graphics is GraphicsHealth.Degraded or GraphicsHealth.Rebuilding or GraphicsHealth.MissingOrderedInput)
            {
                if (_announcedRecovery) return LocalNotice.None;
                _announcedRecovery=true;
                return LocalNotice.GraphicsCoverageLost;
            }
            var failed=_localQueueFault??_presenter.InspectPresentation(_scope).Failed;
            if (failed==null || failed==_announcedPaintFault) return LocalNotice.None;
            _announcedPaintFault=failed;
            return LocalNotice.LocalRenderFault; // no protocol/network authority
        }
    }

    internal bool TryLocalRepaint()
    {
        lock (_gate) return !_transportLost && _graphics==GraphicsHealth.Current &&
            _presenter.RetryLocalPaintOnce(_scope);
    }
}
