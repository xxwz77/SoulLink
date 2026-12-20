using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal enum NativeManualAction : uint { Probe, Unlock, Relock, KeyDown, KeyUp, Move, ButtonDown, ButtonUp, Wheel, Synchronize }
internal enum NativeManualCondition { Unavailable, Locked, Unlocking, Taken }
internal readonly record struct NativeManualEvent(NativeManualAction Action,ushort Code=0,ushort Flags=0,
    ushort X=0,ushort Y=0,short Wheel=0)
{
    public override string ToString()=>Action.ToString();
}

internal readonly record struct NativeManualScope(Guid Attempt,ulong Transport,ulong ShareEpoch,uint ShareId,
    int Width,int Height,long PresenterEpoch,ulong Painted,ulong GraphicsGeneration=0)
{
    internal bool Valid=>Attempt!=Guid.Empty && Transport!=0 && ShareEpoch!=0 && ShareId!=0 &&
        Width is >=200 and <=1920 && (Width&1)==0 && Height is >=200 and <=1080 && PresenterEpoch>0 && Painted>0;
    internal bool SameOwner(NativeManualScope other)=>(this with {Painted=0})==(other with {Painted=0});
    // If transport accepted a newer complete picture while hidden, the old displayed
    // bitmap is not an input authority while waiting for local wake to repaint it.
    internal static bool PaintUsable(ulong painted,ulong published,ulong suppressedThrough,ulong hiddenThrough)=>
        painted>suppressedThrough && painted<=published && painted>=hiddenThrough;
    public override string ToString()=>nameof(NativeManualScope);
}

// Explicit ABI marshal shape, not an application input command or network target.
[StructLayout(LayoutKind.Sequential)]
internal struct NativeManualRequest
{
    internal const uint Bytes=64;
    public uint Size,Action;
    public ulong Transport,ShareEpoch;
    public uint ShareId,Reserved;
    public ulong Painted,Grant;
    public ushort Code,Flags,X,Y;
    public short Wheel;
    public ushort Reserved2;
    public uint Reserved3;

    internal static NativeManualRequest From(NativeManualScope s,ulong grant,NativeManualEvent e)=>new()
    {
        Size=Bytes,Action=(uint)e.Action,Transport=s.Transport,ShareEpoch=s.ShareEpoch,ShareId=s.ShareId,
        Painted=s.Painted,Grant=grant,Code=e.Code,Flags=e.Flags,X=e.X,Y=e.Y,Wheel=e.Wheel
    };
    public override readonly string ToString()=>nameof(NativeManualRequest);
}

internal interface IExactNativeManualInput
{
    bool SupportsVerifiedManualInput {get;}
    NativeManualScope? ReadManualScope(long presenterEpoch,ulong painted);
    uint WriteManualInput(in NativeManualRequest input);
}

// One controller per existing authenticated RDP connection. The UI only sets
// intent and queues bounded hand gestures. Pump is called by that connection's
// existing single native reader, never by account/automation/global hooks.
internal sealed class NativeManualInputController(Guid exactAttempt,TimeProvider? time=null,
    NativeTabInputTiming? timing=null,NativeTabVisualInputTiming? visualTiming=null,Action? wakeReader=null,
    TimeSpan manualPollTimeout=default)
{
    // Both retained GFX and bitmap v1 exports reject budgets below 20 ms.
    internal const uint NormalPollMs=100, MinimumPollMs=20;
    private readonly uint _manualPollMs=manualPollTimeout.TotalMilliseconds is >=MinimumPollMs and <=NormalPollMs
        ? (uint)manualPollTimeout.TotalMilliseconds : NormalPollMs;

    // GPU negotiates the wake event after mounting its viewport, before the
    // first probe or grant. A wake-capable owner can keep the regular timeout.
    internal void AttachInputWake(Action signal)
    {
        lock(_gate)wakeReader=signal;
    }

    internal Action<bool>? ClipboardAccess { get; set; }

    internal uint PollWaitMs(bool visible)
    {
        if(!visible || _manualPollMs==NormalPollMs)return NormalPollMs;
        lock(_gate)return wakeReader!=null || _requested==null?NormalPollMs:_manualPollMs;
    }

    private const int Capacity=128;
    private const uint Applied=0, NoChange=1, WriteFailed=0x404, Unsupported=0x400;
    private const uint BadInput=0x100, RateLimited=0x403;
    private const ushort RepeatKeyFlag = 4;
    private static readonly TimeSpan FreshAge=TimeSpan.FromMilliseconds(300);
    private readonly TimeProvider _time=time??TimeProvider.System;
    private readonly object _gate=new();
    private readonly List<(NativeManualEvent Event,long At)> _queue=new(Capacity);
    private readonly HashSet<int> _keys=[];
    private readonly HashSet<ushort> _buttons=[];
    private readonly HashSet<int> _sentKeys=[];
    private readonly HashSet<ushort> _sentButtons=[];
    private sealed record Grant(NativeManualScope Scope,ulong Id,ushort? ToggleFlags=null);
    private NativeManualScope? _probed,_attemptedProbe;
    private Grant? _requested,_sent;
    private ulong _positive;
    private bool _fatal,_unsupported;

    private bool Owned(NativeManualScope? s)=>s is {Valid:true} known && known.Attempt==exactAttempt;
    private static bool Same(NativeManualScope? x,NativeManualScope? y)=>x is {} a && y is {} b && a.SameOwner(b);

    internal NativeManualCondition Inspect(NativeManualScope? latest)
    {
        lock(_gate)
        {
            if(_fatal || _unsupported || !Owned(latest) || !Same(_probed,latest))return NativeManualCondition.Unavailable;
            if(_sent is {} active && _requested?.Id==active.Id && Same(active.Scope,latest))
                return NativeManualCondition.Taken;
            return _requested!=null?NativeManualCondition.Unlocking:NativeManualCondition.Locked;
        }
    }

    internal bool Unlock(NativeManualScope scope, ushort? toggleFlags = null)
    {
        lock(_gate)
        {
            if(_fatal || _unsupported || _sent!=null || _requested!=null || !Owned(scope) || !Same(_probed,scope) ||
                _positive==ulong.MaxValue)return false;
            _requested=new(scope,++_positive,toggleFlags);
            wakeReader?.Invoke();
            return true;
        }
    }

    internal void Relock()
    {
        lock(_gate)
        {
            bool hadGrant=_requested!=null;
            RevokeLocked();
            if(hadGrant)wakeReader?.Invoke();
        }
    }

    private void RevokeLocked()
    {
        if (_requested != null) ClipboardAccess?.Invoke(false);
        _requested=null;
        _queue.Clear();_keys.Clear();_buttons.Clear();
    }

    internal bool Enqueue(NativeManualScope scope,NativeManualEvent evt,bool repeat=false)
    {
        lock(_gate)
        {
            if(_fatal || _unsupported || _sent is not {} sent || _requested?.Id!=sent.Id)return false;
            if(!Owned(scope) || !Same(sent.Scope,scope)){RevokeLocked();return false;}
            if(!Validate(scope,evt,repeat))return false;
            if(repeat)evt=evt with {Flags=(ushort)(evt.Flags|RepeatKeyFlag)};
            if(evt.Action==NativeManualAction.Move && _queue.Count>0 && _queue[^1].Event.Action==NativeManualAction.Move)
            { _queue[^1]=(evt,_time.GetTimestamp());return true; }
            if(_queue.Count==Capacity)
            {
                RevokeLocked();
                wakeReader?.Invoke();
                return false;
            }
            bool wasEmpty=_queue.Count==0;
            _queue.Add((evt,_time.GetTimestamp()));
            if(wasEmpty)wakeReader?.Invoke();
            return true;
        }
    }

    // Returns false after an indeterminate write, so this exact connection is
    // retired instead of replaying a held key/click on another tab/transport.
    internal bool Pump(Func<NativeManualScope?> readCurrent,IExactNativeManualInput sink)
    {
        if(!sink.SupportsVerifiedManualInput)return true;
        for(int i=0;i<12;i++)
        {
            var now=readCurrent();
            NativeManualEvent evt;NativeManualScope use;ulong id;
            long? enqueuedAt=null;
            lock(_gate)
            {
                if(_fatal)return false;
                if(!Owned(now) || _requested is {} request && !Same(request.Scope,now))RevokeLocked();
                if(_attemptedProbe.HasValue && !Same(_attemptedProbe,now))
                {
                    // A static desktop can return with the same frame sequence after focus loss.
                    // Its previous successful probe was invalidated and must be allowed again.
                    _probed=null;
                    _attemptedProbe=null;
                }
                if(_sent is {} old && _requested?.Id!=old.Id)
                {
                    // Cleanup uses only the original exact granted transport,
                    // including its previous painted sequence, after focus is gone.
                    evt=new(NativeManualAction.Relock);use=old.Scope;id=old.Id;
                }
                else if(_unsupported || now is not {} scope || !Owned(scope))return true;
                else if(_sent is {} active && _requested?.Id==active.Id)
                {
                    // Recheck the account setting during takeover using the existing poll.
                    ClipboardAccess?.Invoke(true);
                    use=scope;id=active.Id;
                    if(active.ToggleFlags is ushort toggleFlags)
                    {
                        evt=new(NativeManualAction.Synchronize,Flags:toggleFlags);
                    }
                    else
                    {
                        if(_queue.Count==0)return true;
                        var head=_queue[0];
                        if(_time.GetElapsedTime(head.At)>FreshAge)
                        {RevokeLocked();continue;}
                        _queue.RemoveAt(0);evt=head.Event;
                        if(timing!=null || visualTiming!=null)enqueuedAt=head.At;
                    }
                }
                else if(_requested is {} pending)
                {
                    evt=new(NativeManualAction.Unlock);use=scope;id=pending.Id;
                }
                else
                {
                    if(_probed!=null || _attemptedProbe==scope)return true;
                    _attemptedProbe=scope;evt=new(NativeManualAction.Probe);use=scope;id=0;
                }
            }

            if(evt.Action!=NativeManualAction.Relock)
            {
                var last=readCurrent();
                lock(_gate)
                {
                    if(!Owned(last) || !Same(use,last) ||
                        evt.Action!=NativeManualAction.Probe && _requested?.Id!=id)
                    {RevokeLocked();continue;}
                    use=last!.Value;
                }
            }
            var nativeRequest=NativeManualRequest.From(use,id,evt);
            long sendStarted=enqueuedAt.HasValue?_time.GetTimestamp():0;
            uint status;
            try{status=sink.WriteManualInput(nativeRequest);}
            catch(Exception){status=WriteFailed;}
            if(timing!=null && enqueuedAt is {} queued)
                timing.RecordInput(_time.GetElapsedTime(queued,sendStarted),_time.GetElapsedTime(sendStarted),
                    status is Applied or NoChange);
            if(visualTiming!=null && evt.Action==NativeManualAction.KeyDown && status==Applied && enqueuedAt is {} sampled)
                visualTiming.Arm(sampled,sendStarted,_time.GetTimestamp());
            lock(_gate)
            {
                bool written=status is Applied or NoChange;
                switch(evt.Action)
                {
                    case NativeManualAction.Probe:
                        if(status==Applied)_probed=use;
                        if(status==Unsupported)_unsupported=true;
                        break;
                    case NativeManualAction.Unlock:
                        if(status==Applied)
                        {
                            _sent=new(use,id,_requested?.Id==id?_requested.ToggleFlags:null);
                            // Focus can be lost while the unlock is in flight.
                            if (_requested?.Id == id) ClipboardAccess?.Invoke(true);
                        }
                        else {RevokeLocked();_probed=null;}
                        break;
                    case NativeManualAction.Relock:
                        _sent=null;
                        _sentKeys.Clear();
                        _sentButtons.Clear();
                        if(!written && status!=0x402){_fatal=true;return false;}
                        break;
                    default:
                        // The writer did not send or transfer ownership on unsupported input
                        // or a rate-limited event. A failed release goes through native cleanup.
                        if (status==Applied || (status==NoChange && evt.Action is NativeManualAction.KeyUp or NativeManualAction.ButtonUp))
                            ObserveSent(evt);
                        if(written || (status is BadInput or RateLimited) && !OwesRelease(evt))_sent=new(use,id);
                        else {RevokeLocked();_probed=null;}
                        break;
                }
                if(status==WriteFailed){_fatal=true;RevokeLocked();return false;}
            }
        }
        if(wakeReader!=null)
        {
            lock(_gate)
            {
                if(_queue.Count!=0)wakeReader();
            }
        }
        return true;
    }

    private bool OwesRelease(NativeManualEvent evt) => evt.Action switch
    {
        NativeManualAction.KeyUp => _sentKeys.Contains(KeyIdentity(evt)),
        NativeManualAction.ButtonUp => _sentButtons.Contains(evt.Code),
        _ => false
    };

    private void ObserveSent(NativeManualEvent evt)
    {
        switch (evt.Action)
        {
            case NativeManualAction.KeyDown when evt.Flags!=2: _sentKeys.Add(KeyIdentity(evt)); break;
            case NativeManualAction.KeyUp: _sentKeys.Remove(KeyIdentity(evt)); break;
            case NativeManualAction.ButtonDown: _sentButtons.Add(evt.Code); break;
            case NativeManualAction.ButtonUp: _sentButtons.Remove(evt.Code); break;
        }
    }

    private static int KeyIdentity(NativeManualEvent evt) => evt.Code | ((evt.Flags & ~RepeatKeyFlag) << 8);

    private bool Validate(NativeManualScope scope,NativeManualEvent evt,bool repeat)
    {
        if(evt.Action is NativeManualAction.KeyDown or NativeManualAction.KeyUp)
        {
            if(evt.Code is 0 or >0x7f || evt.Flags>2 || evt.Flags==2 && evt.Code!=0x45 ||
                evt.X!=0 || evt.Y!=0 || evt.Wheel!=0)return false;
            int key=evt.Code|(evt.Flags<<8);
            if(evt.Action==NativeManualAction.KeyUp)return !repeat && _keys.Remove(key);
            return repeat?_keys.Contains(key):_keys.Add(key);
        }
        if(repeat || evt.Flags!=0 || evt.X>=scope.Width || evt.Y>=scope.Height)return false;
        if(evt.Action==NativeManualAction.Wheel)
            return evt.Code==0 && evt.Wheel is >=-240 and <=240 && evt.Wheel!=0;
        if(evt.Wheel!=0)return false;
        return evt.Action switch
        {
            NativeManualAction.Move=>evt.Code==0,
            NativeManualAction.ButtonDown=>evt.Code is >=1 and <=5 && _buttons.Add(evt.Code),
            NativeManualAction.ButtonUp=>evt.Code is >=1 and <=5 && _buttons.Remove(evt.Code),
            _=>false
        };
    }
}
