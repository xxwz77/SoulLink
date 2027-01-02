using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Rdp.ViewerProof;

namespace SoulLink.Services;

// The owned native session is used only by the sustained ABI. Neither its first-frame
// ABI nor another transport is invoked on this handle. A stop does not Windows-logoff.
internal interface IDevSustainOwnedNative : IDisposable
{
    DevSustainReply Poll(byte[]? output,ulong afterSequence,uint waitMs);
}

internal interface IDevSustainOutputNative : IDevSustainOwnedNative
{
    // The same owner may only use this variant, even when intent=Allow.
    DevNativeOutputReply PollOutput(byte[]? output,ulong afterSequence,uint waitMs,uint intent);
}

internal interface IDevInputWakeHint
{
    Action? WakeOnInput { get; }
}

internal sealed class DevSustainSession : IDevEnduranceSession,IExactNativeManualInput,IExactWindowsSessionHint,IDevInputWakeHint
{
    public Action? WakeOnInput=>(_owned as IDevInputWakeHint)?.WakeOnInput;
    internal uint CodecMask=>(_owned as ICpuGfxInput)?.CodecMask??0;
    // Read by the sole poll owner after validation, including polls without a copy destination.
    internal long DecodedSequence => (long)_surface;
    internal const uint PollWaitMs=NativeManualInputController.NormalPollMs;
    private const int Header=48;
    private readonly object _exclusive=new();
    private readonly int _width,_height,_size;
    private NativeTabConnectTiming? _startupTiming;
    private IDevSustainOwnedNative? _owned;
    private readonly DevNativeOutputControl? _control;
    private DevNativeOutputStatus? _lastOutput;
    private readonly DevSustainFrameBuffers _buffers;
    private ulong _hiddenThrough,_suppressedThrough,_published,_surface,_pdus,_lastAcceptedMs;
    private NativeFrameRoute? _route;
    private long _wireRevision;
    private bool _terminal,_named;
    private readonly bool _supportsManualInput;
    private sealed record ManualFacts(NativeFrameRoute Route,ulong Published,ulong SuppressedThrough,ulong HiddenThrough,ulong Generation);
    private ManualFacts? _manualFacts;
    private sealed record WindowsFacts(SameStreamSessionHint Scope);
    private WindowsFacts? _windowsFacts;
    private bool _windowsEvidenceRetired;

    internal DevSustainSession(EnduranceAttempt attempt,IDevSustainOwnedNative owned,int width,int height,
        TimeProvider? clock=null,NativeTabConnectTiming? startupTiming=null)
    {
        if(attempt.Id==Guid.Empty || attempt.Slot is not (EnduranceSlot.A2 or EnduranceSlot.A3) ||
            width is <200 or >4096 || height is <200 or >4096 || (long)width*height>8_388_608)
            throw new ArgumentException("Invalid exact test attempt or surface");
        Attempt=attempt;_owned=owned;_width=width;_height=height;_size=checked(Header+width*height*4);
#if NATIVE_RDP_CONNECTION_WORKER
        _buffers=owned is NativeRdpWorkerBitmap {MappedRaster:{} mapping}?new(_size,mapping):new(_size);
#else
        _buffers=new(_size);
#endif
        _startupTiming=startupTiming;
        if(owned is IDevSustainOutputNative)_control=new(attempt,clock??TimeProvider.System);
        _supportsManualInput=owned is IDevSustainManualWriter {HasManualWriter:true};
    }

    public EnduranceAttempt Attempt {get;}

    public bool SupportsVerifiedManualInput=>_supportsManualInput;

    public SameStreamSessionHint? ReadWindowsSessionHint()=>Volatile.Read(ref _windowsFacts)?.Scope;

    private void PublishWindowsFacts()
    {
        WindowsFacts? facts=null;
        var prior=Volatile.Read(ref _windowsFacts);
        try
        {
            if(!_windowsEvidenceRetired && !_terminal && _named && _route is {} route && _owned is IExactWindowsSessionHint reader &&
                reader.ReadWindowsSessionHint() is {Valid:true} exact && exact.TransportEpoch==route.TransportEpoch &&
                exact.ShareEpoch==route.ShareGeneration && exact.ShareId==route.ShareId)
                facts=prior?.Scope==exact?prior:new(exact);
        }
        catch(Exception) { /* do not let an optional proof affect the visual/control path */ }
        if(prior!=null && facts?.Scope!=prior.Scope)
        {
            // A contradictory or unavailable already-bound proof is not a new
            // authorization. Only a freshly verified connection can retry.
            _windowsEvidenceRetired=true;
            facts=null;
        }
        Volatile.Write(ref _windowsFacts,facts);
    }

    public NativeManualScope? ReadManualScope(long presenterEpoch,ulong painted)
    {
        // Never make the WPF toolbar/keyboard dispatch wait for a native poll.
        var facts=Volatile.Read(ref _manualFacts);
        if(facts==null || presenterEpoch<=0 ||
            !NativeManualScope.PaintUsable(painted,facts.Published,facts.SuppressedThrough,facts.HiddenThrough))return null;
        var route=facts.Route;
        return new(Attempt.Id,route.TransportEpoch,route.ShareGeneration,route.ShareId,_width,_height,presenterEpoch,painted,facts.Generation);
    }

    private void PublishManualFacts()
    {
        ulong floor=_suppressedThrough, generation=0;
        if (_owned is ICpuGfxInput { RequiresGfxProof:true } gfx)
        {
            var proof=gfx.InputProof;
            if(!proof.Matches(ReadWindowsSessionHint(),_published))
            {
                Volatile.Write(ref _manualFacts,null);
                return;
            }
            floor=Math.Max(floor,proof.Floor);
            generation=proof.Generation;
        }
        var facts=_supportsManualInput && !_terminal && _named && _route is {} route && _published>floor &&
            _lastOutput?.MayBeSuppressing!=true ? new ManualFacts(route,_published,floor,_hiddenThrough,generation) : null;
        Volatile.Write(ref _manualFacts,facts);
    }

    public uint WriteManualInput(in NativeManualRequest input)
    {
        lock(_exclusive)
        {
            if(_owned is not IDevSustainManualWriter {HasManualWriter:true} owned)return 0x400;
            if(_route is not {} route || route.TransportEpoch!=input.Transport ||
                route.ShareGeneration!=input.ShareEpoch || route.ShareId!=input.ShareId)return 0x401;
            bool relock=input.Action==(uint)NativeManualAction.Relock;
            if(!relock && (_manualFacts is not {} facts ||
                !NativeManualScope.PaintUsable(input.Painted,facts.Published,facts.SuppressedThrough,facts.HiddenThrough)))return 0x405;
            return owned.WriteInput(in input);
        }
    }
    public ValueTask<EndurancePoll> ReadNextAsync(CancellationToken ct)=>ReadNextAsync(new(true,0),ct);
    public ValueTask<EndurancePoll> ReadNextAsync(EndurancePresentation surface,CancellationToken ct)
    {
        lock(_exclusive)
        {
            ct.ThrowIfCancellationRequested();
            if(_terminal || _owned==null) return ValueTask.FromResult(End());
            // CPU GFX treats a null destination as a hidden view and revokes its input grant.
            // Between reduced-rate paints keep a real slot, but request no pixels on this poll.
            bool skipPaint = surface.Coalescing && !surface.Visible && !surface.RequestsRemotePause &&
                _owned is ICpuGfxInput { RequiresGfxProof: true };
            bool needsSlot = surface.Visible || skipPaint;
            var lease=needsSlot?_buffers.Rent(surface.Accounting,surface.CopyMode):null;
            try
            {
                surface.Accounting?.Poll(surface.CopyMode,lease!=null,needsSlot && lease==null);
                // If hidden locally, there may be one newer complete surface in the
                // bounded native raster even though the desktop now sits still. Allow
                // exactly the newest observed hidden revision, not an older raster
                // and not a previously published or wire-suppressed frame.
                ulong localFloor=surface.Visible && _hiddenThrough>0?_hiddenThrough-1:_hiddenThrough;
                ulong after=Math.Max(Math.Max(localFloor,_suppressedThrough),(ulong)Math.Max(0,surface.LastPainted));
                if(surface.Visible) after=Math.Max(after,_published);
                // This is only a per-call lower bound. Never advance the published or painted sequence here.
                if(skipPaint) after=ulong.MaxValue;
                _startupTiming?.Record(NativeTabConnectStage.FirstNativeRead);
                uint wait=surface.PollWaitMs is >=NativeManualInputController.MinimumPollMs and <=PollWaitMs
                    ? surface.PollWaitMs : PollWaitMs;
                DevSustainReply next;
                if(_control!=null && _owned is IDevSustainOutputNative controlPeer)
                {
                    bool requested=surface.RequestsRemotePause && lease==null && surface.RemoteModeStillCurrent?.Invoke()==true;
                    uint intent=_control.ChooseIntent(requested,surface.IdleProof,_named);
                    var report=
#if NATIVE_RDP_CONNECTION_WORKER
                        controlPeer is NativeRdpWorkerBitmap {MappedRaster:not null} worker
                        ? worker.PollMapped(lease,after,wait,intent) :
#endif
                        controlPeer.PollOutput(lease?.Data,after,wait,intent);
                    next=report.Sustain;
                    if(next.Stop is 1 or 2 or 3 && !_control.Observe(report))return ValueTask.FromResult(End(0x105));
                    if(next.Stop is 1 or 2 or 3)_lastOutput=_control.Read();
                }
                else next=_owned.Poll(lease?.Data,after,wait);
                ct.ThrowIfCancellationRequested();
                if(next.Stop is not (1 or 2 or 3))
                {
                    NativeFrameRoute scope=new(next.Transport,next.ShareEpoch,next.Share,_width,_height);
                    // A real terminal can follow an authoritative named notice before a
                    // complete image. Do not erase that independent fact or infer a paint.
                    bool namedEnd = next.Stop is >=4 and <=20 && next.Notice==1 && next.Reserved==0 && scope.ShareId!=0 &&
                        scope.TransportEpoch!=0 && scope.ShareGeneration is >0 and <=long.MaxValue &&
                        (_route is null || _route==scope);
                    _named |= namedEnd;
                    bool rejectedBitmap = next.Stop==5 && next.ProtocolKind==1 && next.BitmapReason!=0 &&
                        (next.DiagnosticClass==6 && next.DiagnosticPath is 1 or 2 ||
                         next.DiagnosticClass==12 && next.DiagnosticPath is 3 or 4);
                    return ValueTask.FromResult(End(next.Stop==0?0x104:next.Stop) with
                    {
                        GraphicsFailure = namedEnd && (rejectedBitmap || next.Stop is 17 or 18 or 20),
                        Unsupported = !rejectedBitmap && _route is { } live &&
                            next.UnsupportedOn(live.TransportEpoch, live.ShareGeneration, live.ShareId)
                    });
                }
                if(next.Notice is not (0 or 1 or 2 or 5) || (_named && next.Notice!=1) || next.Reserved!=0 ||
                    next.SurfaceSequence<_surface || next.SurfaceSequence>long.MaxValue ||
                    next.AcceptedPdus<_pdus || next.AcceptedPdus>long.MaxValue ||
                    next.LastAcceptedMs<_lastAcceptedMs ||
                    (next.AcceptedPdus==_pdus && next.LastAcceptedMs!=_lastAcceptedMs) ||
                    (next.AcceptedPdus==0 && next.LastAcceptedMs!=0) ||
                    (next.NamedMs!=0 && next.Notice!=1)) return ValueTask.FromResult(End(0x101));
                NativeFrameRoute same=new(next.Transport,next.ShareEpoch,next.Share,_width,_height);
                if(same.ShareId==0 || same.TransportEpoch==0 || same.ShareGeneration is 0 or >long.MaxValue ||
                    (_route is {} prior && same!=prior)) return ValueTask.FromResult(End(0x102));
                _startupTiming?.RecordNativeReceipt(next);
                _route=same;_surface=next.SurfaceSequence;_lastAcceptedMs=next.LastAcceptedMs;
                long newPdus=next.AcceptedPdus>_pdus?(long)next.AcceptedPdus:0;
                _pdus=next.AcceptedPdus;
                _named |= next.Notice==1;
                if(!surface.Visible && !surface.Coalescing) _hiddenThrough=Math.Max(_hiddenThrough,_surface);
                if(_lastOutput?.MayBeSuppressing==true) _suppressedThrough=Math.Max(_suppressedThrough,_surface);

                if(next.Stop!=1)
                {
                    if(next.FrameBytes!=0 || next.PublishedSequence!=0) return ValueTask.FromResult(End(0x103));
                    return ValueTask.FromResult(new EndurancePoll(Attempt,newPdus>0 ? EndurancePollKind.TransportPulse :
                        EndurancePollKind.Waiting,null,_named,newPdus,Output:_lastOutput));
                }
                if(lease==null || next.FrameBytes!=_size || !NativeCompleteFrame.TryDecode(lease.Bytes,out var image))
                    return ValueTask.FromResult(End(0x103));
                if(image.Route.Width!=_width || image.Route.Height!=_height)return ValueTask.FromResult(End(0x106));
                if(image.Route!=same || image.Revision<=_wireRevision || next.PublishedSequence!=_surface ||
                    next.PublishedSequence<=after || !_named)return ValueTask.FromResult(End(0x103));
                _wireRevision=image.Revision;_published=next.PublishedSequence;
                surface.Accounting?.NativeWrite(surface.CopyMode,_size);
                if(_lastOutput?.MayBeSuppressing==true)
                {
                    surface.Accounting?.Drop(surface.CopyMode);
                    return ValueTask.FromResult(new EndurancePoll(Attempt,newPdus>0?EndurancePollKind.TransportPulse:
                        EndurancePollKind.Waiting,null,_named,newPdus,Output:_lastOutput));
                }
                _startupTiming=null;
                var frame=new EnduranceFrame(Attempt,(long)_published,_width,_height,lease!,Header,surface.CopyMode,surface.Accounting);
                lease=null; // sole return right is now owned by the latest-frame queue/presenter.
                return ValueTask.FromResult(new EndurancePoll(Attempt,EndurancePollKind.NewFrame,frame,_named,newPdus,Output:_lastOutput));
            }
            finally {lease?.Dispose();PublishWindowsFacts();PublishManualFacts();}
        }
    }

    private EndurancePoll End(uint stop=0)
    {
        _terminal=true;
        return new(Attempt,EndurancePollKind.Ended,null,_named,0,stop,_lastOutput);
    }

    public ValueTask DisposeAsync()
    {
        // Native call and release cannot race: the one existing lease closes its owned handle only.
        lock(_exclusive)
        {
            _terminal=true;
            Volatile.Write(ref _manualFacts,null);
            Volatile.Write(ref _windowsFacts,null);
            try {_owned?.Dispose();}
            finally
            {
                _owned=null;
                _buffers.Dispose(); // does not scrub outstanding WPF/queue leases until released.
            }
            return ValueTask.CompletedTask;
        }
    }
}
