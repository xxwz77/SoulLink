using System;

namespace SoulLink.Services;

internal enum DevGraphicsMode { Normal, Reduced, Hidden, RemotePause, Auto }
internal enum DevActualGraphicsMode { Normal, Reduced, Hidden, AwaitingRemoteResume, RemotePaused }
internal enum DevGraphicsDrain { Present, Coalesce, Hidden }
internal enum DevBgiVisualState { Unknown, Starting, Busy, Idle }
internal enum DevRemoteOutput { Unsupported, Unconfirmed, Running, Paused }
internal enum DevRemoteOutputRequest { None, Pause, Resume }
internal readonly record struct DevGraphicsDecision(DevActualGraphicsMode Actual,DevGraphicsDrain Drain,
    DevRemoteOutputRequest Request,bool Degraded);
internal readonly record struct DevGraphicsFacts(DevBgiVisualState Bgi,DevRemoteOutput Peer,
    bool Negotiated,bool MayBeSuppressed);

// Pure projected policy, per one exact existing transport; no cached frame, transport
// reopen, protocol-control side effect or BGI/OS guessing. A remote command request is
// never itself evidence of a successfully paused or resumed server.
internal static class DevGraphicsModePolicy
{
    internal static TimeSpan ReducedInterval=>TimeSpan.FromMilliseconds(250);
    internal static DevGraphicsDecision Decide(DevGraphicsMode wanted,bool viewportVisible,
        bool reducedIntervalElapsed,DevGraphicsFacts facts)
    {
        bool wantsPause=wanted==DevGraphicsMode.RemotePause;
        bool safePause=wantsPause && facts.Negotiated && facts.Bgi==DevBgiVisualState.Idle;
        bool mayBeSuppressed=facts.Negotiated && (facts.Peer==DevRemoteOutput.Paused || facts.MayBeSuppressed);
        if(!safePause && mayBeSuppressed)
            return new(DevActualGraphicsMode.AwaitingRemoteResume,DevGraphicsDrain.Hidden,DevRemoteOutputRequest.Resume,wantsPause);
        if(wantsPause)
        {
            if(safePause && facts.Peer==DevRemoteOutput.Paused)
                return new(DevActualGraphicsMode.RemotePaused,DevGraphicsDrain.Hidden,DevRemoteOutputRequest.None,false);
            return new(DevActualGraphicsMode.Hidden,DevGraphicsDrain.Hidden,
                safePause && facts.Peer==DevRemoteOutput.Running && !facts.MayBeSuppressed
                    ? DevRemoteOutputRequest.Pause : DevRemoteOutputRequest.None,true);
        }
        if(!viewportVisible || wanted==DevGraphicsMode.Hidden)
            return new(DevActualGraphicsMode.Hidden,DevGraphicsDrain.Hidden,DevRemoteOutputRequest.None,false);
        if(wanted==DevGraphicsMode.Reduced)
            return new(DevActualGraphicsMode.Reduced,reducedIntervalElapsed ? DevGraphicsDrain.Present : DevGraphicsDrain.Coalesce,
                DevRemoteOutputRequest.None,false);
        return new(DevActualGraphicsMode.Normal,DevGraphicsDrain.Present,DevRemoteOutputRequest.None,false);
    }
}
