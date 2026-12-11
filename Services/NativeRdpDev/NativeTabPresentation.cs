using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SoulLink.Services;

// Local canvas and explicit remote-output intent; proof and wire control live with the connection.
internal enum NativeTabFreezeState { None, Settling, Retained, WaitingForFirst, TimedOut, Resuming, AwaitingMaskFrame }
internal readonly record struct NativeTabCanvasPlan(bool Draw,bool Freeze,bool Manual,bool CoalesceBitmaps=false,
    bool CaptureMask=false,bool ConcealUnconfirmedMask=false);
internal readonly record struct NativeTabPresentationStatus(DevGraphicsMode Requested, DevActualGraphicsMode Effective,
    bool RemotePauseSupported, TimeSpan ReducedInterval, long AcceptedPdus, ulong? BitmapUpdates, long PaintedFrames,
    NativeTabFreezeState Freeze, DevNativeOutputState? RemoteOutput=null, bool SupportsLocalModes=true,bool SupportsAuto=true,
    bool SupportsReduced=true,RdpAutoBgiStatus AutoBgi=default,bool AutoRemotePauseRequested=false,
    bool AutoTransportMaskPreferred=false)
{
    private bool Restoring => Freeze == NativeTabFreezeState.Resuming ||
        Effective == DevActualGraphicsMode.AwaitingRemoteResume || RemoteOutput == DevNativeOutputState.ResumeWritten;

    // The connection publishes SuppressWritten after a validated write on this share.
    // Local retention and automatic pause intent change independently of that wire state.
    internal bool Frozen => !Restoring && (RemoteOutput == DevNativeOutputState.SuppressWritten ||
        Effective == DevActualGraphicsMode.RemotePaused);

    internal string OverviewState => (Freeze, Effective) switch
    {
        _ when Restoring => "restoring",
        _ when Effective == DevActualGraphicsMode.RemotePaused => "rdp-frozen",
        _ when RemoteOutput == DevNativeOutputState.SuppressWritten => "remote-pause-requested",
        (NativeTabFreezeState.AwaitingMaskFrame, _) => "waiting-mask",
        (NativeTabFreezeState.WaitingForFirst, _) => "waiting-frame",
        (NativeTabFreezeState.Settling, _) => "pausing",
        (NativeTabFreezeState.Retained, _) => "local-frozen",
        (_, DevActualGraphicsMode.Reduced) => "reduced",
        _ => "normal"
    };

    internal bool WaitingForRemoteFreeze => RemotePauseSupported && !Frozen && !Restoring &&
        (Requested == DevGraphicsMode.RemotePause || AutoRemotePauseRequested) &&
        RemoteOutput != DevNativeOutputState.WriteFailed;

    internal bool SupportsMode(DevGraphicsMode mode) => mode switch
    {
        DevGraphicsMode.Normal => true,
        DevGraphicsMode.Auto => SupportsAuto,
        DevGraphicsMode.Reduced => SupportsLocalModes && SupportsReduced,
        DevGraphicsMode.Hidden => SupportsLocalModes,
        DevGraphicsMode.RemotePause => SupportsLocalModes && RemotePauseSupported && ExperimentalModule.Enabled,
        _ => false
    };
}

internal sealed class NativeTabPresentation : IDisposable
{
    private static readonly ConditionalWeakTable<object,NativeTabPresentation> Current = new();
    private static readonly TimeSpan ReducedInterval=DevGraphicsModePolicy.ReducedInterval;
    private static readonly TimeSpan FreezeBudget=TimeSpan.FromMilliseconds(750);
    private readonly object _gate=new();
    private readonly object _mount;
    private readonly Action<NativeTabCanvasPlan> _show;
    private readonly Func<long> _paintedRevision,_paintedFrames;
    private readonly Func<bool> _paintQueued;
    private readonly TimeProvider _time;
    private bool _remoteOwner;
    private bool _visible,_retired,_reducedSubmitted,_copyInFlight,_frozen,_freezeTimedOut,_autoFreezeDeclined,_keepAutoPicture=true;
    private readonly NativeRemoteMaskFrameCadence _remoteMaskCapture = new();
    private bool _concealUnconfirmedMask, _visibilityKnown;
    private long _maskPollDeadline;
    private bool _autoRemotePause;
    private DevGraphicsMode _requested,_beforeFreeze;
    private long _freezeStarted;
    private long _acceptedPdus;
    private ulong? _bitmapUpdates;
    private DevNativeOutputStatus? _remoteOutput;
    private long _remoteEpoch;
    private Func<bool>? _remoteCurrent;
    private long _lastSubmitted;
    private long _lastBlit;
    private long _blitSerial,_blitsBeforeSubmit;

    internal NativeTabPresentation(object mount,Action<NativeTabCanvasPlan> show,Func<long> paintedRevision,
        Func<long> paintedFrames,Func<bool> paintQueued,TimeProvider? time=null,bool remoteOwner=false)
    {
        (_mount,_show,_paintedRevision,_paintedFrames,_paintQueued,_time)=
            (mount,show,paintedRevision,paintedFrames,paintQueued,time??TimeProvider.System);
        _remoteOwner=remoteOwner;
        Current.Add(mount,this);
    }

    // Exact mount ownership, removed before disposed pixels are reused.
    internal static NativeTabPresentationStatus? TryRead(object mount)=>
        Current.TryGetValue(mount,out var owner)?owner.Read():null;
    internal static NativeTabPresentationStatus? TrySet(object mount,DevGraphicsMode requested)=>
        Current.TryGetValue(mount,out var owner)?owner.Set(requested):null;
    internal static void SetAutoProtection(object mount,bool keepPicture,bool requestRemotePause=false)
    {
        if(Current.TryGetValue(mount,out var owner))owner.SetAutoProtection(keepPicture, requestRemotePause);
    }

    internal static void SetRemoteMaskFrameCapture(object mount, long deadline, bool concealUnconfirmed)
    {
        if (Current.TryGetValue(mount, out var owner)) owner.SetRemoteMaskFrameCapture(deadline, concealUnconfirmed);
    }

    internal static void SetViewportVisible(object mount, bool visible)
    {
        if (Current.TryGetValue(mount, out var owner)) owner.SetViewportVisible(visible);
    }

    private bool _captureInUse;

    internal static void SetCaptureInUse(object mount, bool active)
    {
        if (!Current.TryGetValue(mount, out var owner)) return;
        lock (owner._gate)
        {
            if (owner._retired || owner._captureInUse == active) return;
            owner._captureInUse = active;
            owner.UpdateRemoteIntent();
        }
    }

    internal void SetViewportVisible(bool visible)
    {
        lock(_gate)
        {
            if (_retired) return;
            if (_visibilityKnown && _visible == visible)
            {
                if (!visible && SettleFreezeLocked()) Apply();
                return;
            }
            _visibilityKnown=true;
            _visible=visible;
            if (!visible) SettleFreezeLocked();
            Apply();
        }
    }

    private bool MaskCaptureActive => _remoteMaskCapture.Active(Environment.TickCount64);
    private bool WantsFrozen=>!MaskCaptureActive &&
        (IsFreeze(_requested) || _requested==DevGraphicsMode.Auto && !_keepAutoPicture && !_autoFreezeDeclined);
    private static bool IsFreeze(DevGraphicsMode mode)=>mode is DevGraphicsMode.Hidden or DevGraphicsMode.RemotePause;
    private bool Running=>_visible && !_concealUnconfirmedMask && !WantsFrozen;

    private void SetRemoteMaskFrameCapture(long deadline, bool concealUnconfirmed)
    {
        lock (_gate)
        {
            long previous = _remoteMaskCapture.Deadline;
            if (_retired || previous == deadline && _concealUnconfirmedMask == concealUnconfirmed) return;
            _remoteMaskCapture.Set(deadline);
            _concealUnconfirmedMask = concealUnconfirmed;
            long now = Environment.TickCount64;
            if (deadline == 0 && previous != 0 || deadline > now && previous <= now)
            {
                _freezeStarted = _time.GetTimestamp();
                _frozen = false;
            }
            SettleFreezeLocked();
            Apply();
        }
    }
    private void SetAutoProtection(bool keepPicture,bool requestRemotePause)
    {
        lock(_gate)
        {
            bool keepChanged=_keepAutoPicture!=keepPicture;
            if(_retired || !keepChanged && _autoRemotePause==requestRemotePause)return;
            bool wasFrozen=WantsFrozen;
            _keepAutoPicture=keepPicture;
            _autoRemotePause=requestRemotePause;
            if(_requested!=DevGraphicsMode.Auto)return;
            UpdateRemoteIntent();
            if(!keepChanged)return;
            _autoFreezeDeclined=false;
            _freezeTimedOut=false;
            if(wasFrozen==WantsFrozen)return;
            _freezeStarted=_time.GetTimestamp();
            _frozen=false;
            SettleFreezeLocked();
            Apply();
        }
    }

    private bool RemoteAllowed=>_remoteOwner && ExperimentalModule.Enabled &&
        _remoteOutput is {} output && output.Capabilities.HasFlag(DevNativeOutputCapability.Suppress);

    internal void SetVerifiedRemoteOwner(bool verified)
    {
        lock(_gate)
        {
            if(_retired || _remoteOwner==verified)return;
            _remoteOwner=verified;
            UpdateRemoteIntent();
        }
    }

    private void UpdateRemoteIntent()
    {
        long epoch=++_remoteEpoch;
        _remoteCurrent=(_requested==DevGraphicsMode.RemotePause ||
            _requested==DevGraphicsMode.Auto && _autoRemotePause && !_keepAutoPicture) ? Current : null;
        bool Current()
        {
            lock(_gate)return !_retired && _remoteEpoch==epoch && _frozen &&
                !_captureInUse && !MaskCaptureActive && RemoteAllowed;
        }
    }
    private void Apply()
    {
        bool capturing = MaskCaptureActive;
        bool canInteract = Running && !capturing;
        _show(new(_visible && !_frozen && !_concealUnconfirmedMask, _frozen, canInteract,
            canInteract && _requested is DevGraphicsMode.Normal or DevGraphicsMode.Auto,
            CaptureMask:capturing,ConcealUnconfirmedMask:_concealUnconfirmedMask));
    }

    private NativeTabPresentationStatus? Read()
    { lock(_gate)return _retired?null:Status(); }
    private NativeTabPresentationStatus? Set(DevGraphicsMode requested)
    {
        lock(_gate)
        {
            if(_retired)return null;
            if(requested is not (DevGraphicsMode.Normal or DevGraphicsMode.Reduced or DevGraphicsMode.Hidden or DevGraphicsMode.RemotePause or DevGraphicsMode.Auto)
                || requested==DevGraphicsMode.RemotePause && !RemoteAllowed)return Status();
            if(_requested!=requested || _freezeTimedOut)
            {
                if(IsFreeze(requested) && IsFreeze(_requested) && !_freezeTimedOut)
                {
                    _requested=requested;
                    UpdateRemoteIntent();
                    return Status();
                }
                if(IsFreeze(requested))
                {
                    _beforeFreeze=_requested;
                    _freezeStarted=_time.GetTimestamp();
                }
                _requested=requested;
                _autoFreezeDeclined=false;
                UpdateRemoteIntent();
                _reducedSubmitted=false;
                _frozen=false;
                _freezeTimedOut=false;
                SettleFreezeLocked();
                Apply();
            }
            return Status();
        }
    }
    private NativeTabPresentationStatus Status()=>new(_requested,
        !_visible || WantsFrozen?DevActualGraphicsMode.Hidden:
            _remoteOutput?.MayBeSuppressing==true?DevActualGraphicsMode.AwaitingRemoteResume:
            _requested==DevGraphicsMode.Reduced?DevActualGraphicsMode.Reduced:DevActualGraphicsMode.Normal,
        RemoteAllowed,ReducedInterval,_acceptedPdus,_bitmapUpdates,_paintedFrames(),
        WantsFrozen ? !_frozen?NativeTabFreezeState.Settling:
            _paintedRevision()>0?NativeTabFreezeState.Retained:NativeTabFreezeState.WaitingForFirst :
            _freezeTimedOut?NativeTabFreezeState.TimedOut:NativeTabFreezeState.None,_remoteOutput?.State,
        AutoRemotePauseRequested:_requested==DevGraphicsMode.Auto && _remoteCurrent?.Invoke()==true);

    // Called by the existing UI fit pulse, not the transport/codecs. No
    // extra timer, network message or wait for a fresh remote frame.
    internal void SettleForegroundFreeze()
    {
        lock(_gate)
        {
            if(_retired || !SettleFreezeLocked())return;
            Apply();
        }
    }

    private bool SettleFreezeLocked()
    {
        if(!WantsFrozen || _frozen)return false;
        // An occluded viewport cannot paint a queued frame. Keep its already
        // displayed front and settle after the outstanding copy drains.
        if (!_copyInFlight && (!_visible || !_paintQueued()))
        {
            _frozen=true;
            return true;
        }
        if(_time.GetElapsedTime(_freezeStarted)>=FreezeBudget)
        {
            CancelPending(true);
            return true;
        }
        return false;
    }

    // Loss of visibility or deadline aborts only a still-pending transition,
    // not a completed freeze. Do not lose the unpainted frame that the
    // native single-cache has already advanced past.
    private void CancelPending(bool timedOut)
    {
        if(_requested==DevGraphicsMode.Auto)_autoFreezeDeclined=true;
        else _requested=_beforeFreeze;
        UpdateRemoteIntent();
        _frozen=false;
        _reducedSubmitted=false;
        _freezeTimedOut=timedOut;
    }

    internal EndurancePresentation PlanPoll()
    {
        lock(_gate)
        {
            long now=Environment.TickCount64;
            bool visible=!_retired && Running;
            bool coalescing=visible && _requested==DevGraphicsMode.Reduced && !ReducedDue();
            _copyInFlight=visible && !coalescing;
            long deadline=_remoteMaskCapture.Deadline;
            _maskPollDeadline=deadline;
            if (!_retired && deadline>now && (_copyInFlight || !visible && _remoteMaskCapture.TrySample(now)))
                _copyInFlight=true;
            // No buffer during Freeze or the transition. Background intake
            // updates the single current native raster without queuing frames.
            bool request=_remoteCurrent?.Invoke()==true;
            return new(_copyInFlight,_paintedRevision(),Coalescing:coalescing,
                RequestsRemotePause:request,RemoteModeStillCurrent:request?_remoteCurrent:null);
        }
    }

    private bool ReducedDue()
    {
        if(!_reducedSubmitted)return true;
        long now=_time.GetTimestamp();
        if(_time.GetElapsedTime(_lastSubmitted,now)<ReducedInterval)return false;
        return Interlocked.Read(ref _blitSerial)!=_blitsBeforeSubmit &&
            _time.GetElapsedTime(Interlocked.Read(ref _lastBlit),now)>=ReducedInterval;
    }

    // Lock-free: the caller is behind the presenter's own queue lock.
    internal void ObserveBlitAttempt()
    {
        Interlocked.Exchange(ref _lastBlit,_time.GetTimestamp());
        Interlocked.Increment(ref _blitSerial);
    }

    internal void Accept(EndurancePoll next,Func<EnduranceFrame,bool> stageComplete)
    {
        lock(_gate)
        {
            if(_retired)return;
            bool wasInFlight=_copyInFlight;
            _copyInFlight=false;
            if(next.AcceptedPdus>0)
                _acceptedPdus+=Math.Min(long.MaxValue-_acceptedPdus,next.AcceptedPdus);
            if(next.Output is {} output)
            {
                _bitmapUpdates=output.BitmapUpdates;
                _remoteOutput=output;
            }
            if(_frozen || WantsFrozen && !wasInFlight || wasInFlight &&
                (_maskPollDeadline != _remoteMaskCapture.Deadline || _maskPollDeadline != 0 && !MaskCaptureActive)) return;
            long before=Interlocked.Read(ref _blitSerial);
            if(next.Frame is not {} frame || !next.NamedLogin || !stageComplete(frame))return;
            if(_requested==DevGraphicsMode.Reduced && Running)
            {
                _reducedSubmitted=true;
                _lastSubmitted=_time.GetTimestamp();
                _blitsBeforeSubmit=before;
            }
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            if(_retired)return;
            _retired=true;
            _copyInFlight=false;
            Current.Remove(_mount);
        }
    }
}
