using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum NativeAuthorizationResult { Unavailable, PeerChanged, Ready, ListenerUnavailable, BindingUnavailable }

internal sealed class NativeDeferredEnrollment(string packageRoot,NativeEnrollmentStore store,
    Func<SoulLinkNativeTarget,NativeEnrollmentSelection?> project)
{
    private readonly ConcurrentDictionary<string,(ReviewedNativeEnrollment Value,long Generation)> _approved=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,ManualPermit> _manual=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,byte> _blocked=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,long> _restoredWithoutStartupGrant=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,long> _epoch=new(StringComparer.Ordinal);
    private readonly object _mutations=new();
    internal string PackageRoot=>packageRoot;

    private sealed class ManualPermit(NativeTabApproval plan,DeferredPeerEvidence peer)
    {
        private readonly long _issued=TimeProvider.System.GetTimestamp();
        private int _started;
        private int _rendererChanges;
        internal NativeTabApproval Plan {get;}=plan;
        internal DeferredPeerEvidence Peer {get;}=peer;
        internal bool Valid=>Volatile.Read(ref _started)==1 || Fresh();
        private bool Fresh()=>TimeProvider.System.GetElapsedTime(_issued)<TimeSpan.FromSeconds(30);
        internal bool TryConsume()=>Fresh() && Interlocked.CompareExchange(ref _started,1,0)==0;
        internal bool ContinueGraphics()=>Fresh() && Volatile.Read(ref _started)==1 &&
            Interlocked.Increment(ref _rendererChanges)<=2;
    }

    internal NativeEnrollmentSelection? Current(SoulLinkNativeTarget exact)
    {
        try
        {
            var s=project(exact);
            return s is {} found && found.Target==exact && found.Owner!=Guid.Empty && found.CredentialRevision!=Guid.Empty &&
                found.Requested.EligibleForRequest?found:null;
        }
        catch(Exception){return null;}
    }

    internal async Task RestoreAsync(SoulLinkNativeTarget exact)
    {
        long before=Version(exact.AccountId);
        if(_blocked.ContainsKey(exact.AccountId) || Current(exact) is not {} selection)return;
        // The UI-owned projection is sampled outside worker/file locks. A
        // busy startup Dispatcher must not lose its only durable read simply
        // because a worker asked for a synchronous UI callback.
        var restored=await Task.Run(()=>store.Read(selection));
        if(restored==null || _blocked.ContainsKey(exact.AccountId) ||
            before!=Version(exact.AccountId) || Current(exact) is not {} current || !current.Matches(restored))return;
        await Task.Run(()=>
        {
            lock(_mutations)
            {
                if(before!=Version(exact.AccountId) || _blocked.ContainsKey(exact.AccountId))return;
                if(restored.AutoGranted)_approved.TryAdd(exact.AccountId,(restored,before));
                else _restoredWithoutStartupGrant[exact.AccountId]=before;
            }
        });
    }

    internal bool NeedsExplicitStartupOptIn(SoulLinkNativeTarget exact)=>
        Current(exact)!=null && (_blocked.ContainsKey(exact.AccountId) ||
            _restoredWithoutStartupGrant.TryGetValue(exact.AccountId,out var version) && version==Version(exact.AccountId));

    internal NativeTabApproval? ReadStartupApproval(SoulLinkNativeTarget exact) =>
        !_blocked.ContainsKey(exact.AccountId) && Current(exact) is {} s &&
        _approved.TryGetValue(exact.AccountId,out var cell) && cell.Generation==Version(exact.AccountId) && cell.Value.AutoGranted && s.Matches(cell.Value)
            ? Plan(s,cell.Value.Id,cell.Value.Peer,true):null;

    internal NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact)
    {
        if(_manual.TryGetValue(exact.AccountId,out var m) && m.Valid && Current(exact) is {} s &&
            Plan(s,m.Plan.Enrollment,m.Peer,false)==m.Plan)return m.Plan;
        // Expiring a one-shot request must never switch it to unattended use.
        return null;
    }

    internal bool TryPeer(NativeTabApproval exact,out DeferredPeerEvidence expected)
    {
        expected=default;
        if(exact.PermitUnattended)
        {
            if(ReadStartupApproval(exact.Target)!=exact ||
                !_approved.TryGetValue(exact.Target.AccountId,out var saved) || saved.Value.Id!=exact.Enrollment)return false;
            expected=saved.Value.Peer;return expected.Valid;
        }
        if(ReadApproval(exact.Target)!=exact || !_manual.TryGetValue(exact.Target.AccountId,out var permit) || permit.Plan!=exact)
            return false;
        expected=permit.Peer;return expected.Valid;
    }

    internal bool TryBeginDial(NativeTabApproval exact,out DeferredPeerEvidence expected, bool graphicsContinuation=false)
    {
        expected=default;
        if(!TryPeer(exact,out var observed))return false;
        if(!exact.PermitUnattended &&
            (!_manual.TryGetValue(exact.Target.AccountId,out var permit) || permit.Plan!=exact ||
                permit.Peer!=observed || !(graphicsContinuation ? permit.ContinueGraphics() : permit.TryConsume())))return false;
        expected=observed;
        return true;
    }

    // This is called only for the specific normal Open gesture in the product UI.
    // It can write a pin, never a credential or persistent permission to dial.
    internal Task<NativeAuthorizationResult> PrepareManualAsync(SoulLinkNativeTarget exact,Func<bool> current)=>Task.Run(()=>
    {
        lock(_mutations)
        {
            try
            {
                string id=exact.AccountId;
                long revision=_epoch.GetOrAdd(id,0);
                if(!current() || Current(exact) is not {} selected)return NativeAuthorizationResult.Unavailable;
                if(!store.TryReadPin(id,selected.Owner,out var prior))return NativeAuthorizationResult.BindingUnavailable;
                if(ReadIndependent(exact) is not {Valid:true} observed)return NativeAuthorizationResult.ListenerUnavailable;
                var pin=new ReviewedNativeEnrollment(1,Guid.NewGuid(),selected.Owner,selected.CredentialRevision,
                    selected.Target,observed,false);
                if(!Fresh())return NativeAuthorizationResult.Unavailable;
                if(!selected.Matches(prior) || prior?.Peer!=observed)
                {
                    // Only the independently verified Windows listener can replace this pin.
                    // A previous startup grant must never be carried over to a changed binding.
                    long next=checked(revision+1);
                    if(!_epoch.TryUpdate(id,next,revision))return NativeAuthorizationResult.Unavailable;
                    revision=next;
                    _approved.TryRemove(id,out _);
                    if(!store.Remember(pin,selected,Fresh))return NativeAuthorizationResult.BindingUnavailable;
                    _restoredWithoutStartupGrant[id]=revision;
                }
                else if(prior is {AutoGranted:true} && !_blocked.ContainsKey(id) && store.Read(selected)==prior)
                {
                    // Startup skips tabs opened by the user. Restore only the independently
                    // saved grant for the same listener. The gesture keeps its own permit.
                    _approved.TryAdd(id,(prior,revision));
                }
                if(!Fresh())return NativeAuthorizationResult.Unavailable;

                _manual[id]=new(Plan(selected,Guid.NewGuid(),observed,false),observed);
                return NativeAuthorizationResult.Ready;

                bool Fresh()=>Version(id)==revision && current() && Current(exact) is {} now &&
                    now.Matches(pin) && now.Requested==selected.Requested;
            }
            catch(Exception){return NativeAuthorizationResult.Unavailable;}
        }
    });

    // The normal Settings click authorizes background use of this exact current native selection.
    // No old migrated selection, programmatic checkbox change, or peer-provided leaf grants this.
    internal Task<NativeAuthorizationResult> ArmFromNativeCheckboxAsync(SoulLinkNativeTarget exact, Func<bool> actualChecked)
    {
        long revision=Advance(exact.AccountId);
        return Task.Run(()=>
        {
            lock(_mutations)
            {
                try
                {
                    if(!actualChecked() || Current(exact) is not {} selected ||
                        !store.TryReadPin(exact.AccountId,selected.Owner,out var prior) ||
                        ReadIndependent(exact) is not {} observed)return NativeAuthorizationResult.Unavailable;
                    if(prior!=null && (!selected.Matches(prior) || prior.Peer!=observed))
                        return NativeAuthorizationResult.PeerChanged;
                    var approval=new ReviewedNativeEnrollment(1,Guid.NewGuid(),selected.Owner,selected.CredentialRevision,
                        selected.Target,observed,true,true);
                    if(!Fresh() || !store.Remember(approval,selected,Fresh) || !Fresh())
                        return NativeAuthorizationResult.Unavailable;
                    _blocked.TryRemove(exact.AccountId,out _);
                    _approved[exact.AccountId]=(approval,revision);
                    return NativeAuthorizationResult.Ready;

                    bool Fresh()=>Version(exact.AccountId)==revision && actualChecked() &&
                        Current(exact) is {} s && s.Matches(approval);
                }
                catch(Exception){return NativeAuthorizationResult.Unavailable;}
            }
        });
    }

    internal Task<bool> DisarmAsync(string accountId, Guid owner,bool stopManual=false)
    {
        // Invalidate before background I/O so stale enable / restored state cannot dial.
        long revision=Advance(accountId);
        _blocked[accountId]=0;
        _approved.TryRemove(accountId,out _);
        if(stopManual)_manual.TryRemove(accountId,out _);
        return Task.Run(()=>
        {
            lock(_mutations)
            {
                try
                {
                    return store.DisarmRetainingPin(accountId,owner,()=>Version(accountId)==revision);
                }
                catch(Exception){return false;}
            }
        });
    }

    internal void ClearManual(string id)=>_manual.TryRemove(id,out _);

    private static NativeTabApproval Plan(NativeEnrollmentSelection s,Guid id,DeferredPeerEvidence peer,bool auto)=>
        new(s.Target,id,s.Owner,s.CredentialRevision,peer.PeerSha256,auto,s.Requested);
    private long Version(string id)=>_epoch.TryGetValue(id,out long n)?n:0;
    private long Advance(string id)=>_epoch.AddOrUpdate(id,1,(_,n)=>checked(n+1));

#if NATIVE_DEFERRED_FIXTURE
    internal Func<SoulLinkNativeTarget,DeferredPeerEvidence?>? FixturePeer {get;set;}
#endif
    internal DeferredPeerEvidence? ReadIndependent(SoulLinkNativeTarget exact)
    {
#if NATIVE_DEFERRED_FIXTURE
        if(FixturePeer!=null)return FixturePeer(exact);
#endif
        using var bundle=A3PinnedNativeBundle.OpenDeferred(packageRoot,Slot(exact));
        return bundle?.SnapshotDeferredPeer(exact);
    }
    internal static EnduranceSlot Slot(SoulLinkNativeTarget exact) =>
        PinnedA3CandidateRuntime.Exact(exact) ? EnduranceSlot.A3 : EnduranceSlot.A2;
}
