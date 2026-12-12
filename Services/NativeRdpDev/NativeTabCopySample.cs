using System;
using System.Globalization;
using System.Windows.Media.Imaging;
using System.Threading;

namespace SoulLink.Services;

// Counts completed transfers at app-owned raster boundaries for this one stream.
internal sealed class NativeTabCopySample(Guid attempt, int width, int height, TimeProvider clock, Action<string> emit)
{
    private const int NativeHeader=48;
    private readonly int _pixels=checked(width*height*4);
    private long _lastReport=clock.GetTimestamp();
    private long _stageWrites,_wpfWrites,_leased,_superseded,_fallback;
    private readonly bool _checkPixels=Environment.GetEnvironmentVariable("SOULLINK_RDP_COPY_PAINT_CHECK")=="1";
    internal DevCopyAccounting Native { get; }=new();

    internal static NativeTabCopySample? Create(Guid attempt,int width,int height) =>
        InputTrace.Enabled && Environment.GetEnvironmentVariable("SOULLINK_RDP_COPY_SAMPLE")=="1"
            ?new(attempt,width,height,TimeProvider.System,static message=>InputTrace.Write("NATIVE_RDP_COPY_SAMPLE",message))
            :null;

    // The first frame was validated before this connection's presentation worker opened.
    // Its native buffer has the same 48-byte ABI header as subsequent sustained frames.
    internal void FirstNativePacket(int headerBytes)
    {
        if(headerBytes==NativeHeader)Native.NativeWrite(DevCopyMode.Normal,_pixels+headerBytes);
    }

    internal void LeaseQueued()=>Interlocked.Increment(ref _leased);
    internal void StageWrite()=>Interlocked.Increment(ref _stageWrites);
    internal void WpfWrite()=>Interlocked.Increment(ref _wpfWrites);

    internal void QueueReplacement()=>Interlocked.Increment(ref _superseded);
    internal void StageFallback()
    {
        Interlocked.Increment(ref _fallback);
        StageWrite();
    }

    internal void CheckPixels(WriteableBitmap bitmap,ReadOnlySpan<byte> source,int offset,int stride,long revision)
    {
        // One fixture read after startup. Never dump pixels or pixel hashes.
        if(!_checkPixels || _wpfWrites!=8)return;
        bool equal=false;
        try
        {
            byte[] received=new byte[_pixels];
            bitmap.CopyPixels(received,stride,0);
            equal=received.AsSpan().SequenceEqual(source.Slice(offset,_pixels));
        }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException or OutOfMemoryException) {}
        InputTrace.Write("NATIVE_RDP_COPY_PIXELS",
            $"attempt={attempt:N} revision={revision} width={width} height={height} bytes={_pixels} source_offset={offset} equal={(equal?1:0)}");
    }

    internal void ReportIfDue()
    {
        long tick=clock.GetTimestamp();
        if(clock.GetElapsedTime(_lastReport,tick)<TimeSpan.FromSeconds(1))return;
        _lastReport=tick;
        var native=Native.Read(DevCopyMode.Normal);
        long stages=Interlocked.Read(ref _stageWrites);
        long paints=Interlocked.Read(ref _wpfWrites);
        long nativeFrames=native.NativeBytes/(_pixels+NativeHeader);
        emit(string.Create(CultureInfo.InvariantCulture,
            $"attempt={attempt:N} tick={tick} tick_hz={clock.TimestampFrequency} width={width} height={height} " +
            $"native_polls={native.NativePolls} native_destinations={native.DestinationPolls} native_frames={nativeFrames} " +
            $"native_bytes={native.NativeBytes} backpressure={native.Backpressure} stage_frames={stages} stage_bytes={stages*_pixels} " +
            $"lease_frames={Interlocked.Read(ref _leased)} superseded={Interlocked.Read(ref _superseded)} " +
            $"fallbacks={Interlocked.Read(ref _fallback)} wpf_writes={paints} wpf_bytes={paints*_pixels}"));
    }
}
