#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace SoulLink.Services;

internal static class A3TabGraphicsDiagnostic
{
    internal const string OptionName="native-a3-tab-gfx-probe";
    private const string Switch="--"+OptionName;

    internal readonly record struct Adapter(uint Low,int High);
#if NATIVE_A3_RETAINED_GPU
    internal const string AutomaticDevice="auto";
    internal const string SoftwareDevice="cpu-gfx";
    internal readonly record struct GpuChoice(bool Intel,uint Offer,Adapter? Exact=null,string? SavedDevice=null);
    private static readonly GpuChoice? RetainedGpu=ReadGpuChoice(Environment.GetCommandLineArgs());
    private static readonly bool ExplicitGraphicsOption=Environment.GetCommandLineArgs().Any(arg=>
        arg==Switch || arg.StartsWith(Switch+"=",StringComparison.Ordinal));

    internal static GpuChoice? ReadGpuChoice(string[] args)
    {
        if(args.Where(arg=>arg==Switch || arg.StartsWith(Switch+"=",StringComparison.Ordinal)).ToArray() is not [var arg] ||
            !arg.StartsWith(Switch+"=gpu-",StringComparison.Ordinal))return null;
        var options=arg[(Switch.Length+5)..].Split('-');
        if(options[0] is not ("intel" or "rtx"))return null;
        bool intel=options[0]=="intel";
        var offer=options.Length>1 && options[1]=="420"?1u:2u;
        int next=offer==1?2:1;
        if(options.Length==next)return new(intel,offer);
        if(options.Length!=next+2 || options[next].Length!=8 || options[next+1].Length!=8 ||
            !uint.TryParse(options[next],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint high) ||
            !uint.TryParse(options[next+1],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint low) ||
            (high==0 && low==0))return null;
        return new(intel,offer,new(low,unchecked((int)high)));
    }

    private static readonly ConcurrentDictionary<string,GpuChoice> GpuFailures=new(StringComparer.Ordinal);
    internal static GpuChoice? ReadRetainedGpu(NativeTabApproval approval,string? device,Models.RdpGraphicsCodecMode codec)
    {
        if(!SupportsSavedGpuScope(approval.Target))return null;
        var gpu=ExplicitGraphicsOption && CanStartManual(approval)?RetainedGpu:SavedGraphics(device,codec);
        return gpu is {} choice &&
            (!GpuFailures.TryGetValue(approval.Target.AccountId,out var failed) || failed!=choice)?choice:null;
    }

    internal static GpuChoice? SavedGraphics(string? device,Models.RdpGraphicsCodecMode? codec)
    {
        if(device==AutomaticDevice)return new(false,2u,SavedDevice:device);
        if(device==null || !(device.StartsWith("8086-",StringComparison.Ordinal) ||
            device.StartsWith("10DE-",StringComparison.Ordinal)))return null;
        return new(device.StartsWith("8086-",StringComparison.Ordinal),2u,SavedDevice:device);
    }

    internal static void ReportRetainedGpuFault(string accountId,GpuChoice choice) =>
        GpuFailures[accountId]=choice;

    internal static void ResetSavedGpuFault(string accountId)
    {
        if(GpuFailures.TryGetValue(accountId,out var failed) && failed.SavedDevice!=null)
            GpuFailures.TryRemove(new KeyValuePair<string,GpuChoice>(accountId,failed));
    }
#endif
    private static readonly Adapter? Requested=ReadAdapter(Environment.GetCommandLineArgs());
    private static readonly bool RenderedCpu=ReadRenderedCpu(Environment.GetCommandLineArgs());
    private static readonly bool RetainedCpu=Environment.GetCommandLineArgs()
        .Where(arg=>arg==Switch || arg.StartsWith(Switch+"=",StringComparison.Ordinal))
        .SequenceEqual([Switch+"=retain-cpu"],StringComparer.Ordinal);

    internal static bool ReadRenderedCpu(string[] args) =>
        args.Where(arg=>arg==Switch || arg.StartsWith(Switch+"=",StringComparison.Ordinal))
            .SequenceEqual([Switch+"=cpu"],StringComparer.Ordinal);
    private static int _claimed;

    internal static bool IsRenderedCpuTest => (RenderedCpu || RetainedCpu) && BoundDevA3.IsInstalledAcceptanceHost;
#if NATIVE_A3_RETAINED_GPU
    internal static bool HasSavedGpuPreference(SoulLinkNativeTarget target,string? device) =>
        SupportsSavedGpuScope(target) && !string.IsNullOrEmpty(device) && device!=SoftwareDevice;

    internal static bool RequiresSavedGpuAtStartup(SoulLinkNativeTarget target,string? device) =>
        device!=AutomaticDevice && HasSavedGpuPreference(target,device);

    internal static bool SupportsSavedGpuScope(SoulLinkNativeTarget target)=>
        target.LocalDelivery && NativeRdpTargetConfiguration.IsExact(target);

    internal static bool SupportsGraphicsDevice(SoulLinkNativeTarget target, bool configuredLocalGfx) =>
        SupportsSavedGpuScope(target) &&
        (configuredLocalGfx || BoundDevA2.Exact(target) || PinnedA3CandidateRuntime.Exact(target));
#endif

    internal static Adapter? ReadAdapter(string[] args)
    {
        Adapter? adapter=null;
        foreach(string arg in args)
        {
            if(arg==Switch)return null;
            if(!arg.StartsWith(Switch+"=",StringComparison.Ordinal))continue;
            if(adapter!=null || arg[(Switch.Length+1)..].Split(':') is not [var highText,var lowText] ||
                highText.Length!=8 || lowText.Length!=8 ||
                !uint.TryParse(highText,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint high) ||
                !uint.TryParse(lowText,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint low) ||
                (high==0 && low==0))return null;
            adapter=new(low,unchecked((int)high));
        }
        return adapter;
    }

    internal static Adapter? TryClaim(NativeTabApproval approval) =>
        Requested is {} requested && TryClaimOnce(approval) ? requested : null;

    internal static bool TryClaimRetainedCpu(NativeTabApproval approval) =>
        RetainedCpu && TryClaimOnce(approval);

    internal static bool TryClaimRenderedCpu(NativeTabApproval approval) =>
        RenderedCpu && TryClaimOnce(approval);

    private static bool CanStartManual(NativeTabApproval approval) =>
        !approval.PermitUnattended && PinnedA3CandidateRuntime.Exact(approval.Target)
        && BoundDevA3.IsInstalledAcceptanceHost;

    private static bool TryClaimOnce(NativeTabApproval approval) =>
        CanStartManual(approval) && Interlocked.CompareExchange(ref _claimed,1,0)==0;

    internal static void PreflightRendered(Guid attempt,string stage) =>
        ApplicationLog.Write("rdp-native-startup",$"gfx_probe_v4 attempt={attempt:N} account=A3 mode=cpu stage={stage} next=raster");

    internal static void RecordRendered(Guid attempt,uint returned,A3PinnedNativeBundle.A3RenderedProbeReply result)
    {
        bool proven=result.IsProven && returned==result.Status;
        ApplicationLog.Write("rdp-native-startup",
            $"gfx_probe_v4 attempt={attempt:N} account=A3 mode=cpu stage=closed status=0x{returned:X} reply=0x{result.Status:X} " +
            $"wire={result.Wire} caps_version=0x{result.CapVersion:X8} caps_flags=0x{result.CapFlags:X} " +
            $"caps_length={result.CapLength} caps_decision={result.CapDecision} codec_mask=0x{result.CodecMask:X} " +
            $"avc_frames={result.AvcFrames} rendered_regions={result.RenderedRegions} frame={result.LastFrame} " +
            $"drops_before_named={result.DropsBeforeNamed} bitmap_drops_before_named={result.BitmapDropsBeforeNamed} " +
            $"drops_after_named={result.DecodeDrops} bitmap_drops_after_named={result.BitmapDropsAfterNamed} " +
            $"named={result.NamedAttested} queued_packets={result.QueuedPackets} queued_bytes={result.QueuedBytes} " +
            $"replayed_packets={result.ReplayedPackets} cpu_composition_proven={(proven?1:0)} native_code={result.NativeCode} " +
            $"native_phase={result.NativePhase} native_detail={result.NativeDetail}");
        if(result.FirstDropStage!=0)
        {
            string lc=result.FirstDropLc==uint.MaxValue?"none":result.FirstDropLc.ToString(CultureInfo.InvariantCulture);
            ApplicationLog.Write("rdp-native-startup",
                $"gfx_probe_v4_drop attempt={attempt:N} account=A3 named={(result.DecodeDrops>0?1:0)} " +
                $"codec=0x{result.FirstDropCodec:X} surface={result.FirstDropSurface} lc={lc} " +
                $"region={result.FirstDropRegionWidth}x{result.FirstDropRegionHeight} " +
                $"coded={result.FirstDropCodedWidth}x{result.FirstDropCodedHeight} stage={result.FirstDropStage} " +
                $"mf_stage={result.FirstDropMfStage} mf_hresult=0x{result.FirstDropMfHresult:X8}");
        }
    }

    internal static void Preflight(Guid attempt,Adapter adapter,string stage) =>
        ApplicationLog.Write("rdp-native-startup",
            $"gfx_probe attempt={attempt:N} account=A3 requested_luid={adapter.High:X8}:{adapter.Low:X8} stage={stage} next=raster");

    internal static void Record(Guid attempt,Adapter adapter,uint returned,A3PinnedNativeBundle.A3AvcProbeReply result)
    {
        string codec=result.ReceivedUnits>0?"AVC420":"unobserved";
        bool gpu=result.IsProven(adapter.Low,adapter.High) && returned==result.Status;
        // Before the first AVC unit these ABI slots hold path codes, GFX phase and error site.
        string wireEvidence=result.ReceivedUnits==0
            ? $"wire_code={result.LastFrame} wire_phase={result.LastSurface} wire_detail={result.LastUnitLength}"
            : $"frame={result.LastFrame} surface={result.LastSurface} au_bytes={result.LastUnitLength}";
        ApplicationLog.Write("rdp-native-startup",
            $"gfx_probe attempt={attempt:N} account=A3 stage=closed requested_luid={adapter.High:X8}:{adapter.Low:X8} " +
            $"actual_luid={result.LuidHigh:X8}:{result.LuidLow:X8} status=0x{returned:X} reply=0x{result.Status:X} " +
            $"wire={result.Wire} caps_version=0x{result.CapVersion:X8} caps_flags=0x{result.CapFlags:X} " +
            $"caps_length={result.CapLength} caps_decision={result.CapDecision} codec={codec} units={result.ReceivedUnits} " +
            $"{wireEvidence} " +
            $"gpu_proven={(gpu?1:0)} decoder_stage={result.GpuStage} decoder_hr=0x{result.GpuHresult:X8} " +
            $"bridge_stage={result.BridgeStage} bridge_hr=0x{result.BridgeHresult:X8} " +
            $"bind=0x{result.TextureBind:X} array={result.TextureArraySize} slice={result.Subresource} " +
            $"direct_hr=0x{result.DirectViewHresult:X8} direct={result.DirectFrames} same_device_copies={result.GpuCopies} " +
            $"dispatches={result.GpuDispatches} cpu_readbacks={result.CpuReadbacks} " +
            $"submit_us={result.BridgeSubmitUs} completion_us={result.BridgeCompletionUs}");
    }
}
#endif
