using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum DevA3ColdStage { AwaitingReview, Reviewed, Requested, OldLoginRemoved, Refused, Unknown, Verified }
internal interface IDevA3ColdScope
{
    int OrdinaryHostSessionId {get;}
    RdpRosterWitness Observe();
    bool? IsSystemSlotOccupied(int sessionId);
    bool RequestExactA3Logoff(RdpLoginWitness expected,Func<bool> stillApproved);
}

// Preserves the identity/authorization gate across the explicit review, the normal Windows
// WTS request, observing departure, and a separately requested subsequent connection.
internal sealed class DevA3ColdGate(IDevA3ColdScope scope,Func<EnduranceSnapshot> liveA3,TimeProvider clock)
{
    private sealed record Review(RdpLoginWitness Session,RdpRosterWitness Roster,Guid WarmAttempt,
        long Timestamp,ExactA3LogoffPlan Exact);
    private volatile Review? _review,_completed;
    private int _stage;
    private int _busy;
    internal DevA3ColdStage Stage=>(DevA3ColdStage)Volatile.Read(ref _stage);
    private void StageTo(DevA3ColdStage stage)=>Volatile.Write(ref _stage,(int)stage);

    // Review checks exact active identity under an already verified DEV A3 viewer. It has no I/O side effect.
    internal bool ReviewThisWarmConnection()
    {
        if(Volatile.Read(ref _busy)!=0 || Stage is DevA3ColdStage.OldLoginRemoved or DevA3ColdStage.Unknown or DevA3ColdStage.Verified) return false;
        _review=null;
        try
        {
            var proof=liveA3();
            if(proof.Phase!=EndurancePhase.Running || proof.Metrics is not {} warm ||
                !warm.IsReadyFor(warm.Attempt,RdpAcceptanceSlot.A3))return Refuse();
            var roster=scope.Observe();
            var a3=roster.Exactly(RdpAcceptanceSlot.A3);
            if(a3==null || !ProtectedUnchanged(roster,roster) ||
                ExactA3LogoffPlan.PrepareFromReviewedTest(a3,roster,scope.OrdinaryHostSessionId,true) is not {} exact)
                return Refuse();
            _completed=null;_review=new(a3,roster,warm.Attempt,clock.GetTimestamp(),exact);
            StageTo(DevA3ColdStage.Reviewed);return true;
        }
        catch(Exception){return Refuse();}
    }

    // Called only by the separate explicit UI confirmation. A refusal/uncertain outcome
    // never opens a different account, repeats, or marks cold as successful.
    internal async Task<bool> ConfirmAndWaitForOldLoginRemovalAsync(CancellationToken ct)
    {
        if(Interlocked.Exchange(ref _busy,1)!=0)return false;
        try
        {
            if(Interlocked.Exchange(ref _review,null) is not {} review) return false;
            bool StillApproved()
            {
                if(ct.IsCancellationRequested || clock.GetElapsedTime(review.Timestamp)>=TimeSpan.FromMinutes(1))return false;
                var snapshot=liveA3();
                return snapshot.Phase==EndurancePhase.Running &&
                    snapshot.Metrics?.IsReadyFor(review.WarmAttempt,RdpAcceptanceSlot.A3)==true &&
                    ProtectedUnchanged(review.Roster,scope.Observe());
            }
            bool called=false;
            bool accepted=await Task.Run(()=>review.Exact.TryConsume(StillApproved,scope.Observe,
                scope.OrdinaryHostSessionId,id=>
                {
                    if(id!=review.Session.SessionId)return false;
                    called=true;
                    return scope.RequestExactA3Logoff(review.Session,StillApproved);
                })).ConfigureAwait(false);
            if(!accepted)
            {
                if(called)StageTo(DevA3ColdStage.Unknown);
                else StageTo(DevA3ColdStage.Refused);
                return false;
            }
            StageTo(DevA3ColdStage.Requested);
            for(int sample=0;sample<25;sample++)
            {
                if(ct.IsCancellationRequested)break;
                var roster=scope.Observe();
                if(!ProtectedUnchanged(review.Roster,roster))break;
                if(scope.IsSystemSlotOccupied(review.Session.SessionId)==false &&
                    roster.LocalSessions.All(entry=>entry.Slot!=RdpAcceptanceSlot.A3))
                {
                    _completed=review;
                    StageTo(DevA3ColdStage.OldLoginRemoved);
                    return true;
                }
                await Task.Delay(200,ct).ConfigureAwait(false);
            }
            StageTo(DevA3ColdStage.Unknown);return false;
        }
        catch(Exception)
        {
            StageTo(DevA3ColdStage.Unknown);return false;
        }
        finally{Volatile.Write(ref _busy,0);}
    }

    internal bool ObserveSeparateColdConnection()
    {
        var review=_completed;
        if(Stage!=DevA3ColdStage.OldLoginRemoved || review==null)return false;
        try
        {
            var read=liveA3();
            if(read.Phase!=EndurancePhase.Running || read.Metrics is not {} cold || cold.Attempt==review.WarmAttempt)
                return false;
            var current=scope.Observe();
            if(!ProtectedUnchanged(review.Roster,current) || current.Exactly(RdpAcceptanceSlot.A3) is not {} fresh)
                return false;
            var empty=new RdpRosterWitness(true,Array.Empty<RdpLoginWitness>());
            if(RdpAcceptanceWitnesses.A3Cold(review.Session,empty,true,fresh,cold.Attempt,cold)!=RdpAcceptanceResult.Verified)
                return false;
            StageTo(DevA3ColdStage.Verified);return true;
        }
        catch(Exception){return false;}
    }

    private bool Refuse(){StageTo(DevA3ColdStage.Refused);return false;}

    internal static bool ProtectedUnchanged(RdpRosterWitness before,RdpRosterWitness now)
    {
        if(!before.Complete || !now.Complete)return false;
        foreach(var protectedSlot in new[]{RdpAcceptanceSlot.A1,RdpAcceptanceSlot.A2,RdpAcceptanceSlot.A4})
        {
            var was=before.Exactly(protectedSlot);var current=now.Exactly(protectedSlot);
            if(was==null || current==null || !was.SameLogin(current) ||
                was.State!=current.State || was.RdpTransportProven!=current.RdpTransportProven)return false;
        }
        return true;
    }
}
