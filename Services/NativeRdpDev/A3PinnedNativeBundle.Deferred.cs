using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SoulLink.Services;

internal readonly record struct DeferredPeerEvidence(string OsSha256, string PeerSha256)
{
    internal bool Valid => IsHash(OsSha256) && IsHash(PeerSha256);
    internal static bool IsHash(string? hash) => hash is {Length:64} && !hash.Equals(new string('0',64),StringComparison.Ordinal) &&
        System.Linq.Enumerable.All(hash,c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public override string ToString() => nameof(DeferredPeerEvidence);
}

internal sealed partial class A3PinnedNativeBundle
{
    internal const string DeferredPackageDirectory = "rdp-native-deferred-reviewed";
    internal const string DeferredPackageHash = "6E709B889CB7CBB36160851E18EEF609DF115A566730F3671024BA88477C4F8D";
    internal const string DeferredV7Hash = "DAAF01D9A6A631A8A240A35CE369B23D07D4B950D1A569D12364F2E1CF474624";
    internal const string DeferredV4Hash = "7DF0B4C83BFD99D8866161A71CCCEC6279C83A3D184AB300E7C87D6E73BBE0FC";
    internal const string ConfiguredTargetsV1Hash = "AAE85697693046985E2B6E448CB046853F039B205AD7D7F242927690BA5783CE";
    internal const string LegacyDeferredPackageHash = "397B2FE2B9B0EF6DA9F28B26A48052A917474FB6B1601E127855940A402E4D5B";
    internal const string LibUnwindHash = "507DBA40B5C12E8D9C0B39B8CE745D53E37FCBDA2D0CC5F5E769105610DA4C12";
    internal const string LibCppHash = "FA915E3A0506E68FCF5EB138BA2B32AE948A41081E1DEF67E3DD23A07FE8C9C6";
    private const string DeferredSnapshotExport="sl_native_local_deferred_projection_v1";
    private const string DeferredStartExport="sl_native_login_local_deferred_geometry_v1";
    private const string ConfiguredLocalUserExport = "sl_native_configured_local_user_v1";
    private const uint DeferredAbi=0x534c0002;
    [StructLayout(LayoutKind.Sequential)]
    private struct DeferredRequest
    {
        public uint Size, Abi, Role, Reserved;
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=64)] public byte[] Evidence;
        public nint Context, Supply;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint SnapshotDeferred(ref StartRequest envelope,uint role,nint report);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StartDeferred(ref StartRequest envelope,ref DeferredRequest approval,
        ushort width,ushort height,out StartReply report);

    internal static A3PinnedNativeBundle? OpenDeferred(string root,EnduranceSlot slot) =>
        slot is EnduranceSlot.A2 or EnduranceSlot.A3
            ?OpenPinned(root,slot==EnduranceSlot.A2,true,true,true,true,
                a3InputWakeCandidate:slot==EnduranceSlot.A3 && UseA3InputWakeCandidate):null;
    internal bool VerifyDeferredAbiWithoutSocket() =>
        _deferred && VerifyOutputAbiWithoutSocket() && Marshal.SizeOf<DeferredRequest>()==96 &&
        Has(DeferredSnapshotExport) && Has(DeferredStartExport) &&
        Has("sl_native_local_deferred_abi_v1") && Call("sl_native_local_deferred_abi_v1")==DeferredAbi &&
        Has("sl_native_local_deferred_input_size_v1") && Call("sl_native_local_deferred_input_size_v1")==96;

    private uint ExactRole(SoulLinkNativeTarget exact)
    {
        if (!_a2Only) return PinnedA3CandidateRuntime.Exact(exact) ? 3u : 0u;
        if (BoundDevA2.Exact(exact)) return 2u;
        if (!NativeRdpTargetConfiguration.IsExact(exact) || !Has(ConfiguredLocalUserExport) ||
            Call(ConfiguredLocalUserExport) != 1) return 0;
        return exact.LocalDelivery ? 4u : 5u;
    }

    internal DeferredPeerEvidence? SnapshotDeferredPeer(SoulLinkNativeTarget exact)
    {
        uint role=ExactRole(exact);
        if(role==0 || !VerifyDeferredAbiWithoutSocket())return null;
        if(role==5) return NativeRdpTargetConfiguration.ConfiguredPeer(exact);
        var pins=new List<GCHandle>();
        try
        {
            var output=new byte[64];
            var native=BuildDeferredEnvelope(exact,pins);
            uint status=Get<SnapshotDeferred>(DeferredSnapshotExport)(ref native,role,PinForDeferred(output,pins).Pointer);
            var evidence=new DeferredPeerEvidence(Lower(output.AsSpan(0,32)),Lower(output.AsSpan(32,32)));
            return status==0 && evidence.Valid?evidence:null;
        }
        finally {foreach(var p in pins)p.Free();}
    }

    internal (uint Status, nint Session, DevRdpRasterSize? Negotiated) StartApprovedDeferred(SoulLinkNativeTarget exact,
        DevRdpRasterSize requested,DeferredPeerEvidence evidence,Socket socket,NativeDeferredCredentialGate gate,
        Func<bool> current,CancellationToken token,bool retainedGfx=false)
    {
        uint role=ExactRole(exact);
        string retainedExport=role switch
        {
            2 => "sl_native_login_local_a2_retained_gfx_v1",
            3 => "sl_native_login_local_a3_retained_gfx_v1",
            4 => "sl_native_login_local_configured_retained_gfx_v1",
            _ => ""
        };
        var pins=new List<GCHandle>();
        try
        {
            if(role==0 || !requested.EligibleForRequest || !evidence.Valid || !VerifyDeferredAbiWithoutSocket() ||
                token.IsCancellationRequested || !current()) return default;
            if(retainedGfx && (retainedExport.Length==0 || !Has(retainedExport) || !VerifyOutputAbiWithoutSocket()))return default;
            if(socket.RemoteEndPoint is not IPEndPoint endpoint || endpoint.Port != exact.Port) return default;
            if(role==5)
            {
                if(NativeRdpTargetConfiguration.ConfiguredPeer(exact)!=evidence) return default;
            }
            else if(!IPAddress.TryParse(exact.Host,out var ip) || !endpoint.Address.Equals(ip)) return default;
            var envelope=BuildDeferredEnvelope(exact,pins);
            if(role==5)
            {
                envelope.Endpoint=PinForDeferred(Encoding.ASCII.GetBytes(endpoint.ToString()),pins);
                envelope.TargetDomain=PinForDeferred(Encoding.UTF8.GetBytes(exact.Domain ?? ""),pins);
                envelope.CertificateDns=PinForDeferred(Encoding.ASCII.GetBytes(exact.Host),pins);
            }
            NativeDeferredCredentialGate.SupplyExport callback=gate.Supply;
            var start=Get<StartDeferred>(retainedGfx?retainedExport:DeferredStartExport);
            var bytes=Convert.FromHexString(evidence.OsSha256+evidence.PeerSha256);
            var request=new DeferredRequest{Size=96,Abi=DeferredAbi,Role=role,Evidence=bytes,
                Supply=Marshal.GetFunctionPointerForDelegate(callback)};
            var handle=socket.SafeHandle;
            if(handle.IsClosed || handle.IsInvalid || token.IsCancellationRequested || !current())return default;
            envelope.OwnedSocket=unchecked((ulong)handle.DangerousGetHandle().ToInt64());
            if(envelope.OwnedSocket is 0 or ulong.MaxValue)return default;
            handle.SetHandleAsInvalid(); // the ABI owns and disposes this exact transport from this point
            uint status=start(ref envelope,ref request,requested.Width,requested.Height,out var reply);
            GC.KeepAlive(callback);
            var observed=DevRdpRasterSize.Observed(reply.Width,reply.Height);
            bool accepted=status==0x200 && reply.Status==status && observed==requested && reply.Session!=0 &&
                !token.IsCancellationRequested && current();
            if(!accepted && reply.Session!=0)ReleaseOwned(reply.Session);
            return (status,accepted?reply.Session:0,status==reply.Status?observed:null);
        }
        finally {foreach(var p in pins)p.Free();}
    }

    private static StartRequest BuildDeferredEnvelope(SoulLinkNativeTarget exact,List<GCHandle> pins)=>new()
    {
        Size=128,AbiVersion=Abi,OwnedSocket=ulong.MaxValue,
        Endpoint=PinForDeferred(Encoding.ASCII.GetBytes(exact.Host+":"+exact.Port.ToString(CultureInfo.InvariantCulture)),pins),
        TargetName=PinForDeferred(Encoding.UTF8.GetBytes(exact.Login),pins),
        TargetDomain=PinForDeferred(Encoding.UTF8.GetBytes(Environment.MachineName),pins)
    };
    private static NativeBytes PinForDeferred(byte[] bytes,List<GCHandle> pins)
    {
        var pinned=GCHandle.Alloc(bytes,GCHandleType.Pinned); pins.Add(pinned);
        return new(){Pointer=pinned.AddrOfPinnedObject(),Length=(nuint)bytes.Length};
    }
    private static string Lower(ReadOnlySpan<byte> input)=>Convert.ToHexStringLower(input);
}
