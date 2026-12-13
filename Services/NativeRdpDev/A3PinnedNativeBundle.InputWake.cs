using System;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    private const string A3InputWakeDll="soullink_official_login_a3_wake.dll";
    internal const string A3InputWakeHash="B907C09B5F57E9E8E594F7A3814510921B4166B2CC248E05717197E750F3170C";
    private const string WakeCreate="sl_native_input_wake_create_v1";
    private const string WakeSignal="sl_native_input_wake_signal_v1";
    private const string WakeBind="sl_native_input_wake_bind_v1";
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

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong BindSessionWake(nint session);

    // Called on the owning worker before its first poll. The DLL drops this
    // registration with the reader. Only the opaque signal id crosses threads.
    internal Action? BindSessionInputWake(nint session)
    {
        if(session==0 || !Has(WakeBind) || !Has(WakeSignal))return null;
        var signal=Get<ManageWake>(WakeSignal);
        ulong id=Get<BindSessionWake>(WakeBind)(session);
        return id==0 ? null : () => signal(id);
    }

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
