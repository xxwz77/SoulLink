using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Managed half of the exact native TLS continuation. The native runner calls
// Supply only after its held-socket platform/listener/OS verification. This
// class cannot create approvals, find credentials, load a DLL, or dial.
internal sealed class NativeDeferredCredentialGate
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaxBytes = 1024;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate uint SupplyExport(nint context, nint verifiedPeerLeaf32, nint destination, nuint capacity, nint written);

    private sealed record Grant(ExistingRdpCredentialContext? Credential, Func<bool> Current,byte[]? WorkerUtf8=null);
    private readonly NativeTabApproval _approval;
    private readonly byte[] _expectedLeaf;
    private readonly Guid _transport;
    private readonly CancellationToken _lifetime;
    private readonly TimeSpan _gateBudget;
    private readonly TaskCompletionSource<NativePeerProof?> _peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Grant?> _grant = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _seen, _retired;

    internal NativeDeferredCredentialGate(NativeTabApproval approval, Guid transport, CancellationToken lifetime,
        TimeSpan? fixtureGateBudget = null)
    {
        if (!approval.ValidFor(approval.Target) || transport == Guid.Empty) throw new ArgumentException("Invalid exact scope");
        _expectedLeaf = Convert.FromHexString(approval.PeerSha256);
        (_approval, _transport, _lifetime) = (approval, transport, lifetime);
        _gateBudget = fixtureGateBudget ?? TimeSpan.FromSeconds(2);
        if (_gateBudget <= TimeSpan.Zero || _gateBudget > TimeSpan.FromSeconds(2)) throw new ArgumentOutOfRangeException(nameof(fixtureGateBudget));
    }

    internal Task<NativePeerProof?> ReadHeldPeerAsync(CancellationToken token) => _peer.Task.WaitAsync(token);

    internal bool Authorize(NativePeerProof exact, ExistingRdpCredentialContext credential, Func<bool> current)
    {
        return IsLive() && _peer.Task.IsCompletedSuccessfully && _peer.Task.Result is {} proof &&
            proof == exact && SafeCurrent(current) && _grant.TrySetResult(new(credential, current));
    }

#if NATIVE_RDP_CONNECTION_WORKER
    // This byte buffer comes only from the authenticated parent after it
    // verified this exact held TLS proof and consumed its original ticket.
    internal bool AuthorizeWorker(NativePeerProof exact,byte[] oneShotUtf8,Func<bool> current)
    {
        var bytes=oneShotUtf8.AsSpan();
        return bytes.Length is >0 and <=MaxBytes && bytes.IndexOfAny((byte)0,(byte)10,(byte)13)<0 &&
            IsLive() && _peer.Task.IsCompletedSuccessfully && _peer.Task.Result==exact && SafeCurrent(current) &&
            _grant.TrySetResult(new(null,current,oneShotUtf8));
    }
#endif

    internal void Retire()
    {
        Interlocked.Exchange(ref _retired, 1);
        _grant.TrySetResult(null);
        _peer.TrySetResult(null);
    }

    // Callback is synchronous for the sole native worker. No UI or prompt may
    // run here. A current-scope callback, not a flag/receipt, backs each read.
    // The native runner must root this delegate and all memory until it returns.
    internal uint Supply(nint context, nint verifiedPeerLeaf32, nint destination, nuint capacity, nint written)
    {
        const uint Refused = 1;
        if (written == 0) return Refused;
        bool ownsContinuation = false;
        try
        {
            Marshal.WriteIntPtr(written, 0);
            if (context != 0 || verifiedPeerLeaf32 == 0 || destination == 0 || capacity != MaxBytes || !IsLive() ||
                Interlocked.CompareExchange(ref _seen, 1, 0) != 0) return Refused;
            ownsContinuation = true;
            Span<byte> actual = stackalloc byte[32];
            for (int i = 0; i < actual.Length; i++) actual[i] = Marshal.ReadByte(verifiedPeerLeaf32, i);
            if (!CryptographicOperations.FixedTimeEquals(actual, _expectedLeaf)) { Retire(); return Refused; }
            if (!_peer.TrySetResult(new NativePeerProof(_approval, _transport, _approval.PeerSha256))) return Refused;
            using var gate = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            gate.CancelAfter(_gateBudget);
            var grant = _grant.Task.WaitAsync(gate.Token).GetAwaiter().GetResult();
            if (grant is null || !LiveGrant()) return Refused;
            if(grant.WorkerUtf8 is {} singleUse)
            {
                Marshal.Copy(singleUse,0,destination,singleUse.Length);
                if(!LiveGrant())return Refused;
                Marshal.WriteIntPtr(written,(nint)singleUse.Length);
                return 0;
            }
            return grant.Credential!.ConsumeAsync((saved, token) =>
            {
                if (!LiveGrant() || token.IsCancellationRequested) return Task.FromResult(Refused);
                int count = StrictUtf8.GetByteCount(saved.Span);
                if (count is 0 or > MaxBytes) return Task.FromResult(Refused);
                byte[] encoded = new byte[count];
                try
                {
                    if (StrictUtf8.GetBytes(saved.Span, encoded) != count || !LiveGrant()) return Task.FromResult(Refused);
                    Marshal.Copy(encoded, 0, destination, count);
                    if (!LiveGrant()) return Task.FromResult(Refused); // no published length
                    Marshal.WriteIntPtr(written, (nint)count);
                    return Task.FromResult(0u);
                }
                finally { CryptographicOperations.ZeroMemory(encoded); }
            }, gate.Token).GetAwaiter().GetResult();
            bool LiveGrant() => IsLive() && !gate.IsCancellationRequested && grant is {} value && SafeCurrent(value.Current);
        }
        catch (Exception) { return Refused; } // never unwind across the native boundary
        finally { if (ownsContinuation) Retire(); }
    }

    private bool IsLive() => Volatile.Read(ref _retired) == 0 && !_lifetime.IsCancellationRequested;
    private static bool SafeCurrent(Func<bool> current)
    { try { return current(); } catch (Exception) { return false; } }
}
