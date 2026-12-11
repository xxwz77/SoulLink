using System;

namespace SoulLink.Services;

// Opt-in measurement for the A3 echo window. The colour marker carries only
// the fixture's generation, never the input or any data from the desktop.
internal sealed class NativeTabVisualInputTiming(Guid attempt)
{
    private static readonly TimeSpan Timeout=TimeSpan.FromSeconds(2);
    private readonly object _gate=new();
    private int? _displayed;
    private Pending? _pending;
    private Finished? _result;
    private int _sample;
    private sealed record Pending(int Sample,int Expected,long Enqueued,long SendStart,long Sent)
    {
        internal long FirstFrameTime;
        internal long FirstFrameRevision;
    }
    private readonly record struct Finished(Pending Input,long Commit);

    internal static NativeTabVisualInputTiming? Create(Guid attempt)=>
        InputTrace.Enabled && Environment.GetEnvironmentVariable("SOULLINK_RDP_VISUAL_INPUT_SAMPLE")=="1"?new(attempt):null;

    internal void Arm(long enqueued,long sendStart,long sent)
    {
        lock(_gate)
        {
            if(_displayed is not {} baseline || _pending!=null || _result!=null)return;
            _pending=new(++_sample,(baseline+1)&255,enqueued,sendStart,sent);
        }
    }

    internal void Received(long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels)
    {
        lock(_gate)
        {
            if(_pending is not {} request || request.FirstFrameTime!=0 ||
                Marker(width,height,stride,pixels)!=request.Expected)return;
            request.FirstFrameTime=TimeProvider.System.GetTimestamp();
            request.FirstFrameRevision=revision;
        }
    }

    internal void Committed(long revision,int width,int height,int stride,ReadOnlySpan<byte> pixels)
    {
        int? marker=Marker(width,height,stride,pixels);
        lock(_gate)
        {
            _displayed=marker;
            if(_pending is not {FirstFrameTime:>0} request || request.Expected!=marker ||
                revision<request.FirstFrameRevision)return;
            _result=new(request,TimeProvider.System.GetTimestamp());
            _pending=null;
        }
    }

    internal void Publish()
    {
        Finished? result;
        int? expired=null;
        lock(_gate)
        {
            result=_result;_result=null;
            if(_pending is {} pending && TimeProvider.System.GetElapsedTime(pending.Sent)>=Timeout)
            {
                expired=pending.Sample;
                _pending=null;
            }
        }
        if(result is {} done)
        {
            var input=done.Input;
            double Ms(long begin,long end)=>TimeProvider.System.GetElapsedTime(begin,end).TotalMilliseconds;
            InputTrace.Write("NATIVE_RDP_VISUAL_INPUT",FormattableString.Invariant(
                $"attempt={attempt:N} sample={input.Sample} status=wpf-committed queue_ms={Ms(input.Enqueued,input.SendStart):F2} write_ms={Ms(input.SendStart,input.Sent):F2} native_frame_ms={Ms(input.Sent,input.FirstFrameTime):F2} wpf_ms={Ms(input.FirstFrameTime,done.Commit):F2} elapsed_ms={Ms(input.Enqueued,done.Commit):F2}"));
        }
        if(expired is {} sequence)
            InputTrace.Write("NATIVE_RDP_VISUAL_INPUT",$"attempt={attempt:N} sample={sequence} status=timeout");
    }

    private static int? Marker(int width,int height,int stride,ReadOnlySpan<byte> pixels)
    {
        if(width<200 || height<130 || stride<width*4 || pixels.Length<(long)height*stride)return null;
        int offset=(height/2)*stride+(width/2-90)*4;
        var left=pixels.Slice(offset,4);
        var right=pixels.Slice(offset+9*80,4);
        if(left[0]<195 || left[1]>60 || left[2]<195 || right[0]<195 || right[1]<195 || right[2]>60)
            return null;
        int generation=0;
        for(int bit=0;bit<8;bit++)
        {
            var cell=pixels.Slice(offset+(bit+1)*80,4);
            if(cell[0]>=190 && cell[1]>=190 && cell[2]>=190)generation|=1<<bit;
            else if(cell[0]>80 || cell[1]>80 || cell[2]>80)return null;
        }
        return generation;
    }
}
