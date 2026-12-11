using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Demand-driven by the existing RDP transport loop, only for explicit remote
// pause. The pipe read stays off the sole socket worker and never overlaps.
internal sealed class NativeBgiRemoteIdle(NativeTabLogoffCommand.Owner owner,EnduranceAttempt attempt)
{
    private static readonly TimeSpan FreshLimit=TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan LiveDelay=TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryDelay=TimeSpan.FromMilliseconds(350);
    private sealed record Read(BgiRuntimeStatus.Target Target,Func<bool> Intent,Task<long?> Work);
    private Read? _pending;
    private BgiRuntimeStatus.Target? _target;
    private Func<bool>? _intent;
    private long? _sample;
    private long _completedAt;
    private TimeSpan _nextDelay;
    private bool _rateLimited;

    internal DevFreshBgiIdle? Observe(EndurancePresentation plan,SameStreamSessionHint? stream,CancellationToken token)
    {
        var request=plan.RemoteModeStillCurrent;
        var target=owner.Peer.Approval.Target;
        var exact=plan.RequestsRemotePause && !token.IsCancellationRequested && stream==owner.Wire &&
            request?.Invoke()==true ? BgiRuntimeStatus.RemotePauseTarget(target.AccountId,target.Profile,owner.Windows.Id) : null;
        if(_target!=exact || !ReferenceEquals(_intent,request))
        {
            _target=exact;_intent=request;_sample=null;_rateLimited=false;
        }
        if(exact==null && _pending==null)return null;
        var time=TimeProvider.System;
        long now=time.GetTimestamp();
        if(_pending is {} pending && pending.Work.IsCompleted)
        {
            _pending=null;
            if(exact==pending.Target && ReferenceEquals(request,pending.Intent))
            {
                _sample=pending.Work.IsCompletedSuccessfully?pending.Work.Result:null;
                _completedAt=now;_rateLimited=true;
                _nextDelay=_sample.HasValue?LiveDelay:RetryDelay;
            }
            _=pending.Work.Exception;
        }
        if(exact==null || request==null)return null;
        if(_pending==null && (!_rateLimited || time.GetElapsedTime(_completedAt,now)>=_nextDelay))
        {
            _pending=new(exact,request,Task.Run(() =>
                BgiRuntimeStatus.ReadRemotePauseIdleAsync(target.AccountId,target.Profile,owner.Windows,exact,token)));
        }
        if(_sample is not {} sample)return null;
        var age=time.GetElapsedTime(sample,now);
        return age>=TimeSpan.Zero && age<=FreshLimit?new(attempt,sample,true):null;
    }
}
