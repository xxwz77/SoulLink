using System;

namespace SoulLink.Services;

internal sealed record RdpMetricsSnapshot(RdpAcceptanceSlot Slot,Guid Attempt,TimeSpan? RequestToNamedLogin,
    TimeSpan? RequestToFirstNewWpfPaint,long UniqueFramesAfterFirst,TimeSpan ActiveAfterFirstPaint)
{
    // Rate is undefined if the post-first-frame test window had no proven active interval.
    internal double? UniqueDisplayedFramesPerActiveSecond => ActiveAfterFirstPaint>TimeSpan.Zero
        ? UniqueFramesAfterFirst/ActiveAfterFirstPaint.TotalSeconds : null;
    internal bool IsReadyFor(Guid expected,RdpAcceptanceSlot slot) => expected!=Guid.Empty &&
        Attempt==expected && Slot==slot && RequestToNamedLogin!=null && RequestToFirstNewWpfPaint!=null;
    public override string ToString()=>nameof(RdpMetricsSnapshot);
}

// Internal future adapter boundary. The permit is issued only for an actually decoded
// complete frame; a UI callback may not invent a native sequence or reuse an old bitmap.
internal sealed record DevNewDecodedPresentation(Guid Attempt,long SurfaceSequence)
{
    public override string ToString()=>nameof(DevNewDecodedPresentation);
}

internal sealed class DevRdpAcceptanceClock
{
    private readonly object _gate=new();
    private readonly TimeProvider _clock;
    private readonly Guid _attempt;
    private readonly RdpAcceptanceSlot _slot;
    private readonly long _request;
    private long? _named,_first,_activeSince;
    private TimeSpan _activeCompleted;
    private long _lastDecoded,_lastDisplayed,_lastTransportPdu;
    private long _postFirstUnique;
    private bool _transportActive,_completed;
    private DevNewDecodedPresentation? _queued,_armed;

    // Create exactly at the explicitly reviewed test request/click, not window startup.
    internal DevRdpAcceptanceClock(RdpAcceptanceSlot slot,Guid attempt,TimeProvider clock)
    {
        if(attempt==Guid.Empty || slot is not (RdpAcceptanceSlot.A2 or RdpAcceptanceSlot.A3))
            throw new ArgumentException("An exact A2/A3 test attempt is required");
        _slot=slot;_attempt=attempt;_clock=clock;_request=clock.GetTimestamp();
    }

    // Completion/read-idle is not a liveness pulse. Maintains transport connected span
    // separately from frames, and zero video on a static screen is not a disconnect.
    internal bool ObserveAcceptedTransport(Guid attempt,long acceptedPduCount)
    {
        lock(_gate)
        {
            if(_completed || attempt!=_attempt || acceptedPduCount<=_lastTransportPdu) return false;
            _lastTransportPdu=acceptedPduCount;
            if(!_transportActive)
            {
                _transportActive=true;
                if(_first!=null) _activeSince=_clock.GetTimestamp();
            }
            return true;
        }
    }

    internal bool ObserveVerifiedNamedLogin(Guid attempt,bool namedAndMatched)
    {
        lock(_gate)
        {
            if(_completed || attempt!=_attempt || !namedAndMatched || _named!=null) return false;
            _named=_clock.GetTimestamp();_transportActive=true;
            return true;
        }
    }

    // Rely on the reviewed stateful decoder for actual content-change evidence, not
    // a UI refresh, an RDP PDU count, or the same display-buffer being reused.
    internal DevNewDecodedPresentation? ObserveDecodedSurface(Guid attempt,long surfaceSequence,
        bool completeDecodedFrame,bool contentChanged)
    {
        lock(_gate)
        {
            if(_completed || attempt!=_attempt || !_transportActive || !completeDecodedFrame || !contentChanged ||
                surfaceSequence<=_lastDecoded) return null;
            _lastDecoded=surfaceSequence;
            return _queued=new(attempt,surfaceSequence);
        }
    }

    // At most one actual UI operation may be in flight. A superseded queued frame
    // may never arm. A frame already submitted may still paint while a newer decode queues.
    internal bool ArmForWpf(DevNewDecodedPresentation? permit)
    {
        lock(_gate)
        {
            if(_completed || !_transportActive || permit==null || _armed!=null ||
                !ReferenceEquals(permit,_queued) || permit.Attempt!=_attempt) return false;
            _armed=permit;_queued=null;return true;
        }
    }

    internal void AbandonWpf(DevNewDecodedPresentation? permit)
    {
        lock(_gate){if(permit!=null && ReferenceEquals(permit,_armed)) _armed=null;}
    }

    internal bool ObserveActualNewWpfPaint(DevNewDecodedPresentation? permit,bool visibleWpfPaintVerified)
    {
        lock(_gate)
        {
            if(_completed || !_transportActive || _named==null || !visibleWpfPaintVerified ||
                permit==null || !ReferenceEquals(permit,_armed) || permit.Attempt!=_attempt ||
                permit.SurfaceSequence<=_lastDisplayed) return false;
            _lastDisplayed=permit.SurfaceSequence;_armed=null;
            if(_first==null)
            {
                var now=_clock.GetTimestamp();
                _first=now;_activeSince=now;
            }
            else _postFirstUnique++;
            return true;
        }
    }

    // A real terminal event or explicit test stop ends measurement. No frames at all
    // does not end it, and a new reconnect/cold login must use its own new clock.
    internal bool Complete(Guid attempt)
    {
        lock(_gate)
        {
            if(_completed || attempt!=_attempt) return false;
            if(_activeSince is {} active) _activeCompleted+=_clock.GetElapsedTime(active,_clock.GetTimestamp());
            _activeSince=null;_transportActive=false;_completed=true;_queued=_armed=null;
            return true;
        }
    }

    internal RdpMetricsSnapshot Read()
    {
        lock(_gate)
        {
            TimeSpan? FromRequest(long? when)=>when is {} time?_clock.GetElapsedTime(_request,time):null;
            var active=_activeCompleted+(_activeSince is {} start?
                _clock.GetElapsedTime(start,_clock.GetTimestamp()):TimeSpan.Zero);
            return new(_slot,_attempt,FromRequest(_named),FromRequest(_first),_postFirstUnique,active);
        }
    }
}
