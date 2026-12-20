#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// A one-way, per-connection event interrupts the worker's existing native
// poll. Actual key and mouse events still travel through the authenticated RPC.
internal sealed class NativeRdpWorkerInputWake : IDisposable
{
    private readonly EventWaitHandle _event=new(false,EventResetMode.AutoReset);

    internal long DuplicateFor(SafeProcessHandle child) => DuplicateWaitHandle(_event, child);

    internal static long DuplicateWaitHandle(EventWaitHandle signal, SafeProcessHandle child)
    {
        if(!DuplicateHandle(GetCurrentProcess(),signal.SafeWaitHandle,child,out nint result,0x100000,false,0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }

    internal static NativeRdpWorkerInputWake Receive(long handle)
    {
        if(handle==0)throw new ArgumentException("Missing RDP input wake event");
        var wake=new NativeRdpWorkerInputWake();
        wake._event.SafeWaitHandle.Dispose();
        wake._event.SafeWaitHandle=new((nint)handle,ownsHandle:true);
        return wake;
    }

    internal void Signal()
    {
        try{_event.Set();}
        catch(ObjectDisposedException){ }
    }

    internal IDisposable? Subscribe(Action? signal)=>
        signal==null?null:new Listener(ThreadPool.RegisterWaitForSingleObject(_event,
            static (value,_)=>((Action)value!).Invoke(),signal,Timeout.Infinite,false));

    public void Dispose()=>_event.Dispose();

    private sealed class Listener(RegisteredWaitHandle wait) : IDisposable
    {
        public void Dispose()
        {
            using var drained=new ManualResetEvent(false);
            if(wait.Unregister(drained))drained.WaitOne();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess,SafeWaitHandle source,SafeProcessHandle targetProcess,
        out nint target,uint access,[MarshalAs(UnmanagedType.Bool)] bool inherit,uint options);
}
#endif
