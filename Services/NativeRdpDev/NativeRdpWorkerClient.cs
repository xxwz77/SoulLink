#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed class NativeRdpWorkerClient(NativeRdpWorkerProcess process) : IAsyncDisposable
{
    private readonly object _lane=new();
    private Task? _disposed;
    private CancellationTokenSource? _pollStop;
    private CancellationToken _monitoredPoll;
    internal NativeRdpWorkerProcess Process=>process;
    internal NativeRdpWorkerChannel Channel=>process.Channel;
    private ManualResetEvent? _clipboard;
    internal Action<bool>? ClipboardAccess { get; private set; }

    // The child only receives SYNCHRONIZE access. Only this connection's verified
    // foreground manual-input controller may grant access to the local clipboard.
    internal long PrepareClipboard(Func<bool>? enabled)
    {
        if (enabled == null || !enabled()) return 0;
        var gate = _clipboard = new ManualResetEvent(false);
        long handle = NativeRdpWorkerInputWake.DuplicateWaitHandle(gate, process.ChildHandle);
        bool granted = false;
        ClipboardAccess = active =>
        {
            lock (gate)
            {
                if (!ReferenceEquals(_clipboard, gate)) return;
                bool allow = active && enabled();
                if (allow == granted) return;
                if (allow) gate.Set();
                else gate.Reset();
                granted = allow;
            }
        };
        return handle;
    }

    private void CloseClipboard()
    {
        var gate = Interlocked.Exchange(ref _clipboard, null);
        if (gate == null) return;
        lock (gate)
        {
            gate.Reset();
            gate.Dispose();
        }
    }

    // Called once after the verified first frame, before the receive loop starts.
    // NativeCpuTransportHealth counts continuous missed polls, excluding scheduling
    // gaps. Cancelling a pipe read on a separate three-second timer destroys the
    // stream, even when the worker is already returning a valid frame.
    internal void UseBitmapPollMonitor(TimeSpan pollTimeout)
    {
        if (!NativeCpuTransportHealth.MonitorsPolls(pollTimeout)) return;
        _pollStop = new CancellationTokenSource();
        _monitoredPoll = _pollStop.Token;
    }

    // Interrupt only this authenticated worker, even if its call lane is wedged.
    // Process teardown is idempotent. The poll owner still owns all raster leases.
    internal ValueTask RetireUnresponsiveAsync()
    {
        CloseClipboard();
        process.MarkStopRequested();
        using var stop = Interlocked.Exchange(ref _pollStop, null);
        stop?.Cancel();
        return process.DisposeAsync();
    }

    internal T Call<T>(NativeRdpWorkerOperation operation,byte[] request) where T:unmanaged
    {
        bool monitored = operation == NativeRdpWorkerOperation.BitmapPoll && _monitoredPoll.CanBeCanceled;
        using var wait = monitored ? null : new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = wait?.Token ?? _monitoredPoll;
        long started = Environment.TickCount64;
        bool entered=false;
        try
        {
            Monitor.TryEnter(_lane,TimeSpan.FromSeconds(3),ref entered);
            if(!entered)throw new OperationCanceledException("RDP worker call lane timeout");
            if(_disposed!=null)throw new ObjectDisposedException(nameof(NativeRdpWorkerClient));
            Channel.SendAsync((byte)operation,request,token).AsTask().GetAwaiter().GetResult();
            var response=NativeRdpWorkerWire.Require(Channel.ReceiveAsync(token).AsTask().GetAwaiter().GetResult(),
                NativeRdpWorkerOperation.Result);
            var result = NativeRdpWorkerWire.Unpack<T>(response.Payload);
            long elapsed = Environment.TickCount64 - started;
            if (monitored && elapsed >= 3000)
                ApplicationLog.Write("rdp-native-startup",
                    $"worker attempt={process.Attempt:N} stage=bitmap-poll-resumed pid={process.ProcessId} elapsed_ms={elapsed}");
            return result;
        }
        catch(OperationCanceledException) when(!entered || wait?.IsCancellationRequested == true)
        {
            ApplicationLog.Write("rdp-native-startup",
                $"stage=worker-ipc-timeout pid={process.ProcessId} operation={operation} entered={entered} timeout_ms=3000",
                process.Attempt.ToString("N"));
            throw;
        }
        finally { if(entered)Monitor.Exit(_lane); }
    }

    internal SameStreamSessionHint? ReadWindowsSession()
    {
        var hint=Call<SameStreamSessionHint>(NativeRdpWorkerOperation.WindowsSession,[]);
        return hint.Valid?hint:null;
    }

    internal uint Input(in NativeManualRequest input)=>
        Call<uint>(NativeRdpWorkerOperation.Input,NativeRdpWorkerWire.Pack(input));

    public ValueTask DisposeAsync()
    {
        CloseClipboard();
        if(!Monitor.TryEnter(_lane,TimeSpan.FromSeconds(3)))return RetireUnresponsiveAsync();
        try { return new(_disposed??=StopAsync()); }
        finally { Monitor.Exit(_lane); }
    }

    private async Task StopAsync()
    {
        try
        {
            if(process.Exited.IsCompleted)return;
            process.MarkStopRequested();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await Channel.SendAsync((byte)NativeRdpWorkerOperation.Stop,ReadOnlyMemory<byte>.Empty,deadline.Token)
                    .ConfigureAwait(false);
                await process.Exited.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch(Exception error) when(error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally
        {
            Interlocked.Exchange(ref _pollStop, null)?.Dispose();
            await process.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class NativeRdpWorkerBitmap(NativeRdpWorkerClient client,NativeRdpWorkerRaster raster,
    NativeRdpWorkerInputWake? wake,bool manual,bool wakesOnInput,bool cpuGfx=false,bool mapped=false)
    : IDevSustainOutputNative,IDevSustainManualWriter,IExactWindowsSessionHint,IDevInputWakeHint,ICpuGfxInput
{
    internal NativeRdpWorkerRaster? MappedRaster=>mapped?raster:null;
    internal const uint WorkerPollFailed=0x107;
    // DevSustainSession holds its native-operation lock across Poll and ReadWindowsSessionHint.
    private SameStreamSessionHint? _windowsHint;
    public bool RequiresGfxProof => cpuGfx;
    private uint _codecMask;
    public uint CodecMask => Volatile.Read(ref _codecMask);
    public CpuGfxInputProof InputProof { get; private set; }

    public bool HasManualWriter=>manual;
    public Action? WakeOnInput=>wakesOnInput && wake!=null?wake.Signal:null;
    public DevSustainReply Poll(byte[]? output,ulong afterSequence,uint waitMs)=>PollOutput(output,afterSequence,waitMs,0).Sustain;
    public DevNativeOutputReply PollOutput(byte[]? output,ulong afterSequence,uint waitMs,uint intent)
    {
        if(mapped && output!=null)throw new InvalidOperationException("Mapped RDP frame requires a lease");
        return PollCore(output,output!=null?1u:0u,afterSequence,waitMs,intent);
    }

    internal DevNativeOutputReply PollMapped(DevSustainFrameBuffers.Lease? lease,ulong afterSequence,uint waitMs,uint intent)
    {
        if(!mapped || lease!=null && !lease.BelongsTo(raster))throw new InvalidOperationException("Wrong RDP lease");
        // Zero continues to poll transport without publishing a frame. Slot IDs are one-based on the wire.
        return PollCore(null,lease==null?0u:(uint)(lease.Slot+1),afterSequence,waitMs,intent);
    }

    private DevNativeOutputReply PollCore(byte[]? output,uint destination,ulong afterSequence,uint waitMs,uint intent)
    {
        _windowsHint = null;
        InputProof = default;
        try
        {
            var request=NativeRdpWorkerWire.Pack(new NativeRdpBitmapPoll(afterSequence,waitMs,intent,destination));
            NativeRdpBitmapPollResult result;
            if(cpuGfx)
            {
                var gfx=client.Call<NativeRdpGfxPollResult>(NativeRdpWorkerOperation.BitmapPoll,request);
                result=gfx.Frame;
                Volatile.Write(ref _codecMask,gfx.CodecMask);
                var p=gfx.Proof;
                if(p is { Size:56, Status:0, Reserved:0 })
                    InputProof=new(p.Transport,p.ShareEpoch,p.Share,p.Generation,p.Floor,p.Published);
            }
            else result=client.Call<NativeRdpBitmapPollResult>(NativeRdpWorkerOperation.BitmapPoll,request);
            var reply=result.Output;
            if (result.Windows.Valid) _windowsHint = result.Windows;
            if(reply.Sustain.Stop==1 && reply.Sustain.FrameBytes==raster.Capacity && output!=null)raster.CopyTo(output);
            return reply;
        }
        catch(Exception error) when(error is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            ApplicationLog.Write("rdp-native-startup",
                $"worker attempt={client.Process.Attempt:N} stage=parent-cpu-poll error={error.GetType().Name} hresult=0x{error.HResult:X8}");
            return new(){Sustain=new(){Stop=WorkerPollFailed}};
        }
    }

    public uint WriteInput(in NativeManualRequest input)=>manual?client.Input(in input):0x400;
    public SameStreamSessionHint? ReadWindowsSessionHint()=>_windowsHint;
    public void Dispose()
    {
        try{client.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        finally
        {
            wake?.Dispose();
            raster.Dispose();
        }
    }
}

#if NATIVE_A3_RETAINED_GPU
internal sealed class NativeRdpWorkerGpu(NativeRdpWorkerClient client,NativeRdpWorkerStarted started)
    : IExactNativeManualInput
{
    private A3PinnedNativeBundle.GpuReadout _latest;
    internal bool SupportsReduced=>started.Reduced;
    internal bool SupportsRepaint=>started.Repaint;
    internal bool SupportsOutput=>started.Output;
    public bool SupportsVerifiedManualInput=>started.Manual;
    internal A3PinnedNativeBundle.GpuReadout ReadStatus()=>
        _latest.Abi!=0?_latest:client.Call<A3PinnedNativeBundle.GpuReadout>(NativeRdpWorkerOperation.GpuStatus,[]);
    internal DevNativeOutputReply Poll(ulong after,uint intent,uint wait)
    {
        var command=new NativeRdpGpuPoll(after,intent,wait);
        var result=client.Call<NativeRdpGpuPollResult>(NativeRdpWorkerOperation.GpuPoll,NativeRdpWorkerWire.Pack(command));
        _latest=result.Status;
        return result.Poll;
    }
    internal uint SetReduced(uint value)=>
        client.Call<uint>(NativeRdpWorkerOperation.GpuReduction,NativeRdpWorkerWire.Pack(value));
    internal uint Repaint()=>client.Call<uint>(NativeRdpWorkerOperation.GpuRepaint,[]);
    internal SameStreamSessionHint? ReadWindows()=>client.ReadWindowsSession();
    public NativeManualScope? ReadManualScope(long presenterEpoch,ulong painted)
    {
        var request=new NativeRdpManualProbe(presenterEpoch,painted);
        var scope=client.Call<NativeManualScope>(NativeRdpWorkerOperation.GpuManualScope,NativeRdpWorkerWire.Pack(request));
        return scope.Valid && scope.Attempt==client.Process.Attempt?scope:null;
    }
    public uint WriteManualInput(in NativeManualRequest input)=>client.Input(in input);
}
#endif
#endif
