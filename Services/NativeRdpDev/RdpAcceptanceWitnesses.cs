using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SoulLink.Services;

internal enum RdpAcceptanceSlot { A1, A2, A3, A4 }
internal enum RdpWitnessState { Active, Disconnected, Other }

internal sealed record RdpLoginWitness(RdpAcceptanceSlot Slot,string OwnerSid,int SessionId,long WindowsLogonTime,
    bool ExactLocalBinding,bool NonConsole,bool RdpTransportProven,RdpWitnessState State)
{
    internal bool HasIdentity => ExactLocalBinding && NonConsole && SessionId>0 && WindowsLogonTime>0 &&
        !string.IsNullOrWhiteSpace(OwnerSid);
    internal bool SameLogin(RdpLoginWitness? other) => other is {HasIdentity:true} && HasIdentity &&
        Slot==other.Slot && SessionId==other.SessionId && WindowsLogonTime==other.WindowsLogonTime &&
        string.Equals(OwnerSid,other.OwnerSid,StringComparison.Ordinal);
    public override string ToString()=>nameof(RdpLoginWitness);
}

internal sealed record RdpRosterWitness(bool Complete,IReadOnlyList<RdpLoginWitness> LocalSessions)
{
    // Unknown/ambiguous data cannot be silently dropped by the future first-party adapter.
    internal RdpLoginWitness? Exactly(RdpAcceptanceSlot slot)
    {
        if(!Complete) return null;
        var rows=LocalSessions.Where(x=>x.Slot==slot).ToArray();
        return rows is [{HasIdentity:true}] ? rows[0] : null;
    }
    public override string ToString()=>nameof(RdpRosterWitness);
}

internal sealed record BoundBgiWitness(int Pid,long CreationTicks,int SessionId,string OwnerSid,string ExactExecutable,
    bool AliveAndSameKernelObject)
{
    internal bool SameProcess(BoundBgiWitness other) => Pid>0 && CreationTicks>0 && AliveAndSameKernelObject &&
        other.AliveAndSameKernelObject && Pid==other.Pid && CreationTicks==other.CreationTicks &&
        SessionId==other.SessionId && string.Equals(OwnerSid,other.OwnerSid,StringComparison.Ordinal) &&
        string.Equals(ExactExecutable,other.ExactExecutable,StringComparison.OrdinalIgnoreCase);
    public override string ToString()=>nameof(BoundBgiWitness);
}

internal sealed record A2BgiObservation(RdpLoginWitness Login,bool CompleteBgiProbe,string? ExplicitDevBoundExe,
    IReadOnlyList<BoundBgiWitness> BgiProcessesInThisSession)
{
    internal BoundBgiWitness? ExactlyBoundA2Bgi()
    {
        if(Login.Slot!=RdpAcceptanceSlot.A2 || !Login.HasIdentity || !CompleteBgiProbe ||
            string.IsNullOrWhiteSpace(ExplicitDevBoundExe) || BgiProcessesInThisSession.Count!=1) return null;
        var found=BgiProcessesInThisSession[0];
        return found.Pid>0 && found.CreationTicks>0 && found.AliveAndSameKernelObject &&
            found.SessionId==Login.SessionId && string.Equals(found.OwnerSid,Login.OwnerSid,StringComparison.Ordinal) &&
            string.Equals(found.ExactExecutable,ExplicitDevBoundExe,StringComparison.OrdinalIgnoreCase) ? found : null;
    }
    public override string ToString()=>nameof(A2BgiObservation);
}

internal enum RdpAcceptanceResult
{
    Verified, ScopeUnverified, DisconnectUnproved, OriginalLoginChanged, ExactBoundBgiUnproved, BgiProcessChanged,
    OldLogonNotProvenGone, NewLogonUnproved, NamedOrNewPaintUnproved
}

internal static class RdpAcceptanceWitnesses
{
    internal static RdpAcceptanceResult A2Reconnect(A2BgiObservation before,A2BgiObservation disconnected,
        A2BgiObservation after,Guid expectedAttempt,RdpMetricsSnapshot metrics)
    {
        if(before.Login.Slot!=RdpAcceptanceSlot.A2 || !before.Login.HasIdentity || !before.Login.RdpTransportProven ||
            before.Login.State!=RdpWitnessState.Active || after.Login.State!=RdpWitnessState.Active ||
            !after.Login.RdpTransportProven) return RdpAcceptanceResult.ScopeUnverified;
        // WTS must report an actual disconnection. No assumption based on closing a window,
        // quiet frames, an "already connected" state or loss of the protocol label while disconnected.
        if(disconnected.Login.State!=RdpWitnessState.Disconnected) return RdpAcceptanceResult.DisconnectUnproved;
        if(!before.Login.SameLogin(disconnected.Login) || !before.Login.SameLogin(after.Login))
            return RdpAcceptanceResult.OriginalLoginChanged;
        if(before.ExactlyBoundA2Bgi() is not {} first || disconnected.ExactlyBoundA2Bgi() is not {} middle ||
            after.ExactlyBoundA2Bgi() is not {} last) return RdpAcceptanceResult.ExactBoundBgiUnproved;
        if(!first.SameProcess(middle) || !first.SameProcess(last)) return RdpAcceptanceResult.BgiProcessChanged;
        return metrics.IsReadyFor(expectedAttempt,RdpAcceptanceSlot.A2) ? RdpAcceptanceResult.Verified
            : RdpAcceptanceResult.NamedOrNewPaintUnproved;
    }

    internal static RdpAcceptanceResult A3Cold(RdpLoginWitness before,RdpRosterWitness afterLogoff,
        bool scopedLogoffCompletionConfirmed,RdpLoginWitness after,Guid expectedAttempt,RdpMetricsSnapshot metrics)
    {
        if(before.Slot!=RdpAcceptanceSlot.A3 || !before.HasIdentity || !before.RdpTransportProven ||
            before.State!=RdpWitnessState.Active) return RdpAcceptanceResult.ScopeUnverified;
        if(!scopedLogoffCompletionConfirmed || !afterLogoff.Complete ||
            afterLogoff.LocalSessions.Any(w=>w.Slot==RdpAcceptanceSlot.A3 || w.SessionId==before.SessionId))
            return RdpAcceptanceResult.OldLogonNotProvenGone;
        if(!after.HasIdentity || after.Slot!=RdpAcceptanceSlot.A3 || !after.RdpTransportProven ||
            after.State!=RdpWitnessState.Active || !string.Equals(after.OwnerSid,before.OwnerSid,StringComparison.Ordinal) ||
            after.WindowsLogonTime==before.WindowsLogonTime) return RdpAcceptanceResult.NewLogonUnproved;
        // Numeric SessionId may be reused after deletion. The old owner+logon generation must not be reused.
        return metrics.IsReadyFor(expectedAttempt,RdpAcceptanceSlot.A3) ? RdpAcceptanceResult.Verified
            : RdpAcceptanceResult.NamedOrNewPaintUnproved;
    }
}

// In-memory plan only. No P/Invoke, process launch, account discovery, or Windows changes.
// Real integration additionally delegates to the existing RdpSessionOperation.RequestLogoff
// (normal numeric-ID WTS API with OS permission), never to a generic fallback.
internal sealed class ExactA3LogoffPlan
{
    private readonly RdpLoginWitness _approved;
    private int _used;
    private ExactA3LogoffPlan(RdpLoginWitness approved)=>_approved=approved;

    internal static ExactA3LogoffPlan? PrepareFromReviewedTest(RdpLoginWitness appExpected,RdpRosterWitness current,
        int hostSessionId,bool explicitCurrentConsent)
    {
        if(!explicitCurrentConsent || !StillExact(appExpected,current,hostSessionId)) return null;
        return new(appExpected);
    }

    internal static bool StillExact(RdpLoginWitness expected,RdpRosterWitness current,int hostSessionId) =>
        current.Complete && expected.Slot==RdpAcceptanceSlot.A3 && expected.HasIdentity &&
        expected.RdpTransportProven && expected.State==RdpWitnessState.Active &&
        hostSessionId>0 && expected.SessionId!=hostSessionId &&
        current.Exactly(RdpAcceptanceSlot.A3) is {State:RdpWitnessState.Active,RdpTransportProven:true} again &&
        expected.SameLogin(again) &&
        current.LocalSessions.Count(s=>s.SessionId==expected.SessionId)==1 &&
        current.LocalSessions.Where(s=>s.Slot is RdpAcceptanceSlot.A1 or RdpAcceptanceSlot.A2 or RdpAcceptanceSlot.A4)
            .All(s=>s.HasIdentity && s.SessionId!=expected.SessionId &&
                !string.Equals(s.OwnerSid,expected.OwnerSid,StringComparison.Ordinal));

    // Injected in tests only. A lease that was refused or failed is not reusable.
    internal bool TryConsume(Func<bool> stillExplicitlyAuthorized,Func<RdpRosterWitness> readCurrent,
        int hostSessionId,Func<int,bool> applyExactId)
    {
        if(Interlocked.Exchange(ref _used,1)!=0) return false;
        try
        {
            if(!stillExplicitlyAuthorized() || !StillExact(_approved,readCurrent(),hostSessionId) ||
                !stillExplicitlyAuthorized()) return false;
            return applyExactId(_approved.SessionId);
        }
        catch(Exception){return false;}
    }
    public override string ToString()=>nameof(ExactA3LogoffPlan);
}
