using System;
using System.Threading;

namespace SoulLink.Services;

internal enum DevCopyMode {Normal, Reduced, Hidden, RemotePending, VerifiedRemotePaused}
internal readonly record struct DevCopyCounts(long NativePolls,long DestinationPolls,long NativeBytes,
    long Allocations,long AllocationBytes,long Backpressure,long QueueDrops,long WpfWrites,long WpfBytes);

internal sealed class DevCopyAccounting
{
    private sealed class Counters
    {
        internal long Polls,Destinations,NativeBytes,Allocations,AllocationBytes,Backpressure,QueueDrops,WpfWrites,WpfBytes;
    }

    private readonly Counters[] _data=[new(),new(),new(),new(),new()];
    internal DevCopyCounts Read(DevCopyMode mode)
    {
        var c=_data[(int)mode];
        return new(Interlocked.Read(ref c.Polls),Interlocked.Read(ref c.Destinations),Interlocked.Read(ref c.NativeBytes),
            Interlocked.Read(ref c.Allocations),Interlocked.Read(ref c.AllocationBytes),Interlocked.Read(ref c.Backpressure),
            Interlocked.Read(ref c.QueueDrops),Interlocked.Read(ref c.WpfWrites),Interlocked.Read(ref c.WpfBytes));
    }

    internal void Poll(DevCopyMode mode,bool nativeDest,bool pressure)
    {
        var c=_data[(int)mode];Interlocked.Increment(ref c.Polls);
        if(nativeDest)Interlocked.Increment(ref c.Destinations);
        if(pressure)Interlocked.Increment(ref c.Backpressure);
    }

    internal void Allocate(DevCopyMode mode,int bytes)
    {
        var c=_data[(int)mode];Interlocked.Increment(ref c.Allocations);Interlocked.Add(ref c.AllocationBytes,bytes);
    }

    internal void NativeWrite(DevCopyMode mode,int bytes)=>Interlocked.Add(ref _data[(int)mode].NativeBytes,bytes);
    internal void Drop(DevCopyMode mode)=>Interlocked.Increment(ref _data[(int)mode].QueueDrops);
    internal void WpfWrite(DevCopyMode mode,int bytes)
    {
        var c=_data[(int)mode];Interlocked.Increment(ref c.WpfWrites);Interlocked.Add(ref c.WpfBytes,bytes);
    }
}

// Not ArrayPool.Shared: a buffer can never revert into another socket/account's pool.
// At most three exact-length native destinations cover one native call, one latest queue
// slot and the WPF synchronous reader. No memory expansion during contention.
internal sealed class DevSustainFrameBuffers : IDisposable
{
    internal const int Maximum=3;
    private readonly int _size;
    private readonly object _gate=new();
    private readonly byte[]?[] _storage=new byte[]?[Maximum];
    private readonly Lease?[] _owned=new Lease?[Maximum];
    private bool _closed;
#if NATIVE_RDP_CONNECTION_WORKER
    private readonly NativeRdpWorkerRaster? _mapping;
    internal DevSustainFrameBuffers(int size,NativeRdpWorkerRaster mapping):this(size)
    {
        if(mapping.Capacity!=size || mapping.Slots!=Maximum)throw new ArgumentException(nameof(mapping));
        _mapping=mapping;
    }
#endif

    internal DevSustainFrameBuffers(int size)
    {
        if(size is <48 or >32*1024*1024+48)throw new ArgumentOutOfRangeException(nameof(size));
        _size=size;
    }

    internal Lease? Rent(DevCopyAccounting? accounting,DevCopyMode mode)
    {
        lock(_gate)
        {
            if(_closed)return null;
            for(int i=0;i<Maximum;i++)
            {
                if(_owned[i]!=null)continue;
#if NATIVE_RDP_CONNECTION_WORKER
                if(_mapping!=null)return _owned[i]=new(this,i,_mapping);
#endif
                var arr=_storage[i];
                if(arr==null)
                {
                    arr=_storage[i]=new byte[_size];
                    accounting?.Allocate(mode,_size);
                }
                // Contents aren't cleared between leases of the same owner. Only a verified
                // full native overwrite can become a frame. All buffers are wiped on retirement.
                return _owned[i]=new(this,i,arr);
            }
            return null;
        }
    }

    private void Return(int index,Lease lease)
    {
        lock(_gate)
        {
            if(!ReferenceEquals(_owned[index],lease))return;
            _owned[index]=null;
#if NATIVE_RDP_CONNECTION_WORKER
            _mapping?.ReleaseRead();
#endif
            if(_closed)
            {
                if(_storage[index] is {} contents)Array.Clear(contents);
                _storage[index]=null;
            }
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            _closed=true;
            for(int i=0;i<Maximum;i++)
                if(_owned[i]==null && _storage[i] is {} contents)
                {Array.Clear(contents);_storage[i]=null;}
        }
    }

    internal sealed class Lease:IDisposable
    {
        private DevSustainFrameBuffers? _home;
        private readonly int _slot;
        private readonly byte[]? _value;
        private readonly nint _pointer;
        internal int Slot=>_slot;
        private DevSustainFrameBuffers Home=>Volatile.Read(ref _home)??throw new ObjectDisposedException(nameof(Lease));
        internal nint Pointer {get{_=Home;return _pointer;}}
#if NATIVE_RDP_CONNECTION_WORKER
        internal Lease(DevSustainFrameBuffers home,int slot,NativeRdpWorkerRaster mapping)
        {
            _home=home;
            _slot=slot;
            _pointer=mapping.AcquireRead(slot);
        }
        internal bool BelongsTo(NativeRdpWorkerRaster raster)=>ReferenceEquals(Home._mapping,raster);
#endif
        internal ReadOnlySpan<byte> Bytes
        {
            get
            {
                var home=Home;
#if NATIVE_RDP_CONNECTION_WORKER
                if(home._mapping is {} mapping)return mapping.ReadLeasedSlot(_slot);
#endif
                return _value;
            }
        }
        internal Lease(DevSustainFrameBuffers home,int slot,byte[] value)=>(_home,_slot,_value)=(home,slot,value);
        internal byte[] Data {get{_=Home;return _value??throw new InvalidOperationException("Mapped frame");}}
        public void Dispose()=>Interlocked.Exchange(ref _home,null)?.Return(_slot,this);
    }
}
