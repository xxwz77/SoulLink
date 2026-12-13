using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Mutated only by the connection pump. Input, protocol reads and reporting
// share its worker, so diagnostic batches need neither locks nor a timer.
internal sealed class NativeTabInputTiming(Guid attempt,TimeProvider clock,Action<string> report)
{
    private static readonly TimeSpan Interval=TimeSpan.FromSeconds(5);
    private long _batchStart=clock.GetTimestamp();
    private Durations _queue,_send,_read;
    private int _sendUnconfirmed,_readWaiting,_readNotCompleted;

    internal static NativeTabInputTiming? Create(Guid attempt)=>InputTrace.Enabled
        ?new(attempt,TimeProvider.System,static message=>InputTrace.Write("NATIVE_RDP_TIMING",message))
        :null;

    internal void RecordInput(TimeSpan queued,TimeSpan send,bool accepted)
    {
        _queue.Add(queued);
        _send.Add(send);
        if(!accepted)_sendUnconfirmed++;
    }

    internal void RecordGpuPoll(TimeSpan elapsed,DevSustainReply result)
    {
        _read.Add(elapsed);
        if(result.Stop is 2 or 3)_readWaiting++;
        else if(result.Stop!=1)_readNotCompleted++;
    }

    internal async ValueTask<EndurancePoll> ReadFrameAsync(IDevEnduranceSession session,EndurancePresentation plan,
        CancellationToken token)
    {
        long start=clock.GetTimestamp();
        bool completed=false;
        try
        {
            var result=await session.ReadNextAsync(plan,token).ConfigureAwait(false);
            completed=true;
            if(result.Kind==EndurancePollKind.Waiting)_readWaiting++;
            return result;
        }
        finally
        {
            _read.Add(clock.GetElapsedTime(start));
            if(!completed)_readNotCompleted++;
        }
    }

    internal void FlushIfDue()
    {
        long now=clock.GetTimestamp();
        if(clock.GetElapsedTime(_batchStart,now)<Interval)return;
        _batchStart=now;
        Flush();
    }

    internal void Flush()
    {
        if(_send.Count==0 && _read.Count==0)return;
        // Keep only aggregate durations, counts and the existing connection ID.
        // A diagnostic sink failure must not retire the connection.
        try
        {
            report(FormattableString.Invariant($"attempt={attempt:N} input_count={_send.Count} queue_avg_ms={_queue.Average:F2} queue_max_ms={_queue.Max:F2} send_avg_ms={_send.Average:F2} send_max_ms={_send.Max:F2} send_unconfirmed={_sendUnconfirmed} read_count={_read.Count} read_avg_ms={_read.Average:F2} read_max_ms={_read.Max:F2} read_waiting={_readWaiting} read_not_completed={_readNotCompleted}"));
        }
        catch(Exception) { }
        _queue=_send=_read=default;
        _sendUnconfirmed=_readWaiting=_readNotCompleted=0;
    }

    private struct Durations
    {
        private double _sum;
        internal int Count { get; private set; }
        internal double Max { get; private set; }
        internal readonly double Average=>Count==0?0:_sum/Count;

        internal void Add(TimeSpan elapsed)
        {
            double ms=elapsed.TotalMilliseconds;
            Count++;
            _sum+=ms;
            Max=Math.Max(Max,ms);
        }
    }
}
