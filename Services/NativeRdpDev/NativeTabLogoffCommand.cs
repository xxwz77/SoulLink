using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal readonly record struct SameStreamSessionHint(ulong TransportEpoch,ulong ShareEpoch,uint ShareId,uint SessionId)
{
    internal bool Valid=>TransportEpoch>0 && ShareEpoch>0 && ShareId>0 && SessionId is >0 and <=int.MaxValue;
    public override string ToString()=>nameof(SameStreamSessionHint);
}

internal interface IExactWindowsSessionHint
{
    SameStreamSessionHint? ReadWindowsSessionHint();
}
internal enum NativeLogoffOutcome { Unavailable, Cancelled, Changed, Confirmed, Unconfirmed }

internal sealed class NativeTabLogoffCommand
{
    internal sealed record Owner(
        NativePeerProof Peer,SameStreamSessionHint Wire,RdpSessionOperation.Session Windows,int HostSession)
    {
        public override string ToString()=>nameof(Owner);
    }

    internal static Owner? Prepare(NativePeerProof exact,SameStreamSessionHint hint,int host,uint console,
        Func<string,string?> resolveSid,Func<int,RdpSessionOperation.Session?> inspect)
    {
        if(exact.Approval is not {} approval)return null;
        var target=approval.Target;
        if(exact.TransportId==Guid.Empty || !approval.ValidFor(target) ||
            exact.PeerSha256!=approval.PeerSha256 || !target.LocalDelivery ||
            string.IsNullOrWhiteSpace(target.Profile) || !hint.Valid || host<=0 ||
            hint.SessionId==host || hint.SessionId==console || !IPAddress.TryParse(target.Host,out var address) ||
            address.AddressFamily!=AddressFamily.InterNetwork || !IPAddress.IsLoopback(address))
            return null;
        string? owner=resolveSid(target.Profile);
        if(string.IsNullOrEmpty(owner) || !string.Equals(owner,resolveSid(target.Login),StringComparison.Ordinal) ||
            inspect((int)hint.SessionId) is not {} session || session.Id!=hint.SessionId ||
            !string.Equals(session.OwnerSid,owner,StringComparison.Ordinal) || !SafeActive(session,host,console))
            return null;
        return new(exact,hint,session,host);
    }

    internal static bool SameWindows(Owner owner,uint console,Func<int,RdpSessionOperation.Session?> inspect)=>
        inspect(owner.Windows.Id) is {} now && now.Id==owner.Windows.Id &&
        now.LogonTime==owner.Windows.LogonTime && string.Equals(now.OwnerSid,owner.Windows.OwnerSid,StringComparison.Ordinal) &&
        SafeActive(now,owner.HostSession,console);

    private static bool SafeActive(RdpSessionOperation.Session s,int host,uint console)=>
        s.Id!=host && s.State=="Active" && RdpSessionOperation.IsSafeRdp(s,console);

    // Scoped, one shot. Cancelling the dialog never changes retry or touches
    // the Windows action port; an indeterminate reply is never retried.
    internal static async Task<NativeLogoffOutcome> ExecuteAsync(Owner? owner,Func<Owner,bool> current,
        Func<Owner,bool> confirm,Func<Owner,bool> reserveAfterConsent,
        Func<Owner,Func<bool>,Task<bool>> requestAndConfirm)
    {
        if(owner==null || !current(owner))return NativeLogoffOutcome.Unavailable;
        if(!confirm(owner))return NativeLogoffOutcome.Cancelled;
        if(!current(owner) || !reserveAfterConsent(owner) || !current(owner))return NativeLogoffOutcome.Changed;
        try
        {
            bool done=await requestAndConfirm(owner,()=>current(owner)).ConfigureAwait(true);
            return done?NativeLogoffOutcome.Confirmed:NativeLogoffOutcome.Unconfirmed;
        }
        catch(Exception){return NativeLogoffOutcome.Unconfirmed;}
    }
}
