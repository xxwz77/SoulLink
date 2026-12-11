using System;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

// Pinned native ABI: v1..v3 first-shot, v1 sustain (128 bytes), and v1 output
// (176 bytes) are different paths. A native handle may choose exactly one path.
[Flags]
internal enum DevNativeOutputCapability : uint { None=0, Suppress=1, RefreshRect=2 }
internal enum DevNativeOutputState : uint
{
    Allowing=0,Unsupported=1,WaitingForEligibleShare=2,SuppressWritten=3,
    ResumeWritten=4,FreshRasterAfterResume=5,WriteFailed=6
}

[StructLayout(LayoutKind.Sequential)]
internal struct DevNativeOutputReply
{
    internal DevSustainReply Sustain;
    internal uint Capabilities,State;
    internal ulong CommandSequence,BitmapUpdatePdus,LastBitmapUpdateMs,ResumeAfterBitmapPdus,ResumeObservedBitmapPdus;
}

internal readonly record struct DevFreshBgiIdle(EnduranceAttempt Owner,long ObservationTick,bool ProvenIdle);

internal readonly record struct DevNativeOutputStatus(DevNativeOutputCapability Capabilities,
    DevNativeOutputState State,ulong Commands,ulong BitmapUpdates)
{
    // A one-way TS_SUPPRESS_OUTPUT write is NEVER an authoritative server acknowledgement.
    internal bool MayBeSuppressing => State is DevNativeOutputState.SuppressWritten or DevNativeOutputState.ResumeWritten;
    internal bool SameShareNewRasterAfterResume=>State==DevNativeOutputState.FreshRasterAfterResume;
}

internal sealed class DevNativeOutputControl(EnduranceAttempt owner, TimeProvider clock)
{
    internal const int ReplySize=176;
    internal const uint Allow=0,RequestSuppress=1;
    private static readonly TimeSpan MaxIdleAge=TimeSpan.FromMilliseconds(350);
    private DevNativeOutputStatus _observed;
    private ulong _transport,_shareEpoch,_bitmapAt,_resumeAfter,_resumeProven;
    private uint _share;
    private long? _lastIdleSample;
    private bool _consecutiveIdle;

    internal DevNativeOutputStatus Read()=>_observed;

    // The caller must use null/0 output while asking suppression. No source, stale
    // source, wrong account/attempt, activity or target change all select allow.
    internal uint ChooseIntent(bool wantsRemotePause,DevFreshBgiIdle? trustedIdle,bool namedLogin)
    {
        if(!wantsRemotePause || !namedLogin || !_observed.Capabilities.HasFlag(DevNativeOutputCapability.Suppress) ||
            trustedIdle is not {ProvenIdle:true} idle || idle.Owner!=owner)return ResetIdle();
        var elapsed=clock.GetElapsedTime(idle.ObservationTick,clock.GetTimestamp());
        if(elapsed<TimeSpan.Zero || elapsed>MaxIdleAge)return ResetIdle();
        if(_lastIdleSample is not {} previous || idle.ObservationTick<previous ||
            clock.GetElapsedTime(previous,idle.ObservationTick)>MaxIdleAge)
        {
            _lastIdleSample=idle.ObservationTick;_consecutiveIdle=false;return Allow;
        }
        if(idle.ObservationTick>previous)
        {
            _lastIdleSample=idle.ObservationTick;_consecutiveIdle=true;
        }
        // Re-reading one cached sample doesn't create the second monotonically distinct proof.
        return _consecutiveIdle?RequestSuppress:Allow;
    }

    private uint ResetIdle()
    {
        _lastIdleSample=null;_consecutiveIdle=false;return Allow;
    }

    internal bool Observe(in DevNativeOutputReply raw)
    {
        if(raw.Capabilities>3 || raw.State>(uint)DevNativeOutputState.WriteFailed ||
            raw.CommandSequence<_observed.Commands || raw.CommandSequence-_observed.Commands>1 ||
            raw.BitmapUpdatePdus<_observed.BitmapUpdates || raw.LastBitmapUpdateMs<_bitmapAt ||
            ((raw.LastBitmapUpdateMs==0)!=(raw.BitmapUpdatePdus==0)) ||
            (raw.BitmapUpdatePdus==_observed.BitmapUpdates && raw.LastBitmapUpdateMs!=_bitmapAt) ||
            raw.ResumeAfterBitmapPdus>raw.BitmapUpdatePdus || raw.ResumeObservedBitmapPdus>raw.BitmapUpdatePdus ||
            raw.Sustain.Transport==0 || raw.Sustain.ShareEpoch==0 || raw.Sustain.Share==0)
            return false;
        if(_transport!=0 && (raw.Sustain.Transport!=_transport || raw.Sustain.ShareEpoch!=_shareEpoch ||
            raw.Sustain.Share!=_share || (uint)_observed.Capabilities!=raw.Capabilities))return false;
        var state=(DevNativeOutputState)raw.State;
        var capability=(DevNativeOutputCapability)raw.Capabilities;
        bool supported=capability.HasFlag(DevNativeOutputCapability.Suppress);
        if(state is DevNativeOutputState.SuppressWritten or DevNativeOutputState.ResumeWritten or
            DevNativeOutputState.FreshRasterAfterResume)
        {
            if(!supported || raw.CommandSequence==0)return false;
        }
        if(state is DevNativeOutputState.ResumeWritten or DevNativeOutputState.FreshRasterAfterResume)
        {
            if(raw.CommandSequence<2 || raw.ResumeAfterBitmapPdus<_resumeAfter)return false;
            if(state==DevNativeOutputState.FreshRasterAfterResume &&
                (raw.ResumeObservedBitmapPdus<=raw.ResumeAfterBitmapPdus || raw.ResumeObservedBitmapPdus<_resumeProven))
                return false;
        }
        if(state==DevNativeOutputState.ResumeWritten && raw.ResumeObservedBitmapPdus!=0)return false;
        if(state==DevNativeOutputState.Unsupported && supported)return false;
        _transport=raw.Sustain.Transport;_shareEpoch=raw.Sustain.ShareEpoch;_share=raw.Sustain.Share;
        _bitmapAt=raw.LastBitmapUpdateMs;
        if(state is DevNativeOutputState.ResumeWritten or DevNativeOutputState.FreshRasterAfterResume)
            _resumeAfter=raw.ResumeAfterBitmapPdus;
        if(state==DevNativeOutputState.FreshRasterAfterResume)_resumeProven=raw.ResumeObservedBitmapPdus;
        _observed=new(capability,state,raw.CommandSequence,raw.BitmapUpdatePdus);
        return true;
    }
}
