#if NATIVE_A3_RETAINED_GPU
using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    private const string A3GpuDll = "soullink_official_login_a3_gpu.dll";
    internal static bool HasStagedGpu(string root)=>System.IO.File.Exists(System.IO.Path.Combine(root,A3GpuDll));
    internal const string A3GpuHash = "3A6B68EB914E4D372A0E4F7BDCAECD166CBC9B54AC452579CF88BDD4CA81AB58";
    internal const string A3GpuV7Hash = "6ECC40112EBBF14A67484A02EE3F03AD98C854A1623CD2D921D153EA7D70E131";
    internal const string A3GpuV6Hash = "6B7A61E9A1DA515E3ADAC7A320BCE270AB1A52B605E431FF617A62E246ED751D";
    internal const string A3GpuV5Hash = "02D16A9BDCC402CFA2F8006CA5E58475B77A80C12517F73C3CEA9A7FFEAC003A";
    internal const string A3GpuV4Hash = "55A957B42AD33A9136B3B0686ADF4EAF39C9A9094B7420D12DF4836F248DB0FA";
    internal const string A3GpuV3Hash = "0F03391776CCD36689F4D0B5AB05C86E852EEDF8FC01D54B280509339D6A183D";
    internal const string A3GpuV2Hash = "9912F590DFB5ACF146CF35B528817D9E593FB9210A353E1323BA5C84871C6915";
    internal const string A3GpuV1Hash = "AC7C5B814F958F9AB004A5939FA6AAFE1B5F5442817957D6EB90221FD2861C44";
    private const string A3GpuStart = "sl_native_login_local_a3_gpu_gfx_v1";
    private const string A2GpuStart = "sl_native_login_local_a2_gpu_gfx_v1";
    private const string A3GpuStatus = "sl_native_a3_gpu_gfx_status_v1";
    private const string GpuSetReduced = "sl_native_retained_gpu_set_reduced_v1";
    private const string GpuRepaintFrozen = "sl_native_retained_gpu_repaint_frozen_v1";
    private const string GpuOutputPoll = "sl_native_retained_gpu_output_poll_v1";
    private const string GpuManualPolicy = "sl_native_retained_gfx_manual_input_policy_v1";
    private const string GpuManualEvidenceSize = "sl_native_retained_gfx_manual_evidence_size_v1";
    private const string GpuManualEvidence = "sl_native_retained_gfx_manual_evidence_v1";

    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuReadout
    {
        public uint Size, Abi, Offer, CapVersion, CapFlags, CapLength, LastWireCodec, CodecMask;
        public uint Reason, Hresult, MfStage, LastSurfaceId, LastFrameId, TextureWidth, TextureHeight, TextureSlice;
        public uint DecoderCalls, DecodedUnits, Presented, Dropped, SameDeviceCopies, Dispatches, MixedRegions, CpuReadbacks;
        public ulong Generation, PresentSequence;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StartGpu(ref StartRequest envelope, ref DeferredRequest approval,
        ushort width, ushort height, uint luidLow, int luidHigh, nuint hwnd, uint offer, out StartReply report);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ReadGpu(nint session, out GpuReadout reply, uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint SetGpuReduced(nint session, uint reduced);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint RepaintGpuFrozen(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PollGpuOutput(nint session, out DevNativeOutputReply reply, ulong after, uint wait, uint intent);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ReadGpuManual(nint session, out GpuManualReadout reply);

    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuManualReadout
    {
        public uint Size, Status;
        public ulong Transport, ShareEpoch;
        public uint Share, Reserved;
        public ulong Generation, Floor, Published;
    }

    private bool _integratedGraphics;

    internal static A3PinnedNativeBundle? OpenCpuGfx(string root, EnduranceSlot slot)
    {
        var bundle = OpenRetainedGpu(root, slot);
        if (bundle == null) return null;
        if (bundle._integratedGraphics && bundle.TryLoadWindowsSessionHint() != null &&
            bundle.Has(slot==EnduranceSlot.A2 ? "sl_native_login_local_a2_retained_gfx_v1" : "sl_native_login_local_a3_retained_gfx_v1"))
            return bundle;
        bundle.Dispose();
        return null;
    }

    internal Func<GpuManualReadout> BindCpuGfxProof(nint session)
    {
        var read = Get<ReadGpuManual>(GpuManualEvidence);
        return () => read(session, out var proof) == 0 ? proof : default;
    }

    internal static A3PinnedNativeBundle? OpenRetainedGpu(string root,EnduranceSlot slot)
    {
        if (slot is not (EnduranceSlot.A2 or EnduranceSlot.A3)) return null;
        bool a2 = slot == EnduranceSlot.A2;
        var bundle = OpenPinned(root, a2, true, true, true, true, a3Gpu: true);
        if (bundle is null) return null;
        if (Marshal.SizeOf<GpuReadout>() == 112 && bundle.VerifyDeferredAbiWithoutSocket() &&
            bundle.Has(a2 ? A2GpuStart : A3GpuStart) && bundle.Has(A3GpuStatus) && bundle.HasGpuManualAbi()) return bundle;
        bundle.Dispose();
        return null;
    }

    internal (uint Status, nint Session, DevRdpRasterSize? Negotiated) StartApprovedGpu(SoulLinkNativeTarget exact,
        DevRdpRasterSize requested, DeferredPeerEvidence evidence, Socket socket, NativeDeferredCredentialGate gate,
        uint adapterLow,int adapterHigh,nint hwnd,uint offer,Func<bool> current,CancellationToken token)
    {
        uint role = ExactRole(exact);
        if (role == 0 || hwnd == 0 || (adapterLow==0 && adapterHigh==0) || offer is not (1 or 2)) return default;
        var export = role switch { 2 => A2GpuStart, 3 => A3GpuStart, 4 => "sl_native_login_local_configured_gpu_gfx_v1", _ => "" };
        if (export.Length == 0 || !Has(export)) return default;
        var start = Get<StartGpu>(export);
        var result = ProbeExactDeferred<StartReply>(exact, requested, evidence, socket, gate, current, token, role,
            (ref StartRequest input, ref DeferredRequest authorization) =>
            {
                uint status = start(ref input, ref authorization, requested.Width, requested.Height,
                    adapterLow,adapterHigh,unchecked((nuint)hwnd),offer,out var reply);
                return (status, reply);
            });
        if (result is not {} returned) return default;
        var (statusWord, report) = returned;
        var observed = DevRdpRasterSize.Observed(report.Width, report.Height);
        bool accepted = statusWord == 0x200 && report.Status == statusWord && observed == requested && report.Session != 0 &&
            !token.IsCancellationRequested && current();
        if (!accepted) ReleaseOwned(report.Session);
        return (statusWord, accepted ? report.Session : 0, report.Status == statusWord ? observed : null);
    }

    internal DevSustainReply PollGpu(nint session, ulong after, bool visible)
    {
        uint word = Get<PollNativeOutput>(OutputPoll)(session, out var reply, 0, 0, after, DevSustainSession.PollWaitMs, visible ? 0u : 1u);
        return word == reply.Sustain.Stop ? reply.Sustain : new() { Stop = 0x104 };
    }

    internal Func<nint, uint, uint>? BindGpuReduction()
    {
        if (!Has(GpuSetReduced)) return null;
        var set = Get<SetGpuReduced>(GpuSetReduced);
        return (session, reduced) => set(session, reduced);
    }

    internal Func<nint, uint>? BindGpuFrozenRepaint()
    {
        if (!Has(GpuRepaintFrozen)) return null;
        var repaint = Get<RepaintGpuFrozen>(GpuRepaintFrozen);
        return session => repaint(session);
    }

    internal Func<nint, ulong, uint, DevNativeOutputReply>? BindGpuOutput()
    {
        if (!Has(GpuOutputPoll) || Marshal.SizeOf<DevNativeOutputReply>() != DevNativeOutputControl.ReplySize) return null;
        var poll = Get<PollGpuOutput>(GpuOutputPoll);
        return (session, after, intent) => poll(session, out var reply, after, DevSustainSession.PollWaitMs, intent) == reply.Sustain.Stop
            ? reply : new() { Sustain = new() { Stop = 0x104 } };
    }

    internal GpuReadout ReadGpuStatus(nint session)
    {
        uint word = Get<ReadGpu>(A3GpuStatus)(session, out var result, 112);
        return word == 0 && result.Size == 112 && result.Abi == 1 ? result : default;
    }

    internal Func<SameStreamSessionHint?>? BindGpuWindowsSession(nint session) =>
        session != 0 && TryLoadWindowsSessionHint() is { } read
            ? () => ReadVerifiedWindowsHint(read, session) : null;

    private bool HasGpuManualAbi() => Marshal.SizeOf<GpuManualReadout>() == 56 &&
        Has(GpuManualPolicy) && Call(GpuManualPolicy) == 1 &&
        Has(GpuManualEvidenceSize) && Call(GpuManualEvidenceSize) == 56 && Has(GpuManualEvidence) &&
        TryLoadManualWriter() != null;

    internal IExactNativeManualInput? BindGpuManual(nint session, Guid attempt, DevRdpRasterSize size) =>
        session != 0 && TryLoadManualWriter() is {} write
            ? new GpuManualChannel(session, attempt, size, Get<ReadGpuManual>(GpuManualEvidence), write) : null;

    private sealed class GpuManualChannel(nint session, Guid attempt, DevRdpRasterSize size, ReadGpuManual read,
        NativeManualWriter write) : IExactNativeManualInput
    {
        private uint? _lastProofStatus;
        public bool SupportsVerifiedManualInput => true;

        public NativeManualScope? ReadManualScope(long presenterEpoch, ulong painted)
        {
            if (presenterEpoch <= 0 || painted == 0) return null;
            uint status = read(session, out var proof);
            if (status != _lastProofStatus)
            {
                _lastProofStatus = status;
                ApplicationLog.Write("rdp-native-startup",
                    $"gfx_gpu attempt={attempt:N} stage=input-capability status=0x{status:X} generation={proof.Generation} floor={proof.Floor} published={proof.Published}");
            }
            if (status != 0 ||
                proof.Size != 56 || proof.Status != 0 || proof.Reserved != 0 || proof.Generation == 0 ||
                painted <= proof.Floor || painted > proof.Published) return null;
            return new(attempt, proof.Transport, proof.ShareEpoch, proof.Share, size.Width, size.Height,
                presenterEpoch, painted, proof.Generation);
        }

        public uint WriteManualInput(in NativeManualRequest input) => write(session, in input);
    }
}
#endif
