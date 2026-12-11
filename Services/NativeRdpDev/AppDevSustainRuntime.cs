using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Explicit installed DEV preview only. Review resolves trusted scoped metadata and the native
// leaf binding but never obtains the saved secret. An ordinary shared Windows listener is NOT isolation.
internal sealed class AppDevSustainRuntime : IDevEnduranceRuntime,IDevEnduranceReviewDetails,IDevEnduranceGeometryStatus
{
    private readonly string _root;
    private readonly EnduranceSlot _slot;
    private readonly Func<Readiness?> _project;
    private readonly bool _output,_geometry;
    private DevGeometryStatus _geoStatus=new(DevGeometryState.WaitingForReview);
    public bool UsesExplicitGeometry=>_geometry;
    public DevGeometryStatus ReadGeometryStatus()=>Volatile.Read(ref _geoStatus);
    private void GeometryStatus(DevGeometryStatus n){if(_geometry)Volatile.Write(ref _geoStatus,n);}
    private Approval? _review;
    private int _reviewGeneration;

    private sealed record Readiness(SoulLinkNativeTarget Target,Func<bool> Current,Func<string> Consume,DevRdpRasterSize? ConfiguredGeometry);
    private sealed record Approval(Readiness Selected,A2ListenerBindingProof? A2,long At);

    private AppDevSustainRuntime(string root,EnduranceSlot slot,Func<Readiness?> project,bool output,bool geometry)
        =>(_root,_slot,_project,_output,_geometry)=(root,slot,project,output,geometry);

    private A3PinnedNativeBundle? OpenExact()=>_geometry
        ? A3PinnedNativeBundle.OpenConfiguredGeometry(_root,_slot)
        : _output
        ? A3PinnedNativeBundle.OpenNegotiatedOutput(_root,_slot)
        : A3PinnedNativeBundle.OpenSustained(_root,_slot);

    private bool AbiVerified(A3PinnedNativeBundle module)=>_output || _geometry
        ? module.VerifyOutputAbiWithoutSocket() : module.VerifySustainAbiWithoutSocket();

    internal static AppDevSustainRuntime ForA2(string root,IFirstPartyAppA2Credentials existing,bool output=false,bool geometry=false)=>
        new(root,EnduranceSlot.A2,()=>existing.ReadBoundSelection() is {} bound && BoundDevA2.Exact(bound.Target)
            ?new(bound.Target,()=>existing.IsStillCurrent(bound),()=>existing.ConsumeExistingFor(bound),bound.Geometry):null,output,geometry);

    internal static AppDevSustainRuntime ForA3(string root,IFirstPartyAppA3Credentials existing,bool output=false,bool geometry=false)=>
        new(root,EnduranceSlot.A3,()=>existing.ReadBoundSelection() is {} bound && PinnedA3CandidateRuntime.Exact(bound.Target)
            ?new(bound.Target,()=>existing.IsStillCurrent(bound),()=>existing.ConsumeExistingFor(bound),bound.Geometry):null,output,geometry);

    private static bool Fresh(Approval approval)=>
        TimeProvider.System.GetElapsedTime(approval.At)<TimeSpan.FromMinutes(1);

    // Called from UI refresh: in-memory only, no synchronous file/OS reads.
    public bool CanStart(EnduranceSlot slot)=>slot==_slot && Volatile.Read(ref _review) is {} reviewed && Fresh(reviewed);

    public async Task<bool> ReviewWithoutConnectingAsync()=>
        await ReviewDetailsWithoutConnectingAsync().ConfigureAwait(false)==DevReviewOutcome.Passed;

    public Task<DevReviewOutcome> ReviewDetailsWithoutConnectingAsync()
    {
        RevokeReview();
        GeometryStatus(new(DevGeometryState.WaitingForReview));
        int generation=Volatile.Read(ref _reviewGeneration);
        return Task.Run(()=>
        {
            try
            {
                var selection=_project();
                if(_geometry && selection?.ConfiguredGeometry is not {EligibleForRequest:true})
                {
                    GeometryStatus(new(DevGeometryState.MissingOrUnsupportedConfiguredSize));
                    return selection==null?DevReviewOutcome.ProfileUnavailable:DevReviewOutcome.GeometryUnavailable;
                }
                if(selection==null)return DevReviewOutcome.ProfileUnavailable;
                if(!selection.Current())return DevReviewOutcome.ProfileChanged;
                using var module=OpenExact();
                if(module==null || !AbiVerified(module))
                {
                    GeometryStatus(new(DevGeometryState.ModuleUnverified,selection.ConfiguredGeometry));
                    return DevReviewOutcome.ModuleUnverified;
                }
                A2ListenerBindingProof? a2=null;
                if(_slot==EnduranceSlot.A2)
                {
                    a2=module.SnapshotA2Binding(selection.Target);
                    if(a2==null)return DevReviewOutcome.ListenerIdentityUnverified;
                }
                else if(!module.IsLocalBindingReady())return DevReviewOutcome.ListenerIdentityUnverified;
                if(!selection.Current())return DevReviewOutcome.ProfileChanged;
                if(generation!=Volatile.Read(ref _reviewGeneration))return DevReviewOutcome.Superseded;
                var review=new Approval(selection,a2,TimeProvider.System.GetTimestamp());
                Interlocked.Exchange(ref _review,review);
                if(generation==Volatile.Read(ref _reviewGeneration))
                {
                    GeometryStatus(new(DevGeometryState.Reviewed,selection.ConfiguredGeometry));
                    return DevReviewOutcome.Passed;
                }
                Interlocked.CompareExchange(ref _review,null,review);
                return DevReviewOutcome.Superseded;
            }
            catch(Exception){return DevReviewOutcome.Unexpected;}
        });
    }

    public void RevokeReview()
    {
        Interlocked.Increment(ref _reviewGeneration);
        Interlocked.Exchange(ref _review,null);
    }

    public async Task<IDevEnduranceSession?> StartAuthorizedAsync(EnduranceAttempt requested,CancellationToken ct)
    {
        // Sole ordinary connector invocation is reachable from the WPF second explicit click.
        if(requested.Id==Guid.Empty || requested.Slot!=_slot ||
            Interlocked.Exchange(ref _review,null) is not {} review || !Fresh(review))return null;
        using var bootstrap=CancellationTokenSource.CreateLinkedTokenSource(ct);
        bootstrap.CancelAfter(TimeSpan.FromSeconds(45));
        var token=bootstrap.Token;
        var selected=review.Selected;
        var configured=_geometry?selected.ConfiguredGeometry:null;
        if(_geometry && configured is not {EligibleForRequest:true})return null;
        GeometryStatus(new(DevGeometryState.Starting,configured));
        bool Current()=>!token.IsCancellationRequested && selected.Current();
        var host=new SoulLinkNativeHostLease(requested.Id,selected.Target,requested,Current);
        if(!Current())return null;

        A3PinnedNativeBundle? module=OpenExact();
        IA3AuthorizedSocketLease? authority=null;
        ExistingRdpCredentialContext? credentials=null;
        nint handle=0;
        try
        {
            if(module==null || !AbiVerified(module) || !Current())return null;
            A3OwnerConfirmedSharedOnce? a3=null;
            A2OwnerConfirmedSharedOnce? a2=null;
            if(_slot==EnduranceSlot.A2)
            {
                if(review.A2==null || !review.A2.Matches(module.SnapshotA2Binding(selected.Target)))return null;
                a2=A2OwnerConfirmedSharedOnce.AfterExplicitSharedConsent(selected.Target);
                authority=a2;
            }
            else
            {
                if(!module.IsLocalBindingReady())return null;
                a3=A3OwnerConfirmedSharedOnce.AfterExplicitSharedConsent(selected.Target);
                authority=a3;
            }
            if(authority==null || !Current())return null;
            IA3AuthorizedSocketLease? socket=_slot==EnduranceSlot.A2
                ?a2?.ReserveWithoutOpening(host):a3?.ReserveWithoutOpening(host);
            if(socket==null || !socket.IsStillAuthorized(host))return null;
            credentials=new(selected.Consume,Current);
            var result=await credentials.ConsumeAsync((saved,scopedToken)=>
                Task.FromResult(_slot==EnduranceSlot.A2?
                    module!.StartBoundA2(host,socket,review.A2!,saved,scopedToken,configured,GeometryStatus):
                    module!.Activate(host,socket,saved,scopedToken,configured,GeometryStatus)),token)
                .ConfigureAwait(false);
            handle=result.Session;
            if(handle==0 || !Current() || !credentials.Consumed ||
                result.Width is <200 or >4096 || result.Height is <200 or >4096 ||
                (long)result.Width*result.Height>8_388_608)return null;
            var owned=module.HoldSustained(handle);
            module=null;handle=0;
            try{return new DevSustainSession(requested,owned,result.Width,result.Height);}
            catch{owned.Dispose();throw;}
        }
        finally
        {
            if(_geometry && ReadGeometryStatus().State==DevGeometryState.Starting)
                GeometryStatus(new(DevGeometryState.NativeStartFailed,configured));
            credentials?.Close();authority?.Dispose();
            try{if(handle!=0)module?.ReleaseOwned(handle);}
            finally{module?.Dispose();}
        }
    }
}
