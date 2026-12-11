using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Rdp.NativeShell;
using SoulLink.Rdp.ViewerProof;

namespace SoulLink.Services;

// Trusted first-party runtime, not a string in config or an end-user checkbox. Its reservation
// must record actual independent isolation OR fresh explicitly approved shared-listener scope for this exact A3.
// The adapter has no API that creates, probes, or guesses a destination/socket.
internal enum A3SocketScope { IndependentlyIsolated, OwnerConfirmedSharedListener }

internal interface IA3AuthorizedRuntime
{
    A3SocketScope Scope { get; }
    string ApprovedAccountId { get; }
    bool IsCurrentA3(SoulLinkNativeTarget selected);
    IA3AuthorizedSocketLease? ReserveWithoutOpening(SoulLinkNativeHostLease exact);
}

internal interface IA3AuthorizedSocketLease : IDisposable
{
    bool IsStillAuthorized(SoulLinkNativeHostLease exact);
    bool TryTransferApprovedSocket(SoulLinkNativeHostLease exact,CancellationToken ct,out ulong ownedSocket);
}

internal interface IA3CandidateRuntime
{
    bool IsAvailableFor(SoulLinkNativeTarget target);
    Task<IA3CandidateReservation?> ReserveAsync(SoulLinkNativeHostLease host,CancellationToken ct);
}

internal interface IA3CandidateReservation : IDisposable
{
    Task<IA3CandidateSession?> ActivateAsync(ReadOnlyMemory<char> saved,CancellationToken ct);
}

internal interface IA3CandidateSession : IAsyncDisposable
{
    Task<A3FirstFrameCarrier> ReadFirstFrameAsync(CancellationToken ct);
}

internal sealed class PinnedA3CandidateRuntime(IA3AuthorizedRuntime authority,string verifiedBundleRoot)
    : IA3CandidateRuntime
{
    internal static bool Exact(SoulLinkNativeTarget target) =>
        target is { Host:"127.0.0.4", Port:3389, LocalDelivery:true } &&
        SoulLinkRdpNativeRoute.IsA3Profile(target.Profile) && SoulLinkRdpNativeRoute.IsA3Profile(target.Login);

    public bool IsAvailableFor(SoulLinkNativeTarget target) => Exact(target) &&
        authority.Scope is A3SocketScope.IndependentlyIsolated or A3SocketScope.OwnerConfirmedSharedListener &&
        target.AccountId==authority.ApprovedAccountId && authority.IsCurrentA3(target);

    public Task<IA3CandidateReservation?> ReserveAsync(SoulLinkNativeHostLease host,CancellationToken ct)=>
        Task.Run<IA3CandidateReservation?>(() =>
        {
            if(ct.IsCancellationRequested || !host.IsCurrent() || !IsAvailableFor(host.Target)) return null;
            host.Trace?.Mark(A3DevMarker.ScopeCurrent);
            var lease=authority.ReserveWithoutOpening(host);
            if(lease==null) {host.Trace?.Mark(A3DevMarker.ReservationRejected); return null;}
            A3PinnedNativeBundle? bundle=null;
            try
            {
                if(!lease.IsStillAuthorized(host) || ct.IsCancellationRequested || !host.IsCurrent()) return null;
                bundle=A3PinnedNativeBundle.Open(verifiedBundleRoot);
                if(bundle==null) {host.Trace?.Mark(A3DevMarker.NativeBundleRejected); return null;}
                if(!bundle.IsLocalBindingReady()){host.Trace?.Mark(A3DevMarker.OsBindingNotReady);return null;}
                host.Trace?.Mark(A3DevMarker.OsBindingReady);
                if(!lease.IsStillAuthorized(host) || ct.IsCancellationRequested || !host.IsCurrent()) return null;
                var reserved=new Reservation(host,lease,bundle);
                lease=null!; bundle=null;
                return reserved;
            }
            finally {bundle?.Dispose();lease?.Dispose();}
        });

    private sealed class Reservation(SoulLinkNativeHostLease host,IA3AuthorizedSocketLease lease,A3PinnedNativeBundle bundle)
        : IA3CandidateReservation
    {
        private int _used;
        private IA3AuthorizedSocketLease? _lease=lease;
        private A3PinnedNativeBundle? _bundle=bundle;
        public Task<IA3CandidateSession?> ActivateAsync(ReadOnlyMemory<char> saved,CancellationToken ct) =>
            Task.Run<IA3CandidateSession?>(() =>
            {
                if(Interlocked.Exchange(ref _used,1)!=0 || _lease is not { } approved || _bundle is not { } source ||
                    ct.IsCancellationRequested || !host.IsCurrent() || !approved.IsStillAuthorized(host)) return null;
                var opened=source.Activate(host,approved,saved,ct);
                if(opened.Session==0) return null;
                _bundle=null; _lease=null;
                return new OwnedSession(opened.Session,opened.Width,opened.Height,source,approved);
            });
        public void Dispose(){_bundle?.Dispose();_lease?.Dispose();_bundle=null;_lease=null;}
    }

    private sealed class OwnedSession(nint native,int width,int height,A3PinnedNativeBundle module,
        IA3AuthorizedSocketLease approved) : IA3CandidateSession
    {
        private readonly SemaphoreSlim _ownership=new(1,1);
        private nint _native=native;
        private int _retired;
        public async Task<A3FirstFrameCarrier> ReadFirstFrameAsync(CancellationToken ct)
        {
            await _ownership.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if(_native==0 || Volatile.Read(ref _retired)!=0) throw new OperationCanceledException();
                return await Task.Run(()=>module.ReadBorrowed(_native,width,height,ct)).ConfigureAwait(false);
            }
            finally { _ownership.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            if(Interlocked.Exchange(ref _retired,1)!=0) return;
            await _ownership.WaitAsync().ConfigureAwait(false);
            try { module.ReleaseOwned(_native); _native=0; }
            finally { module.Dispose(); approved.Dispose(); _ownership.Release(); }
        }
    }
}

internal sealed class SoulLinkA3ComposedBackend : ITrustedSoulLinkNativeBackend
{
    private readonly IA3CandidateRuntime runtime;
    private readonly Func<SoulLinkNativeTarget,bool> _targetPredicate;
    private readonly SoulLinkNativeCapability _expected;
    internal SoulLinkA3ComposedBackend(IA3CandidateRuntime runtime)
        : this(runtime,PinnedA3CandidateRuntime.Exact,SoulLinkNativeCapability.Required) {}
    private SoulLinkA3ComposedBackend(IA3CandidateRuntime runtime,Func<SoulLinkNativeTarget,bool> targetPredicate,
        SoulLinkNativeCapability expected)
    {
        this.runtime=runtime;_targetPredicate=targetPredicate;_expected=expected;
    }
    internal static SoulLinkA3ComposedBackend ForFirstPartyA2Preview(IA3CandidateRuntime runtime,
        Func<SoulLinkNativeTarget,bool> boundA2Target) =>
        new(runtime,target=>string.Equals(target.Profile,"A2",StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(target.Login,"A2",StringComparison.OrdinalIgnoreCase) && boundA2Target(target),
            SoulLinkNativeCapability.RequiredA2);
#if A3_COMPOSED_FIXTURE
    internal bool VerifyOfflineFixturePaint {get;init;}
#endif
    public SoulLinkNativeCapability CapabilitiesFor(SoulLinkNativeTarget target) =>
        _targetPredicate(target) && runtime.IsAvailableFor(target)
            ? _expected : SoulLinkNativeCapability.None;

    public async Task<SoulLinkNativeOpen> ConnectAsync(SoulLinkNativeHostLease host,ExistingRdpCredentialContext credential,
        CancellationToken ct)
    {
        SoulLinkNativeOpen Result(SoulLinkNativeStage phase,bool named=false)=>
            new(phase,Attempt:host.Attempt,WindowsLoginConfirmed:named);
        if(host.PresentationHost is not ContentControl view || ct.IsCancellationRequested || !host.IsCurrent() ||
            CapabilitiesFor(host.Target)!=_expected)
            return Result(SoulLinkNativeStage.Unavailable);
        using var reservation=await runtime.ReserveAsync(host,ct);
        if(reservation==null || ct.IsCancellationRequested || !host.IsCurrent()) return Result(SoulLinkNativeStage.Unavailable);
        IA3CandidateSession? owned=await credential.ConsumeAsync(reservation.ActivateAsync,ct);
        if(owned==null) return Result(SoulLinkNativeStage.Unavailable); // transport failure isn't proven credential rejection
        A3FirstFrameCarrier? carrier=null;
        VisualOwnership? visual=null;
        try
        {
            if(!host.IsCurrent()) return Result(SoulLinkNativeStage.Stale);
            host.Trace?.Mark(A3DevMarker.FrameReadEntered);
            try { carrier=await owned.ReadFirstFrameAsync(ct); }
            catch(OperationCanceledException){host.Trace?.Mark(A3DevMarker.RevokedOrCancelled);throw;}
            catch(Exception){host.Trace?.Mark(A3DevMarker.FrameReadFaulted);throw;}
            host.Trace?.FirstReadResult((uint)carrier.Stop,(uint)carrier.Notice,carrier.RejectedUpdate,carrier.RejectedBitmap);
            if(carrier.Stop==A3ReadStop.ProfileRejected) host.Trace?.Mark(A3DevMarker.FrameProfileRejected);
            if(carrier.Stop==A3ReadStop.ProfileNotProven) host.Trace?.Mark(A3DevMarker.FrameProfileNotProven);
            if(carrier.Stop==A3ReadStop.UnexpectedStaticChannel) host.Trace?.Mark(A3DevMarker.FrameUnexpectedStaticChannel);
            if(carrier.Stop==A3ReadStop.ActiveShareInvalid) host.Trace?.Mark(A3DevMarker.FrameActiveShareInvalid);
            if(carrier.Stop==A3ReadStop.SurfaceDimensionsRejected) host.Trace?.Mark(A3DevMarker.FrameSurfaceDimensionsRejected);
            if(carrier.Stop==A3ReadStop.SurfaceAllocationRejected) host.Trace?.Mark(A3DevMarker.FrameSurfaceAllocationRejected);
            if(carrier.Stop==A3ReadStop.UnexpectedWindowing) host.Trace?.Mark(A3DevMarker.FrameUnexpectedWindowing);
            if(carrier.Stop==A3ReadStop.AlreadyConsumed) host.Trace?.Mark(A3DevMarker.FrameAlreadyConsumed);
            if(carrier.Stop==A3ReadStop.Invalid) host.Trace?.Mark(A3DevMarker.FrameReadInvalid);
            if(carrier.Stop==A3ReadStop.Deadline) host.Trace?.Mark(A3DevMarker.FrameDeadline);
            if(carrier.Stop==A3ReadStop.Budget) host.Trace?.Mark(A3DevMarker.FramePacketBudget);
            if(carrier.Stop==A3ReadStop.Unsupported) host.Trace?.Mark(A3DevMarker.FrameUnsupported);
            if(carrier.Stop is A3ReadStop.Ended or A3ReadStop.Retired) host.Trace?.Mark(A3DevMarker.FrameReadEnded);
            if(carrier.Notice==A3LoginNotice.NamedAndMatched &&
                carrier.Stop is not (A3ReadStop.ServerLogonDeferred or A3ReadStop.ServerLogonFailed))
                host.Trace?.Mark(A3DevMarker.NamedLoginSeen);
            if(carrier.Notice==A3LoginNotice.Plain) host.Trace?.Mark(A3DevMarker.PlainNoticeOnly);
            if(carrier.Notice is A3LoginNotice.ServerFailure or A3LoginNotice.DifferentIdentity) host.Trace?.Mark(A3DevMarker.NamedLoginRejected);
            if(carrier.Stop==A3ReadStop.ServerErrorInfo) host.Trace?.Mark(A3DevMarker.FrameServerError);
            if(carrier.Stop==A3ReadStop.FramingFailure) host.Trace?.Mark(A3DevMarker.FrameFramingFailure);
            if(carrier.Stop==A3ReadStop.ServerMcsDisconnect) host.Trace?.Mark(A3DevMarker.FrameServerDisconnect);
            if(carrier.Stop==A3ReadStop.ServerLogonDeferred) host.Trace?.Mark(A3DevMarker.WindowsLogonDeferred);
            if(carrier.Stop==A3ReadStop.ServerLogonFailed) host.Trace?.Mark(A3DevMarker.WindowsLogonFailed);
            if(carrier.Notice==A3LoginNotice.ServerLogonContinuing) host.Trace?.Mark(A3DevMarker.WindowsLogonContinuing);
            if(carrier.Notice==A3LoginNotice.ServerNeedsUserAction) host.Trace?.Mark(A3DevMarker.WindowsLogonUserAction);
            if(carrier.Current) host.Trace?.Mark(A3DevMarker.CompleteFrameReceived);
            if(!host.IsCurrent()) return Result(SoulLinkNativeStage.Stale);
            // An unqualified server notification, even with pixels, is not an A3 Windows login.
            if(carrier.Stop==A3ReadStop.ServerLogonFailed ||
                carrier.Notice is A3LoginNotice.ServerFailure or A3LoginNotice.DifferentIdentity)
                return Result(SoulLinkNativeStage.Unavailable);
            if(carrier.Stop==A3ReadStop.ServerLogonDeferred || carrier.Notice!=A3LoginNotice.NamedAndMatched)
                return Result(SoulLinkNativeStage.Activated);
            if(!carrier.Current || carrier.Stop!=A3ReadStop.Ready)
                return Result(SoulLinkNativeStage.LoggedOn,named:true);
            var share=ActivatedNativeShare.FromVerifiedNativeRead(carrier);
            if(share==null) return Result(SoulLinkNativeStage.LoggedOn,named:true);
            visual=await view.Dispatcher.InvokeAsync(() =>
            {
                if(!host.IsCurrent() || ct.IsCancellationRequested || view.Content!=null) return null;
                var image=new Image(){Focusable=false};
                var surface=new NativePublicationSurface(image);
                var presentation=surface.TryBind(share);
                if(presentation==null){surface.Dispose();return null;}
                view.Content=image;
                return new VisualOwnership(view,image,surface,presentation,share);
            },DispatcherPriority.Send,ct).Task;
            if(visual==null) return Result(SoulLinkNativeStage.LoggedOn,named:true);
            var submitted=await carrier.Publish(visual.Lease,share,ct);
            if(submitted!=PublicationResult.Accepted || !host.IsCurrent()) return Result(SoulLinkNativeStage.LoggedOn,named:true);
            host.Trace?.Mark(A3DevMarker.WpfSubmitted);
            var candidateVisual=visual;
            bool painted=await view.Dispatcher.InvokeAsync(() =>
            {
                if(!host.IsCurrent() || ct.IsCancellationRequested || !carrier.Current ||
                    !ReferenceEquals(view.Content,candidateVisual.Image) ||
                    candidateVisual.Lease.Inspect().Graphics.DisplayedRevision is not >0 ||
                    candidateVisual.Image.Source is not BitmapSource bmp ||
                    bmp.PixelWidth!=carrier.Route.Width || bmp.PixelHeight!=carrier.Route.Height)
                    return false;
#if A3_COMPOSED_FIXTURE
                if(VerifyOfflineFixturePaint)
                {
                    candidateVisual.Image.Measure(new Size(bmp.PixelWidth,bmp.PixelHeight));
                    candidateVisual.Image.Arrange(new Rect(0,0,bmp.PixelWidth,bmp.PixelHeight));
                    var target=new RenderTargetBitmap(bmp.PixelWidth,bmp.PixelHeight,96,96,PixelFormats.Pbgra32);
                    target.Render(candidateVisual.Image);
                    view.Tag=target; // test can compare all actual rendered pixels
                    return true;
                }
#endif
                return candidateVisual.Image.IsVisible && candidateVisual.Image.ActualWidth>0 &&
                    candidateVisual.Image.ActualHeight>0 && PresentationSource.FromVisual(candidateVisual.Image)!=null;
            },DispatcherPriority.ApplicationIdle,ct).Task;
            if(!painted || !host.IsCurrent()) {host.Trace?.Mark(A3DevMarker.PaintNotVerified); return Result(SoulLinkNativeStage.LoggedOn,named:true);}
            host.Trace?.Mark(A3DevMarker.FirstFramePainted);
            var ready=new RetainedA3Session(owned,carrier,visual);
            owned=null; carrier=null; visual=null;
            return new(SoulLinkNativeStage.Ready,ready,host.Attempt,WindowsLoginConfirmed:true,FirstFramePresented:true);
        }
        finally
        {
            carrier?.Retire();
            try { if(visual!=null) await visual.DisposeAsync(); }
            finally { if(owned!=null) await owned.DisposeAsync(); }
        }
    }

    private sealed class VisualOwnership(ContentControl host,Image image,NativePublicationSurface surface,
        PublicationLease lease,ActivatedNativeShare share) : IAsyncDisposable
    {
        private int _closed;
        internal Image Image=>image;
        internal PublicationLease Lease=>lease;

        public async ValueTask DisposeAsync()
        {
            if(Interlocked.Exchange(ref _closed,1)!=0 || host.Dispatcher.HasShutdownStarted) return;
            await host.Dispatcher.InvokeAsync(() =>
            {
                lease.OnOwnerTransportLost(share);
                if(ReferenceEquals(host.Content,image)) host.Content=null;
                surface.Dispose();
            },DispatcherPriority.Send).Task;
        }
    }

    private sealed class RetainedA3Session(IA3CandidateSession own,A3FirstFrameCarrier carrier,VisualOwnership view)
        : ITrustedSoulLinkNativeSession
    {
        private int _closed;
        public async ValueTask DisposeAsync()
        {
            if(Interlocked.Exchange(ref _closed,1)!=0) return;
            carrier.Retire();
            try {await view.DisposeAsync();}
            finally {await own.DisposeAsync();}
        }
    }
}