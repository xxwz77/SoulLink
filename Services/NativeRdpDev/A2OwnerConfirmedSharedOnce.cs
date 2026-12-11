using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SoulLink.Services;

// A normal local TCP connection to the one enrolled test endpoint. This is owner-authorized use
// of a SHARED Windows listener, NOT isolation, a policy override or evidence about other sessions.
// Instances are created only by the second explicit user click after a displayed risk review.
internal sealed class A2OwnerConfirmedSharedOnce : IA3AuthorizedSocketLease
{
    private readonly SoulLinkNativeTarget _exact;
    private readonly DateTimeOffset _expires;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<CancellationToken,A3DevTrace?,(bool Ok, ulong Owned)> _takeNormalSocket;
    private SoulLinkNativeHostLease? _reservation;
    private int _transfer,_retired;

    private A2OwnerConfirmedSharedOnce(SoulLinkNativeTarget target,DateTimeOffset now,
        Func<DateTimeOffset> time,Func<CancellationToken,A3DevTrace?,(bool,ulong)> take)
    {
        _exact=target; _expires=now.AddMinutes(1); _now=time; _takeNormalSocket=take;
    }

    internal static A2OwnerConfirmedSharedOnce? AfterExplicitSharedConsent(SoulLinkNativeTarget exact)
    {
        if(string.IsNullOrWhiteSpace(exact.AccountId) || !BoundDevA2.Exact(exact)) return null;
        return new(exact,DateTimeOffset.UtcNow,()=>DateTimeOffset.UtcNow,
            (ct,trace)=>TakeNormalAuthorizedSocket(exact,ct,trace));
    }
#if A3_COMPOSED_FIXTURE
    internal static A2OwnerConfirmedSharedOnce ForNoSocketFixture(SoulLinkNativeTarget exact,
        Func<DateTimeOffset> time,Func<CancellationToken,(bool,ulong)> syntheticTake)=>
        new(exact,time(),time,(ct,_)=>syntheticTake(ct));
#endif

    public string ApprovedAccountId=>_exact.AccountId;
    // This path is owner-confirmed ordinary shared listener use, never isolation.
    public bool IsCurrentA2(SoulLinkNativeTarget target) =>
        target==_exact && Volatile.Read(ref _retired)==0 &&
        (_now()<_expires || Volatile.Read(ref _transfer)==1);

    public IA3AuthorizedSocketLease? ReserveWithoutOpening(SoulLinkNativeHostLease exact)
    {
        if(!IsCurrentA2(exact.Target) || !exact.IsCurrent() || _now()>=_expires ||
            Interlocked.CompareExchange(ref _reservation,exact,null)!=null) return null;
        return this;
    }

    public bool IsStillAuthorized(SoulLinkNativeHostLease exact) =>
        ReferenceEquals(Volatile.Read(ref _reservation),exact) && IsCurrentA2(exact.Target) &&
        Volatile.Read(ref _transfer)==0 && exact.IsCurrent();

    public bool TryTransferApprovedSocket(SoulLinkNativeHostLease exact,CancellationToken ct,out ulong ownedSocket)
    {
        ownedSocket=ulong.MaxValue;
        if(ct.IsCancellationRequested || !IsStillAuthorized(exact) || _now()>=_expires ||
            Interlocked.CompareExchange(ref _transfer,1,0)!=0) return false;
        // No re-dial even if Windows declines, the credential is rejected, or the network times out.
        try
        {
            if(ct.IsCancellationRequested || !exact.IsCurrent() || _now()>=_expires) return false;
            var result=_takeNormalSocket(ct,exact.Trace);
            if(!result.Ok || result.Owned is 0 or ulong.MaxValue) return false;
            ownedSocket=result.Owned;
            return true;
        }
        catch(SocketException) {exact.Trace?.Mark(A3DevMarker.SocketDeclined);return false;}
        catch(OperationCanceledException) {exact.Trace?.Mark(ct.IsCancellationRequested ? A3DevMarker.RevokedOrCancelled : A3DevMarker.SocketTimedOut);return false;}
    }

    private static (bool,ulong) TakeNormalAuthorizedSocket(SoulLinkNativeTarget exact,CancellationToken ct,A3DevTrace? trace)
    {
        // Exact target came from the installed DEV's vetted A2 profile and latterly
        // checked Windows listener proof. No DNS, redirects, guesses or second target.
        if(!BoundDevA2.Exact(exact) || !IPAddress.TryParse(exact.Host,out var ip)) return default;
        IPEndPoint approved=new(ip,exact.Port);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        trace?.Mark(A3DevMarker.SocketRequested);
        socket.ConnectAsync(approved,timeout.Token).AsTask().GetAwaiter().GetResult();
        timeout.Token.ThrowIfCancellationRequested();
        if(!approved.Equals(socket.RemoteEndPoint)) return default;
        var handle=socket.SafeHandle;
        if(handle.IsInvalid || handle.IsClosed) return default;
        ulong raw=unchecked((ulong)handle.DangerousGetHandle().ToInt64());
        if(raw is 0 or ulong.MaxValue) return default;
        // Sole live ownership moves to the v1 Windows connector in its immediate same-process call.
        trace?.Mark(A3DevMarker.SocketConnected);
        handle.SetHandleAsInvalid();
        return (true,raw);
    }

    public void Dispose()=>Interlocked.Exchange(ref _retired,1);
}