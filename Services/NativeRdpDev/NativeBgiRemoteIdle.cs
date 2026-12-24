using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Demand-driven by the existing RDP transport loop. The process or pipe
// probe stays off the sole socket worker and never overlaps.
internal sealed class NativeBgiRemoteIdle(NativeTabLogoffCommand.Owner owner,EnduranceAttempt attempt) : IDisposable
{
    private readonly RdpSessionWork.Output _output = new(new(owner.Peer.Approval.Target.AccountId,
        owner.Windows.Id, owner.Windows.LogonTime));

    internal void ObserveOutput(DevNativeOutputState? state) => _output.Observe(state);
    public void Dispose() => _output.Dispose();

    private static readonly TimeSpan FreshLimit=TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan LiveDelay=TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryDelay=TimeSpan.FromMilliseconds(350);
    private sealed record Read(BgiRuntimeStatus.RemotePauseCandidate Candidate,Func<bool> Intent,Task<long?> Work);
    private Read? _pending;
    private BgiRuntimeStatus.RemotePauseCandidate? _candidate;
    private Func<bool>? _intent;
    private long? _sample;
    private long _completedAt;
    private TimeSpan _nextDelay;
    private bool _rateLimited;

    internal DevFreshBgiIdle? Observe(EndurancePresentation plan,SameStreamSessionHint? stream,CancellationToken token)
    {
        var request=plan.RemoteModeStillCurrent;
        var target=owner.Peer.Approval.Target;
        var candidate=plan.RequestsRemotePause && !token.IsCancellationRequested && stream==owner.Wire &&
            request?.Invoke()==true
                ? BgiRuntimeStatus.ReadRemotePauseCandidate(target.AccountId,target.Profile,owner.Windows,plan.AllowsAbsentBgi)
                : null;
        if(_candidate!=candidate || !ReferenceEquals(_intent,request))
        {
            _candidate=candidate;_intent=request;_sample=null;_rateLimited=false;
        }
        if(candidate==null && _pending==null)return null;
        var time=TimeProvider.System;
        long now=time.GetTimestamp();
        if(_pending is {} pending && pending.Work.IsCompleted)
        {
            _pending=null;
            if(candidate==pending.Candidate && ReferenceEquals(request,pending.Intent))
            {
                _sample=pending.Work.IsCompletedSuccessfully?pending.Work.Result:null;
                _completedAt=now;_rateLimited=true;
                _nextDelay=_sample.HasValue?LiveDelay:RetryDelay;
            }
            _=pending.Work.Exception;
        }
        if(candidate is not {} exact || request==null)return null;
        if(_pending==null && (!_rateLimited || time.GetElapsedTime(_completedAt,now)>=_nextDelay))
        {
            var work=exact.Process is {} process
                ? Task.Run(() => BgiRuntimeStatus.ReadRemotePauseIdleAsync(target.AccountId,target.Profile,owner.Windows,process,token))
                : Task.Run(() => BgiRuntimeStatus.ReadRemotePauseAbsence(target.AccountId,target.Profile,owner.Windows,token));
            _pending=new(exact,request,work);
        }
        if(_sample is not {} sample)return null;
        var age=time.GetElapsedTime(sample,now);
        return age>=TimeSpan.Zero && age<=FreshLimit && _output.TryPause()?new(attempt,sample,true):null;
    }
}
