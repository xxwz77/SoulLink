using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum EnduranceSlot { A2, A3 }
internal enum EndurancePhase { Idle, Starting, Running, Stopping, Stopped, Faulted, NotAvailable }
internal enum EndurancePollKind { NewFrame, TransportPulse, Ended, Waiting }
internal readonly record struct EndurancePresentation(bool Visible,long LastPainted,bool Coalescing=false,
    bool RequestsRemotePause=false,DevFreshBgiIdle? IdleProof=null,DevCopyMode CopyMode=DevCopyMode.Normal,
    DevCopyAccounting? Accounting=null,Func<bool>? RemoteModeStillCurrent=null,bool AllowsAbsentBgi=false,
    uint PollWaitMs=0);

// Optional exact trusted app authority. The currently installed first-party test process
// DOES NOT implement it; missing evidence or any exception may not authorize suppression.
internal interface IDevEnduranceTrustedIdle
{
    DevFreshBgiIdle? ReadExactCurrentIdle(EnduranceAttempt requested);
}

internal sealed record EnduranceAttempt(EnduranceSlot Slot,Guid Id)
{
    public override string ToString()=>nameof(EnduranceAttempt);
}

// One closed, per-invocation diagnostic; never carry paths, account data, or exception text.
internal enum DevReviewOutcome
{
    Unexpected, Passed, ProfileUnavailable, ProfileChanged, GeometryUnavailable,
    ModuleUnverified, ListenerIdentityUnverified, Superseded, Undifferentiated
}

internal interface IDevEnduranceReviewDetails : IDevEnduranceReview
{
    Task<DevReviewOutcome> ReviewDetailsWithoutConnectingAsync();
}

internal interface IDevEnduranceReview
{
    Task<bool> ReviewWithoutConnectingAsync();
    void RevokeReview();
}

internal interface IDevEnduranceRuntime
{
    // Only a reviewed, first-party adapter for the exact account can return true.
    // No profile, credential, socket or scheduler may be touched by this check.
    bool CanStart(EnduranceSlot slot);
    // On start the host uses its own existing protected DEV credential continuation.
    // No credential, server address, retry policy or writable config is passed by this test surface.
    Task<IDevEnduranceSession?> StartAuthorizedAsync(EnduranceAttempt requested,CancellationToken ct);
}

internal interface IDevEnduranceSession : IAsyncDisposable
{
    EnduranceAttempt Attempt { get; }
    // Must be cancellable and foreground attached to this exact retained native session.
    // No repeated one-shot-read polling. Only new, verified source frames may use NewFrame.
    ValueTask<EndurancePoll> ReadNextAsync(CancellationToken ct);
    ValueTask<EndurancePoll> ReadNextAsync(EndurancePresentation presentation,CancellationToken ct)=>ReadNextAsync(ct);
}

internal sealed record EndurancePoll(EnduranceAttempt Attempt,EndurancePollKind Kind,EnduranceFrame? Frame=null,
    bool NamedLogin=false,long AcceptedPdus=0,uint Stop=0,DevNativeOutputStatus? Output=null)
{
    internal bool GraphicsFailure { get; init; }
    internal bool Unsupported { get; init; }
    public override string ToString()=>nameof(EndurancePoll);
}

// The input array is owned by this frame. No copied pixels, desktop identifiers,
// account credentials, target strings or other private data are ever logged.
internal sealed class EnduranceFrame : IDisposable
{
    private byte[]? _pixels;
    private DevSustainFrameBuffers.Lease? _borrowed;
    private readonly DevCopyAccounting? _copies;
    private readonly DevCopyMode _copyMode;
    internal readonly int SourceOffset;
    internal EnduranceAttempt Attempt {get;}
    internal long Revision {get;}
    internal int Width {get;}
    internal int Height {get;}
    internal EnduranceFrame(EnduranceAttempt attempt,long revision,int width,int height,byte[] pixels)
    {
        Attempt=attempt;Revision=revision;Width=width;Height=height;_pixels=pixels;
    }
    internal bool IsBounded => Width is >0 and <=4096 && Height is >0 and <=4096 &&
        (long)Width*Height<=8_388_608 && Revision>0 && SourceOffset is 0 or 48 &&
        Packet.Length==SourceOffset+(long)Width*Height*4;
    internal EnduranceFrame(EnduranceAttempt attempt,long revision,int width,int height,DevSustainFrameBuffers.Lease own,
        int offset,DevCopyMode mode,DevCopyAccounting? counters)
    {
        Attempt=attempt;Revision=revision;Width=width;Height=height;_borrowed=own;
        SourceOffset=offset;_copies=counters;_copyMode=mode;
    }
    internal ReadOnlySpan<byte> Packet=>_borrowed is {} lease ? lease.Bytes : _pixels;
    internal DevSustainFrameBuffers.Lease? TakeLease()=>Interlocked.Exchange(ref _borrowed,null);
    internal void CountDrop()=>_copies?.Drop(_copyMode);
    internal void CountWpfWrite()=>_copies?.WpfWrite(_copyMode,checked(Width*Height*4));
    internal DevNewDecodedPresentation? MetricsPermit {get;set;}
    public override string ToString()=>nameof(EnduranceFrame);
    public void Dispose()
    {
        if(Interlocked.Exchange(ref _pixels,null) is {} legacy)Array.Clear(legacy);
        Interlocked.Exchange(ref _borrowed,null)?.Dispose();
    }
}

internal readonly record struct EnduranceSnapshot(EndurancePhase Phase,TimeSpan? Duration,
    TimeSpan? LastFrameAge,TimeSpan? LastPaintAge,TimeSpan? LastTransportPulseAge,
    long FramesReceived,long FramesPainted,long PendingFramesDropped,long InvalidOrStaleFrames,
    bool PendingFrame,RdpMetricsSnapshot? Metrics,uint ExactStop,DevGraphicsMode RequestedMode,
    DevGraphicsDecision Graphics,DevNativeOutputStatus? Output);

internal sealed class DevEnduranceController(EnduranceSlot slot,IDevEnduranceRuntime runtime,TimeProvider time)
{
    private readonly object _gate=new();
    private EndurancePhase _phase=EndurancePhase.Idle;
    private EnduranceAttempt? _attempt;
    private CancellationTokenSource? _lifetime;
    private Task? _generation;
    private EnduranceFrame? _latest;
    private long? _started,_finished,_lastFrame,_lastPaint,_lastPulse;
    private long _revision,_lastPaintedRevision,_received,_painted,_dropped,_invalid;
    private bool _visible=true;
    private DevGraphicsMode _mode;
    private long _presentationEpoch;
    private long? _lastReducedDelivery;
    // No production mode in this slice invents BGI idle or a peer's negotiated capability.
    private DevNativeOutputStatus? _output;
    private DevFreshBgiIdle? _idle;
    private DevCopyAccounting? _copyAccounting;
    private DevRdpRasterSize? _lastCompleteRaster;
    internal DevRdpRasterSize? ReadLatestCompleteRaster(){lock(_gate){return _lastCompleteRaster;}}
    private static readonly DevGraphicsFacts NoRemoteFacts=new(DevBgiVisualState.Unknown,DevRemoteOutput.Unsupported,false,false);
    private DevRdpAcceptanceClock? _metrics;
    private uint _exactStop;

    internal bool CanStart
    {
        get
        {
            lock(_gate)
            {
                if(_generation is {IsCompleted:false}) return false;
                try{return runtime.CanStart(slot);}catch{return false;}
            }
        }
    }

    // Only an explicit start is accepted. Each controller has one mutually exclusive generation.
    internal bool Start()
    {
        lock(_gate)
        {
            if(_generation is {IsCompleted:false}) return false;
            bool available;
            try{available=runtime.CanStart(slot);}catch{available=false;}
            if(!available){_phase=EndurancePhase.NotAvailable;return false;}
            var attempt=new EnduranceAttempt(slot,Guid.NewGuid());
            var cts=new CancellationTokenSource();
            _latest?.Dispose();_latest=null;
            _attempt=attempt;_lifetime=cts;_phase=EndurancePhase.Starting;
            _exactStop=0;_presentationEpoch++;_lastReducedDelivery=null;_output=null;_idle=null;_copyAccounting=new();_lastCompleteRaster=null;
            _metrics=new(slot==EnduranceSlot.A2?RdpAcceptanceSlot.A2:RdpAcceptanceSlot.A3,attempt.Id,time);
            _started=_finished=_lastFrame=_lastPaint=_lastPulse=null;
            _revision=_lastPaintedRevision=_received=_painted=_dropped=_invalid=0;
            _generation=Task.Run(()=>RunAsync(attempt,cts));
            return true;
        }
    }

    // Does not abort other controllers or dispose an unverified or returned foreign handle.
    // If a lower layer ignores cancellation, this generation remains Stopping and cannot be restarted.
    internal async Task<bool> StopAsync(TimeSpan wait,CancellationToken callerCancellation=default)
    {
        Task? task;
        CancellationTokenSource? cts;
        lock(_gate)
        {
            task=_generation;cts=_lifetime;
            if(task is null || task.IsCompleted) return true;
            _phase=EndurancePhase.Stopping;
            _latest?.Dispose();_latest=null;
        }
        try {cts?.Cancel();} catch(ObjectDisposedException){}
        try {await task.WaitAsync(wait,callerCancellation).ConfigureAwait(false);return true;}
        catch(TimeoutException){return false;}
        catch(OperationCanceledException) when(callerCancellation.IsCancellationRequested){return false;}
    }

    internal EnduranceSnapshot Read()
    {
        lock(_gate)
        {
            var now=time.GetTimestamp();
            TimeSpan? Age(long? then)=>then is {} started ? time.GetElapsedTime(started,now) : null;
            TimeSpan? duration=_started is {} start?time.GetElapsedTime(start,_finished??now):null;
            return new(_phase,duration,Age(_lastFrame),Age(_lastPaint),Age(_lastPulse),
                _received,_painted,_dropped,_invalid,_latest!=null,_metrics?.Read(),_exactStop,_mode,Decide(now),_output);
        }
    }

    internal DevCopyCounts CopiesFor(DevCopyMode mode)
    {
        lock(_gate){return _copyAccounting?.Read(mode)??default;}
    }

    // The single UI consumer owns the latest written buffer until it has rendered it.
    // Never queue one Dispatcher operation per native update.
    internal EnduranceFrame? TakeLatest()
    {
        lock(_gate)
        {
            if(_phase!=EndurancePhase.Running || Decide(time.GetTimestamp()).Actual is
                not (DevActualGraphicsMode.Normal or DevActualGraphicsMode.Reduced)) return null;
            var output=_latest;_latest=null;
            if(output?.MetricsPermit!=null && _metrics?.ArmForWpf(output.MetricsPermit)!=true)
            {output.Dispose();return null;}
            return output;
        }
    }

    internal void SetVisible(bool visible)
    {
        lock(_gate)
        {
            if(_visible==visible)return;
            _visible=visible;_presentationEpoch++;
            if(!visible)DiscardLatest();
        }
    }

    internal bool SetGraphicsMode(DevGraphicsMode next)
    {
        if(!Enum.IsDefined(next))return false;
        lock(_gate)
        {
            if(_mode==next)return false;
            _mode=next;_presentationEpoch++;_lastReducedDelivery=null;
            // A queued frame from before a mode transition cannot prove a fresh frame.
            DiscardLatest();
            return true;
        }
    }

    private DevGraphicsDecision Decide(long now)
    {
        var facts=NoRemoteFacts;
        if(_output is {} state && state.Capabilities.HasFlag(DevNativeOutputCapability.Suppress))
        {
            var idle=_idle is {ProvenIdle:true} eligible && eligible.Owner==_attempt &&
                time.GetElapsedTime(eligible.ObservationTick,now) is {} age && age>=TimeSpan.Zero &&
                age<=TimeSpan.FromMilliseconds(350);
            facts=new(idle?DevBgiVisualState.Idle:DevBgiVisualState.Unknown,
                state.MayBeSuppressing?DevRemoteOutput.Unconfirmed:DevRemoteOutput.Running,true,state.MayBeSuppressing);
        }
        return DevGraphicsModePolicy.Decide(_mode,_visible,
            _lastReducedDelivery is not {} last || time.GetElapsedTime(last,now)>=DevGraphicsModePolicy.ReducedInterval,facts);
    }

    private void DiscardLatest()
    {
        if(_latest is {} discarded){_dropped++;discarded.CountDrop();discarded.Dispose();_latest=null;}
    }

    internal void AbandonPaint(EnduranceFrame? frame)
    {
        lock(_gate){if(frame?.Attempt==_attempt)_metrics?.AbandonWpf(frame?.MetricsPermit);}
    }

    internal bool NotePainted(EnduranceFrame frame)
    {
        lock(_gate)
        {
            if(_phase!=EndurancePhase.Running || _attempt!=frame.Attempt || Decide(time.GetTimestamp()).Actual is
                not (DevActualGraphicsMode.Normal or DevActualGraphicsMode.Reduced) ||
                frame.Revision<=_lastPaintedRevision || frame.Revision>_revision) return false;
            if(frame.MetricsPermit!=null && _metrics?.ObserveActualNewWpfPaint(frame.MetricsPermit,true)!=true)
                return false;
            _lastPaintedRevision=frame.Revision;_painted++;_lastPaint=time.GetTimestamp();return true;
        }
    }

    private async Task RunAsync(EnduranceAttempt attempt,CancellationTokenSource owner)
    {
        IDevEnduranceSession? owned=null;
        var final=EndurancePhase.Stopped;
        try
        {
            owner.Token.ThrowIfCancellationRequested();
            var acquired=await runtime.StartAuthorizedAsync(attempt,owner.Token).ConfigureAwait(false);
            if(acquired is null){final=EndurancePhase.Faulted;return;}
            // The other slot may already own this handle. It is not ours to close on mismatch.
            if(acquired.Attempt!=attempt){final=EndurancePhase.Faulted;return;}
            owned=acquired;
            owner.Token.ThrowIfCancellationRequested();
            lock(_gate)
            {
                if(_attempt!=attempt || _phase!=EndurancePhase.Starting)return;
                _started=time.GetTimestamp();_phase=EndurancePhase.Running;
            }
            while(!owner.IsCancellationRequested)
            {
                EndurancePresentation presentation;
                long epoch;
                lock(_gate)
                {
                    var graphics=Decide(time.GetTimestamp());
                    DevCopyMode copyMode=graphics.Actual switch
                    {
                        DevActualGraphicsMode.Normal=>DevCopyMode.Normal,
                        DevActualGraphicsMode.Reduced=>DevCopyMode.Reduced,
                        DevActualGraphicsMode.RemotePaused=>DevCopyMode.VerifiedRemotePaused,
                        _ when _mode==DevGraphicsMode.RemotePause=>DevCopyMode.RemotePending,
                        _=>DevCopyMode.Hidden
                    };
                    presentation=new(graphics.Drain==DevGraphicsDrain.Present,_lastPaintedRevision,
                        graphics.Drain==DevGraphicsDrain.Coalesce,_mode==DevGraphicsMode.RemotePause,
                        CopyMode:copyMode,Accounting:_copyAccounting);
                    epoch=_presentationEpoch;
                }
                if(presentation.RequestsRemotePause && runtime is IDevEnduranceTrustedIdle trusted)
                {
                    try
                    {
                        bool Current()
                        {
                            lock(_gate)
                                return !owner.IsCancellationRequested && _attempt==attempt && _presentationEpoch==epoch &&
                                    _phase==EndurancePhase.Running && _mode==DevGraphicsMode.RemotePause;
                        }
                        presentation=presentation with{IdleProof=trusted.ReadExactCurrentIdle(attempt),RemoteModeStillCurrent=Current};
                    }
                    catch(Exception){ /* inability to prove current idle never pauses the remote peer */ }
                }
                lock(_gate){_idle=presentation.IdleProof;}
                var evt=await owned.ReadNextAsync(presentation,owner.Token).ConfigureAwait(false);
                if(owner.IsCancellationRequested){ReleaseIfOwned(evt,attempt);break;}
                if(evt.Attempt!=attempt){CountInvalid();continue;}
                lock(_gate)
                {
                    if(evt.AcceptedPdus>0 && _metrics?.ObserveAcceptedTransport(attempt.Id,evt.AcceptedPdus)==true)
                        _lastPulse=time.GetTimestamp();
                    if(evt.NamedLogin)_metrics?.ObserveVerifiedNamedLogin(attempt.Id,true);
                    if(evt.Output is {} output)_output=output;
                }
                if(evt.Kind==EndurancePollKind.Ended)
                {
                    lock(_gate){_exactStop=evt.Stop;}
                    if(evt.Stop!=0)final=EndurancePhase.Faulted;
                    ReleaseIfOwned(evt,attempt);break;
                }
                if(evt.Kind is EndurancePollKind.TransportPulse or EndurancePollKind.Waiting && evt.Frame==null)
                {
                    // No proof of a new wire PDU on an idle or bounded-budget read.
                }
                else if(evt.Kind==EndurancePollKind.NewFrame && evt.Frame is {} frame && frame.Attempt==attempt)
                {
                    Publish(frame,evt.NamedLogin,epoch);
                }
                else {ReleaseIfOwned(evt,attempt);CountInvalid();}
                // A pathological ready-without-I/O runtime cannot spin this UI user task hot.
                await Task.Delay(TimeSpan.FromMilliseconds(5),owner.Token).ConfigureAwait(false);
            }
        }
        catch(OperationCanceledException) when(owner.IsCancellationRequested){}
        catch(Exception){final=EndurancePhase.Faulted;}
        finally
        {
            if(owned!=null)
            {
                try {await owned.DisposeAsync().ConfigureAwait(false);}
                catch(Exception){if(!owner.IsCancellationRequested)final=EndurancePhase.Faulted;}
            }
            lock(_gate)
            {
                if(_attempt==attempt)
                {
                    _latest?.Dispose();_latest=null;
                    _finished=time.GetTimestamp();_metrics?.Complete(attempt.Id);
                    _phase=owner.IsCancellationRequested ? EndurancePhase.Stopped : final;
                    _lifetime=null;_attempt=null;
                }
            }
            owner.Dispose();
        }
    }

    private static void ReleaseIfOwned(EndurancePoll evt,EnduranceAttempt attempt)
    {
        if(evt.Attempt==attempt && evt.Frame is {} frame && frame.Attempt==attempt) frame.Dispose();
    }

    private void CountInvalid(){lock(_gate){_invalid++;}}
    private void Publish(EnduranceFrame frame,bool named,long acceptedEpoch)
    {
        EnduranceFrame? drop=null;
        lock(_gate)
        {
            if(_phase!=EndurancePhase.Running || _attempt!=frame.Attempt || !frame.IsBounded ||
                frame.Revision<=_revision)
            {
                _invalid++;drop=frame;
            }
            else
            {
                _revision=frame.Revision;_lastFrame=time.GetTimestamp();_received++;
                _lastCompleteRaster=DevRdpRasterSize.Observed(frame.Width,frame.Height);
                if(acceptedEpoch!=_presentationEpoch || Decide(_lastFrame.Value).Actual is
                    not (DevActualGraphicsMode.Normal or DevActualGraphicsMode.Reduced))
                {_dropped++;drop=frame;}
                else if(_mode==DevGraphicsMode.Reduced && _lastReducedDelivery is {} previous &&
                    time.GetElapsedTime(previous,_lastFrame.Value)<DevGraphicsModePolicy.ReducedInterval)
                {_dropped++;drop=frame;}
                else
                {
                    if(_mode==DevGraphicsMode.Reduced)_lastReducedDelivery=_lastFrame;
                    if(named)frame.MetricsPermit=_metrics?.ObserveDecodedSurface(frame.Attempt.Id,frame.Revision,true,true);
                    drop=_latest;if(drop!=null)_dropped++;
                    _latest=frame;
                }
            }
        }
        if(drop!=null){drop.CountDrop();drop.Dispose();}
    }
}

internal sealed class EnduranceRuntimeUnavailable : IDevEnduranceRuntime
{
    public bool CanStart(EnduranceSlot slot)=>false;
    public Task<IDevEnduranceSession?> StartAuthorizedAsync(EnduranceAttempt requested,CancellationToken ct)=>
        Task.FromResult<IDevEnduranceSession?>(null);
}
