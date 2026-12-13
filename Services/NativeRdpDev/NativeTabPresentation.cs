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
    bool AutoTransportMaskPreferred=false,bool AutoPauseTargetUnavailable=false)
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
        _ when RemotePauseFailed => "remote-pause-failed",
        _ when WaitingForRemoteFreeze => "remote-pause-verifying",
        (NativeTabFreezeState.Retained, _) => "local-frozen",
        (_, DevActualGraphicsMode.Reduced) => "reduced",
        _ => "normal"
    };

    // Both desktop surfaces display the same mode and the observed transport state.
    internal string DisplayLabel => OverviewState switch
    {
        "restoring" => Auto ? "自动 · 正在恢复刷新" : "正在恢复刷新",
        "rdp-frozen" => Auto ? "自动 · RDP 已暂停" : "RDP 已暂停",
        "remote-pause-requested" => Auto ? "自动 · 已发送停传请求" : "已发送停传请求",
        "waiting-mask" => Auto ? "自动 · 等待远端遮罩" : "等待远端遮罩",
        "waiting-frame" => Auto ? "自动 · 等待唤醒" : "等待首帧",
        "pausing" => Auto ? "自动 · 正在暂停" : "正在暂停",
        "remote-pause-failed" => Auto ? "自动 · 停传请求失败" : "停传请求失败",
        "remote-pause-verifying" => Auto ? "自动 · 等待停传核验" : "等待停传核验",
        "local-frozen" => Auto ? "自动 · 本地已冻结" : "本地已冻结",
        _ when Freeze == NativeTabFreezeState.TimedOut => Auto ? "自动 · 已恢复刷新" : "暂停未完成",
        _ when Auto => "自动 · 刷新中",
        _ when Requested == DevGraphicsMode.Reduced && Effective == DevActualGraphicsMode.Normal => "正在切换降帧",
        "reduced" when Requested == DevGraphicsMode.Normal => "正在恢复正常渲染",
        "reduced" => "降帧",
        _ => "正常"
    };

    private bool Auto => Requested == DevGraphicsMode.Auto;
    private bool RemoteFreezeRequested => Requested == DevGraphicsMode.RemotePause || AutoRemotePauseRequested;

    internal bool RemotePauseFailed => RemoteFreezeRequested && RemoteOutput == DevNativeOutputState.WriteFailed;

    internal bool WaitingForRemoteFreeze => RemotePauseSupported && !Frozen && !Restoring && RemoteFreezeRequested &&
        RemoteOutput != DevNativeOutputState.WriteFailed;

    internal bool SupportsMode(DevGraphicsMode mode) => mode switch
    {
        DevGraphicsMode.Normal => true,
        DevGraphicsMode.Auto => SupportsAuto,
        DevGraphicsMode.Reduced => SupportsLocalModes && SupportsReduced,
        DevGraphicsMode.Hidden => SupportsLocalModes,
        DevGraphicsMode.RemotePause => SupportsLocalModes && RemotePauseSupported,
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
    private bool _autoRemotePause, _backgroundIdle;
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

    // A hidden normal/reduced tab has no local freeze to settle. The worker
    // still needs two fresh, connection-bound idle replies before sending.
    private bool BackgroundCandidate => _visibilityKnown && !_visible && !_retired &&
        _requested is DevGraphicsMode.Normal or DevGraphicsMode.Reduced &&
        !_captureInUse && !MaskCaptureActive && !_concealUnconfirmedMask && RemoteAllowed;

    internal static bool MayPauseBackground(object mount)
    {
        if (!Current.TryGetValue(mount, out var owner)) return false;
        lock (owner._gate) return owner.BackgroundCandidate;
    }

    internal static void SetBackgroundIdle(object mount, bool idle)
    {
        if (!Current.TryGetValue(mount, out var owner)) return;
        lock (owner._gate)
        {
            idle &= owner.BackgroundCandidate;
            if (owner._backgroundIdle == idle) return;
            owner._backgroundIdle = idle;
            owner.UpdateRemoteIntent();
        }
    }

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
        NativeTabCanvasPlan plan;
        lock(_gate)
        {
            if (_retired) return;
            if (_visibilityKnown && _visible == visible)
            {
                if (visible || !SettleFreezeLocked()) return;
            }
            else
            {
                _visibilityKnown=true;
                _visible=visible;
                if (_backgroundIdle)
                {
                    _backgroundIdle=false;
                    UpdateRemoteIntent();
                }
                if (!visible) SettleFreezeLocked();
            }
            plan=CanvasPlan();
        }
        _show(plan);
    }

    private bool MaskCaptureActive => _remoteMaskCapture.Active(Environment.TickCount64);
    private bool WantsFrozen=>!MaskCaptureActive &&
        (IsFreeze(_requested) || _requested==DevGraphicsMode.Auto && !_keepAutoPicture && !_autoFreezeDeclined);
    private static bool IsFreeze(DevGraphicsMode mode)=>mode is DevGraphicsMode.Hidden or DevGraphicsMode.RemotePause;
    private bool Running=>_visible && !_concealUnconfirmedMask && !WantsFrozen;

    private void SetRemoteMaskFrameCapture(long deadline, bool concealUnconfirmed)
    {
        NativeTabCanvasPlan plan;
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
            plan=CanvasPlan();
        }
        _show(plan);
    }
    private void SetAutoProtection(bool keepPicture,bool requestRemotePause)
    {
        NativeTabCanvasPlan plan;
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
            plan=CanvasPlan();
        }
        _show(plan);
    }

    private bool RemoteAllowed=>_remoteOwner &&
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
        _backgroundIdle &= BackgroundCandidate;
        _remoteCurrent=(_backgroundIdle || _requested==DevGraphicsMode.RemotePause ||
            _requested==DevGraphicsMode.Auto && _autoRemotePause && !_keepAutoPicture) ? Current : null;
        bool Current()
        {
            lock(_gate)return !_retired && _remoteEpoch==epoch && (_backgroundIdle ? BackgroundCandidate : _frozen) &&
                !_captureInUse && !MaskCaptureActive && RemoteAllowed;
        }
    }
    // Build the plan under the state lock. Its UI callback can invoke WPF and input handling.
    private NativeTabCanvasPlan CanvasPlan()
    {
        bool capturing = MaskCaptureActive;
        bool canInteract = Running && !capturing;
        return new(_visible && !_frozen && !_concealUnconfirmedMask, _frozen, canInteract,
            canInteract && _requested is DevGraphicsMode.Normal or DevGraphicsMode.Auto,
            CaptureMask:capturing,ConcealUnconfirmedMask:_concealUnconfirmedMask);
    }

    private NativeTabPresentationStatus? Read()
    { lock(_gate)return _retired?null:Status(); }
    private NativeTabPresentationStatus? Set(DevGraphicsMode requested)
    {
        NativeTabCanvasPlan? plan=null;
        NativeTabPresentationStatus status;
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
                if(IsFreeze(requested)) _beforeFreeze=_requested;
                _requested=requested;
                _autoFreezeDeclined=false;
                // Auto protection can be armed while another mode is selected.
                // Its first pending copy needs the same full budget as a manual freeze.
                if(WantsFrozen) _freezeStarted=_time.GetTimestamp();
                UpdateRemoteIntent();
                _reducedSubmitted=false;
                _frozen=false;
                _freezeTimedOut=false;
                SettleFreezeLocked();
                plan=CanvasPlan();
            }
            status=Status();
        }
        if (plan is { } canvas) _show(canvas);
        return status;
    }
    private NativeTabPresentationStatus Status()
    {
        bool remoteRequested = _remoteCurrent?.Invoke() == true;
        var effective = !remoteRequested && _remoteOutput?.MayBeSuppressing == true
            ? DevActualGraphicsMode.AwaitingRemoteResume
            : !_visible || WantsFrozen ? DevActualGraphicsMode.Hidden
            : _requested == DevGraphicsMode.Reduced ? DevActualGraphicsMode.Reduced : DevActualGraphicsMode.Normal;
        return new(_requested,effective,RemoteAllowed,ReducedInterval,_acceptedPdus,_bitmapUpdates,_paintedFrames(),
            WantsFrozen ? !_frozen?NativeTabFreezeState.Settling:
                _paintedRevision()>0?NativeTabFreezeState.Retained:NativeTabFreezeState.WaitingForFirst :
                _freezeTimedOut?NativeTabFreezeState.TimedOut:NativeTabFreezeState.None,_remoteOutput?.State,
            AutoRemotePauseRequested:_requested==DevGraphicsMode.Auto && remoteRequested);
    }

    // Called by the existing UI fit pulse, not the transport/codecs. No
    // extra timer, network message or wait for a fresh remote frame.
    internal void SettleForegroundFreeze()
    {
        NativeTabCanvasPlan plan;
        lock(_gate)
        {
            if(_retired || !SettleFreezeLocked())return;
            plan=CanvasPlan();
        }
        _show(plan);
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
        if(_requested!=DevGraphicsMode.Auto)_requested=_beforeFreeze;
        if(_requested==DevGraphicsMode.Auto)_autoFreezeDeclined=true;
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
                RequestsRemotePause:request,RemoteModeStillCurrent:request?_remoteCurrent:null,
                AllowsAbsentBgi:request && _requested==DevGraphicsMode.Auto);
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

    // The dispatcher records blits without holding either frame-receive lock.
    internal void ObserveBlitAttempt()
    {
        Interlocked.Exchange(ref _lastBlit,_time.GetTimestamp());
        Interlocked.Increment(ref _blitSerial);
    }

    // An invisible host has no fit pulse. Request just one UI settle when its
    // outstanding copy drains, without touching the WPF canvas on the worker.
    internal bool Accept(EndurancePoll next,Func<EnduranceFrame,bool> stageComplete)
    {
        var frame=next.Frame;
        bool wasInFlight;
        lock(_gate)
        {
            if(_retired)return false;
            wasInFlight=_copyInFlight;
            // DevSustainSession reports a cumulative count, or zero on idle polls.
            _acceptedPdus=Math.Max(_acceptedPdus,next.AcceptedPdus);
            if(next.Output is {} output)
            {
                _bitmapUpdates=output.BitmapUpdates;
                _remoteOutput=output;
            }
            if(_frozen || WantsFrozen && !wasInFlight || wasInFlight &&
                (_maskPollDeadline != _remoteMaskCapture.Deadline || _maskPollDeadline != 0 && !MaskCaptureActive) ||
                frame==null || !next.NamedLogin)
            {
                _copyInFlight=false;
                return wasInFlight && !_visible && !_frozen && WantsFrozen;
            }
        }

        // Keep the copy in flight until the presenter accepts it so a freeze can settle
        // on the completed frame. Posting to the Dispatcher does not hold this lock.
        long before=Interlocked.Read(ref _blitSerial);
        bool submitted=false,settle=false;
        try { submitted=stageComplete(frame); }
        finally
        {
            lock(_gate)
            {
                _copyInFlight=false;
                if(submitted && !_retired && _requested==DevGraphicsMode.Reduced && Running)
                {
                    _reducedSubmitted=true;
                    _lastSubmitted=_time.GetTimestamp();
                    _blitsBeforeSubmit=before;
                }
                settle=!_retired && wasInFlight && !_visible && !_frozen && WantsFrozen;
            }
        }
        return settle;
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
