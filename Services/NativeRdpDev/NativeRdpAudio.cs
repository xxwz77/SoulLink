#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RegisterAudio(uint mode, NativeRdpAudio.ReceiveCallback receive);
    internal bool TryBindAudio(NativeRdpAudio audio) =>
        Has("sl_native_audio_init_v1") &&
        Get<RegisterAudio>("sl_native_audio_init_v1")(audio.Mode, audio.Receive) == 1;
}

// Per-connection worker. No audio crosses the control pipe. A device stall
// never holds the RDP reader or delays graphics acknowledgements.
internal sealed class NativeRdpAudio : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate uint ReceiveCallback(uint rate, uint channels, nint bytes, uint length);
    internal readonly record struct Block(uint Rate, uint Channels, byte[] Bytes, int Duration);
    internal interface IOutput : IDisposable
    {
        void Write(Block block);
        int Reap();
    }

    private readonly BlockingCollection<Block> _queue = new(64);
    private readonly Guid _attempt;
    private readonly CancellationToken _token;
    private readonly Func<uint,uint,IOutput> _open;
    private Task? _player;
    private int _queuedMs, _active;
    private const int LimitMs=350;
    internal uint Mode { get; }
    internal ReceiveCallback Receive { get; }
    internal NativeRdpAudio(int mode,Guid attempt,CancellationToken token,Func<uint,uint,IOutput>? open=null)
    {
        Mode=mode is >=0 and <=2 ? (uint)mode : 2;
        _attempt=attempt;
        _token=token;
        _open=open ?? ((rate,channels)=>new WaveOutput(rate,channels));
        Receive=Enqueue;
    }

    internal void Activate()
    {
        if(Mode==0 && !_token.IsCancellationRequested) Volatile.Write(ref _active,1);
    }

    private uint Enqueue(uint rate,uint channels,nint bytes,uint length)
    {
        try
        {
            if(Volatile.Read(ref _active)==0 || _token.IsCancellationRequested) return 0;
            if(rate==0 && length==0)
            {
                if(_player!=null) _queue.TryAdd(default);
                return 0;
            }
            if(rate is <8000 or >96000 || channels is not (1 or 2) ||
                length is 0 or >65536 || bytes==0 || length%(channels*2)!=0) return 0;
            uint perSecond=rate*channels*2;
            int duration=(int)((length*1000+perSecond-1)/perSecond);
            if(duration>LimitMs || Volatile.Read(ref _queuedMs)+duration>LimitMs) return 0;
            var pcm=new byte[length];
            Marshal.Copy(bytes,pcm,0,(int)length);
            // Only the native connection owner invokes this callback.
            _player??=Task.Factory.StartNew(Play,CancellationToken.None,
                TaskCreationOptions.LongRunning,TaskScheduler.Default);
            int delay=Interlocked.Add(ref _queuedMs,duration);
            if(_queue.TryAdd(new(rate,channels,pcm,duration))) return (uint)delay;
            Interlocked.Add(ref _queuedMs,-duration);
        }
        catch(Exception) { /* A managed exception must never unwind through the native reader. */ }
        return 0;
    }

    private void Play()
    {
        IOutput? output=null;
        uint rate=0,channels=0;
        int playing=0;
        bool logged=false,drain=false;
        long retryAt=0;
        void Close()
        {
            output?.Dispose();
            output=null;
            Interlocked.Add(ref _queuedMs,-playing);
            playing=0;
        }
        try
        {
            while(!_queue.IsCompleted && !_token.IsCancellationRequested)
            {
                if(output!=null)
                {
                    int done=output.Reap();
                    playing-=done;
                    Interlocked.Add(ref _queuedMs,-done);
                    if(playing==0 && drain) Close();
                }
                if(!_queue.TryTake(out var block,playing>0?12:Timeout.Infinite,_token)) continue;
                if(block.Rate==0) {drain=true;continue;}
                drain=false;
                if(Environment.TickCount64<retryAt)
                {
                    Interlocked.Add(ref _queuedMs,-block.Duration);
                    continue;
                }
                try
                {
                    if(output!=null && (rate!=block.Rate || channels!=block.Channels)) Close();
                    output??=_open(rate=block.Rate,channels=block.Channels);
                    output.Write(block);
                    playing+=block.Duration;
                    if(!logged)
                    {
                        logged=true;
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={_attempt:N} stage=audio-write rate={rate} channels={channels} bits=16");
                    }
                }
                catch(Exception e)
                {
                    Close();
                    Interlocked.Add(ref _queuedMs,-block.Duration);
                    retryAt=Environment.TickCount64+5000;
                    logged=false;
                    ApplicationLog.Write("rdp-native-startup",$"worker attempt={_attempt:N} stage=audio-output-error type={e.GetType().Name} code={(e as AudioError)?.Code}");
                }
            }
        }
        catch(OperationCanceledException) when(_token.IsCancellationRequested) { }
        catch(Exception e)
        {
            Volatile.Write(ref _active,0);
            ApplicationLog.Write("rdp-native-startup",$"worker attempt={_attempt:N} stage=audio-ended error={e.GetType().Name}");
        }
        finally { Close(); }
    }

    public void Dispose()
    {
        Volatile.Write(ref _active,0);
        _queue.CompleteAdding();
        if(_player==null || _player.Wait(1000)) _queue.Dispose();
        GC.KeepAlive(Receive);
    }

    private sealed class AudioError(uint code) : Exception
    {
        internal uint Code { get; }=code;
    }

    // WAVE_MAPPER follows the local playback device. No mixer settings are written.
    private sealed class WaveOutput : IOutput
    {
        [StructLayout(LayoutKind.Sequential,Pack=2)]
        private struct Format
        {
            internal ushort Tag,Channels;
            internal uint Rate,BytesPerSec;
            internal ushort Align,Bits,Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            internal nint Data;
            internal uint Length,Recorded;
            internal nuint User;
            internal uint Flags,Loops;
            internal nint Next;
            internal nuint Reserved;
        }
        private static readonly uint Size=(uint)Marshal.SizeOf<Header>();
        [DllImport("winmm.dll")] private static extern uint waveOutOpen(out nint device,uint id,ref Format format,nint callback,nint user,uint flags);
        [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(nint device,nint header,uint size);
        [DllImport("winmm.dll")] private static extern uint waveOutWrite(nint device,nint header,uint size);
        [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(nint device,nint header,uint size);
        [DllImport("winmm.dll")] private static extern uint waveOutReset(nint device);
        [DllImport("winmm.dll")] private static extern uint waveOutClose(nint device);
        private readonly nint _device;
        private readonly Queue<(nint Header,int Ms)> _pending=new();
        private static void Check(uint code) { if(code!=0) throw new AudioError(code); }
        internal WaveOutput(uint rate,uint channels)
        {
            var fmt=new Format{Tag=1,Channels=(ushort)channels,Rate=rate,BytesPerSec=rate*channels*2,Align=(ushort)(channels*2),Bits=16};
            Check(waveOutOpen(out _device,uint.MaxValue,ref fmt,0,0,0));
        }
        public void Write(Block block)
        {
            int length=block.Bytes.Length;
            var header=Marshal.AllocHGlobal((int)Size+length);
            var data=header+(int)Size;
            Marshal.Copy(block.Bytes,0,data,length);
            Marshal.StructureToPtr(new Header{Data=data,Length=(uint)length},header,false);
            uint code=waveOutPrepareHeader(_device,header,Size);
            if(code!=0) { Marshal.FreeHGlobal(header); throw new AudioError(code); }
            _pending.Enqueue((header,block.Duration));
            Check(waveOutWrite(_device,header,Size));
        }
        public int Reap()
        {
            int done=0;
            while(_pending.TryPeek(out var block))
            {
                uint code=waveOutUnprepareHeader(_device,block.Header,Size);
                if(code==33) break; // WAVERR_STILLPLAYING
                Check(code);
                Marshal.FreeHGlobal(block.Header);
                done+=_pending.Dequeue().Ms;
            }
            return done;
        }
        public void Dispose()
        {
            waveOutReset(_device);
            // Never release memory still held by a driver. The worker exits with the connection.
            while(_pending.TryDequeue(out var block))
                if(waveOutUnprepareHeader(_device,block.Header,Size)==0) Marshal.FreeHGlobal(block.Header);
            waveOutClose(_device);
        }
    }
}
#endif
