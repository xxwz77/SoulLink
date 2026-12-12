using System;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    private const string A3InputWakeDll="soullink_official_login_a3_wake.dll";
    internal const string A3InputWakeHash="B907C09B5F57E9E8E594F7A3814510921B4166B2CC248E05717197E750F3170C";
    internal const string A3InputWakeV7Hash="9EB42F2515BC3D02AC928C3E5B18E9D993C03A983576D253956E9401028A2BC2";
    internal const string A3InputWakeV4Hash="470C32C1E14C941DC4216EF03AD236F6DF87B13F67CC1A7C010DDA554C79E5E3";
    internal const string A3InputWakeV1Hash="33519A874BD27F156EE739E7E0690E011E5C8D2537FE398C1A5B096B798E927D";
    private const string WakeCreate="sl_native_input_wake_create_v1";
    private const string WakeSignal="sl_native_input_wake_signal_v1";
    private const string WakeRelease="sl_native_input_wake_release_v1";
    private const string WakePoll="sl_native_active_output_poll_with_wake_v1";

    private static bool UseA3InputWakeCandidate {get;}=
#if NATIVE_A3_INPUT_WAKE_CANDIDATE
        Environment.GetEnvironmentVariable("SOULLINK_A3_INPUT_WAKE_CANDIDATE")=="1";
#else
        false;
#endif

    private bool HasInputWakeAbi()=>Has(WakeCreate) && Has(WakeSignal) && Has(WakeRelease) && Has(WakePoll);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong CreateWake();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ManageWake(ulong token);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PollNativeWake(nint session,out DevNativeOutputReply reply,nint frame,nuint bytes,
        ulong after,uint wait,uint intent,ulong token);

    private NativeInputWake? TryCreateInputWake()
    {
        if(!UseA3InputWakeCandidate || _a2Only || !_deferred ||
            Environment.GetEnvironmentVariable("SOULLINK_RDP_INPUT_WAKE")!="1" || !HasInputWakeAbi())return null;
        var signal=Get<ManageWake>(WakeSignal);
        var release=Get<ManageWake>(WakeRelease);
        var poll=Get<PollNativeWake>(WakePoll);
        ulong token=Get<CreateWake>(WakeCreate)();
        return token==0?null:new NativeInputWake(token,signal,release,poll);
    }

    // Only Signal can run outside the sole transport owner. Synchronizing
    // Signal with Dispose keeps its delegate alive until the last signal
    // returns. Neither action receives a native RDP session pointer.
    private sealed class NativeInputWake(ulong token,ManageWake signal,ManageWake release,PollNativeWake poll)
    {
        private readonly object _gate=new();
        private ulong _token=token;

        internal void Signal()
        {
            lock(_gate)
            {
                if(_token!=0)signal(_token);
            }
        }

        internal uint Poll(nint session,out DevNativeOutputReply reply,nint frame,nuint bytes,ulong after,uint wait,uint intent)=>
            poll(session,out reply,frame,bytes,after,wait,intent,_token);

        internal void Dispose()
        {
            lock(_gate)
            {
                release(_token);
                _token=0;
            }
        }
    }
}
