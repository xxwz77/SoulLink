using System;
using System.Globalization;
using System.Threading;

namespace SoulLink.Services;

internal enum NativeTabConnectStage
{
    ListenerReady, TcpConnected, PeerVerified, NativeActivated, NamedLogin, CompleteBitmap, WpfCommit,
    FirstNativeRead
}

// The connection worker and the WPF dispatcher share this one diagnostic.
// A stage is recorded once, and failure or first WPF commit emits one result.
internal sealed class NativeTabConnectTiming(Guid attempt,TimeProvider clock,Action<string> report)
{
    private readonly long _started=clock.GetTimestamp();
    private readonly long[] _stages=new long[8];
    // Startup receipts are recorded by the sole native reader before frames go to WPF.
    private int _polls,_pollsToNamed,_noPduBeforeNamed;
    private ulong _previousPdus,_pdusThroughNamed,_nativeNamed,_nativeNamedPoll,_nativeComplete,_nativeCompletePoll;
    private int _finished;

    internal static NativeTabConnectTiming? Create(Guid attempt)=>InputTrace.Enabled
        ?new(attempt,TimeProvider.System,static message=>InputTrace.Write("NATIVE_RDP_CONNECT_TIMING",message))
        :null;

    internal void Record(NativeTabConnectStage stage)
    {
        ref long slot=ref _stages[(int)stage];
        if(Volatile.Read(ref slot)==0)
            Interlocked.CompareExchange(ref slot,clock.GetElapsedTime(_started).Ticks+1,0);
    }

    internal void RecordNativeReceipt(in DevSustainReply receipt)
    {
        _polls++;
        if(_pollsToNamed==0)
        {
            if(receipt.Notice==1)
            {
                _pollsToNamed=_polls;
                _pdusThroughNamed=receipt.AcceptedPdus;
                if(receipt.NamedMs>0 && receipt.NamedMs<=receipt.ThisPollMs)
                {
                    _nativeNamed=receipt.NamedMs;
                    _nativeNamedPoll=receipt.ThisPollMs;
                }
            }
            else if(receipt.AcceptedPdus==_previousPdus)_noPduBeforeNamed++;
        }
        _previousPdus=receipt.AcceptedPdus;
        if(_nativeComplete==0 && receipt.FirstCompleteMs>0 && receipt.FirstCompleteMs<=receipt.ThisPollMs)
        {
            _nativeComplete=receipt.FirstCompleteMs;
            _nativeCompletePoll=receipt.ThisPollMs;
        }
    }

    private static long NativeTick(ulong value)=>value is >0 and <=long.MaxValue?(long)value:-1;
    private static long NativeNotificationDelay(ulong when,ulong poll)=>when>0 && poll>=when && poll-when<=long.MaxValue
        ?(long)(poll-when):-1;

    private double Milliseconds(NativeTabConnectStage stage)
    {
        long value=Volatile.Read(ref _stages[(int)stage]);
        return value==0?-1:TimeSpan.FromTicks(value-1).TotalMilliseconds;
    }

    internal void Finish()
    {
        if(Interlocked.Exchange(ref _finished,1)!=0)return;
        double elapsed=clock.GetElapsedTime(_started).TotalMilliseconds;
        double wpf=Milliseconds(NativeTabConnectStage.WpfCommit);
        try
        {
            report(string.Create(CultureInfo.InvariantCulture,
                $"attempt={attempt:N} wpf_committed={(wpf>=0?1:0)} " +
                $"listener_ready_ms={Milliseconds(NativeTabConnectStage.ListenerReady):F2} tcp_connected_ms={Milliseconds(NativeTabConnectStage.TcpConnected):F2} " +
                $"peer_verified_ms={Milliseconds(NativeTabConnectStage.PeerVerified):F2} native_active_ms={Milliseconds(NativeTabConnectStage.NativeActivated):F2} " +
                $"named_login_ms={Milliseconds(NativeTabConnectStage.NamedLogin):F2} complete_bitmap_ms={Milliseconds(NativeTabConnectStage.CompleteBitmap):F2} " +
                $"wpf_commit_ms={wpf:F2} elapsed_ms={elapsed:F2} " +
                $"first_native_read_ms={Milliseconds(NativeTabConnectStage.FirstNativeRead):F2} startup_polls={_polls} " +
                $"polls_to_named={_pollsToNamed} no_pdu_polls_before_named={_noPduBeforeNamed} pdus_through_named={_pdusThroughNamed} " +
                $"native_named_ms={NativeTick(_nativeNamed)} native_named_to_poll_ms={NativeNotificationDelay(_nativeNamed,_nativeNamedPoll)} " +
                $"native_complete_ms={NativeTick(_nativeComplete)} native_complete_to_poll_ms={NativeNotificationDelay(_nativeComplete,_nativeCompletePoll)}"));
        }
        catch(Exception) { }
    }
}
