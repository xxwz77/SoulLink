using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Rdp.NativeShell;

namespace SoulLink.Services;

// This internal surface is implemented by the hash-pinned A2 DLL carrier, not
// plug-ins, command arguments, source settings, or an alternate credential store.
internal sealed class A2ListenerBindingProof
{
    private readonly byte[] _digest;
    private A2ListenerBindingProof(ReadOnlySpan<byte> digest)=>_digest=digest.ToArray();
    internal static A2ListenerBindingProof? FromVerifiedModule(ReadOnlySpan<byte> digest)
    {
        if(digest.Length!=32) return null;
        byte any=0;foreach(byte value in digest) any|=value;
        return any==0?null:new(digest);
    }
    internal bool Matches(A2ListenerBindingProof? other)=>
        other!=null && CryptographicOperations.FixedTimeEquals(_digest,other._digest);
    internal void CopyDigest(Span<byte> destination)=>_digest.CopyTo(destination);
    public override string ToString()=>nameof(A2ListenerBindingProof);
}

internal interface IA2VerifiedNativeModule : IDisposable
{
    A2ListenerBindingProof? ReadCurrentWindowsBinding(SoulLinkNativeTarget selected);
    (nint Session,int Width,int Height) ActivateA2(SoulLinkNativeHostLease host,IA3AuthorizedSocketLease approved,
        A2ListenerBindingProof expected,ReadOnlyMemory<char> saved,CancellationToken cancellation);
    A3FirstFrameCarrier ReadBorrowed(nint session,int width,int height,CancellationToken cancellation);
    void ReleaseOwned(nint session);
}

internal sealed class A2ReviewedPreviewModule(Func<IA2VerifiedNativeModule?> openPinnedModule) : IA2FirstPartyPreviewModule
{
    public A2ListenerBindingProof? CheckExactLocalBinding(SoulLinkNativeTarget configured)
    {
        if(!BoundDevA2.Exact(configured)) return null;
        using var module=openPinnedModule();
        return module?.ReadCurrentWindowsBinding(configured);
    }

    public ITrustedSoulLinkNativeBackend? CreateBackendAfterConsent(SoulLinkNativeTarget configured,
        A2ListenerBindingProof reviewedProof)
    {
        var authority=A2OwnerConfirmedSharedOnce.AfterExplicitSharedConsent(configured);
        if(authority==null) return null;
        return SoulLinkA3ComposedBackend.ForFirstPartyA2Preview(
            new CandidateRuntime(authority,reviewedProof,openPinnedModule),BoundDevA2.Exact);
    }

    private sealed class CandidateRuntime(A2OwnerConfirmedSharedOnce authority,A2ListenerBindingProof reviewedProof,
        Func<IA2VerifiedNativeModule?> open)
        : IA3CandidateRuntime
    {
        public bool IsAvailableFor(SoulLinkNativeTarget target)=>
            BoundDevA2.Exact(target) && target.AccountId==authority.ApprovedAccountId && authority.IsCurrentA2(target);

        public Task<IA3CandidateReservation?> ReserveAsync(SoulLinkNativeHostLease host,CancellationToken ct)=>
            Task.Run<IA3CandidateReservation?>(()=>
            {
                if(ct.IsCancellationRequested || !host.IsCurrent() || !IsAvailableFor(host.Target)) return null;
                host.Trace?.Mark(A3DevMarker.ScopeCurrent);
                var lease=authority.ReserveWithoutOpening(host);
                if(lease==null){host.Trace?.Mark(A3DevMarker.ReservationRejected);return null;}
                IA2VerifiedNativeModule? current=null;
                try
                {
                    if(!lease.IsStillAuthorized(host) || ct.IsCancellationRequested || !host.IsCurrent()) return null;
                    current=open();
                    if(current==null){host.Trace?.Mark(A3DevMarker.NativeBundleRejected);return null;}
                    // This step must prove the configured endpoint and current Windows listener
                    // and certificate independently before invoking the credential continuation.
                    if(!reviewedProof.Matches(current.ReadCurrentWindowsBinding(host.Target)))
                    {host.Trace?.Mark(A3DevMarker.OsBindingNotReady);return null;}
                    host.Trace?.Mark(A3DevMarker.OsBindingReady);
                    if(!lease.IsStillAuthorized(host) || ct.IsCancellationRequested || !host.IsCurrent()) return null;
                    var result=new Reservation(host,lease,reviewedProof,current);
                    lease=null;current=null;
                    return result;
                }
                finally {current?.Dispose();lease?.Dispose();}
            });

        private sealed class Reservation(SoulLinkNativeHostLease host,IA3AuthorizedSocketLease lease,
            A2ListenerBindingProof reviewedProof,IA2VerifiedNativeModule module)
            : IA3CandidateReservation
        {
            private int _used;
            private IA3AuthorizedSocketLease? _lease=lease;
            private IA2VerifiedNativeModule? _module=module;
            public Task<IA3CandidateSession?> ActivateAsync(ReadOnlyMemory<char> saved,CancellationToken ct) =>
                Task.Run<IA3CandidateSession?>(()=>
                {
                    if(Interlocked.Exchange(ref _used,1)!=0 || _lease is not {} approval || _module is not {} native ||
                       ct.IsCancellationRequested || !approval.IsStillAuthorized(host) || !host.IsCurrent()) return null;
                    if(!reviewedProof.Matches(native.ReadCurrentWindowsBinding(host.Target))) return null;
                    var opened=native.ActivateA2(host,approval,reviewedProof,saved,ct);
                    if(opened.Session==0) return null;
                    _module=null;_lease=null;
                    return new Owned(opened.Session,opened.Width,opened.Height,native,approval);
                });
            public void Dispose(){_module?.Dispose();_lease?.Dispose();_module=null;_lease=null;}
        }

        private sealed class Owned(nint session,int width,int height,IA2VerifiedNativeModule module,IA3AuthorizedSocketLease approved)
            : IA3CandidateSession
        {
            private readonly SemaphoreSlim _ownership=new(1,1);
            private nint _native=session;
            private int _retired;
            public async Task<A3FirstFrameCarrier> ReadFirstFrameAsync(CancellationToken ct)
            {
                await _ownership.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if(_native==0 || Volatile.Read(ref _retired)!=0) throw new OperationCanceledException();
                    return await Task.Run(()=>module.ReadBorrowed(_native,width,height,ct)).ConfigureAwait(false);
                }
                finally {_ownership.Release();}
            }
            public async ValueTask DisposeAsync()
            {
                if(Interlocked.Exchange(ref _retired,1)!=0) return;
                await _ownership.WaitAsync().ConfigureAwait(false);
                try {module.ReleaseOwned(_native);_native=0;}
                finally {module.Dispose();approved.Dispose();_ownership.Release();}
            }
        }
    }
}
