#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// One unnamed section per connection. The host assigns a free slot before a
// synchronous poll. A reply hands that slot back to the host until reuse.
internal sealed class NativeRdpWorkerRaster : IDisposable
{
    internal const int BufferedSlots=3;
    private const uint Read=4,Write=2;
    private readonly SafeFileHandle _section;
    private readonly MappedView _view;
    private readonly bool _writable;
    internal int Capacity {get;}
    internal int Slots {get;}

    private sealed class MappedView : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal MappedView(nint address):base(true)=>SetHandle(address);
        protected override bool ReleaseHandle()=>UnmapViewOfFile(handle);
    }

    private NativeRdpWorkerRaster(SafeFileHandle section,int capacity,uint access,int slots)
    {
        _section=section;
        _writable=access==Write;
        Capacity=capacity;
        if(slots is not (1 or BufferedSlots))
        {
            section.Dispose();
            throw new ArgumentOutOfRangeException(nameof(slots));
        }
        Slots=slots;
        nint address=MapViewOfFile(section,access,0,0,checked((nuint)(capacity*slots)));
        if(address==0 && _writable && slots==BufferedSlots)
        {
            // The same handle can still serve a single-slot peer.
            address=MapViewOfFile(section,access,0,0,(nuint)capacity);
            Slots=1;
        }
        if(address==0)
        {
            int error=Marshal.GetLastWin32Error();
            section.Dispose();
            throw new Win32Exception(error);
        }
        _view=new(address);
    }

    private static int PacketSize(DevRdpRasterSize raster)
    {
        if(!raster.EligibleForRequest)throw new ArgumentException("Invalid RDP worker raster");
        return checked(48+raster.Width*raster.Height*4);
    }

    internal static NativeRdpWorkerRaster Create(DevRdpRasterSize raster,int slots=1)
    {
        int size=PacketSize(raster);
        if(slots is not (1 or BufferedSlots))throw new ArgumentOutOfRangeException(nameof(slots));
        return new(CreateFileMapping(new(-1),0,4,0,checked((uint)(size*slots)),null),size,Read,slots);
    }

    internal static NativeRdpWorkerRaster CreateForSession(DevRdpRasterSize raster)
    {
        if(Environment.GetEnvironmentVariable("SOULLINK_RDP_LEASE_PRESENT")!="0")
        {
            try {return Create(raster,BufferedSlots);}
            catch(Win32Exception) { } // A smaller section may still fit under commit pressure.
        }
        return Create(raster);
    }

    internal static NativeRdpWorkerRaster Receive(long handle,DevRdpRasterSize raster,int slots=1)=>
        new(new SafeFileHandle((nint)handle,ownsHandle:true),PacketSize(raster),Write,slots);

    internal long DuplicateFor(SafeProcessHandle child)
    {
        if(!DuplicateHandle(GetCurrentProcess(),_section,child,out nint result,Write,false,0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }

    internal nint WriteView => WriteSlot(0);

    internal nint WriteSlot(int slot)
    {
        if(!_writable || _section.IsClosed)throw new InvalidOperationException("No writable RDP worker raster");
        if((uint)slot>=(uint)Slots)throw new ArgumentOutOfRangeException(nameof(slot));
        return _view.DangerousGetHandle()+slot*Capacity;
    }

    // Keep the mapping alive across worker exit, including the last WPF callback.
    internal nint AcquireRead(int slot)
    {
        if(_writable || _section.IsClosed)throw new InvalidOperationException("No readable RDP worker raster");
        if((uint)slot>=(uint)Slots)throw new ArgumentOutOfRangeException(nameof(slot));
        bool acquired=false;
        _view.DangerousAddRef(ref acquired);
        return _view.DangerousGetHandle()+slot*Capacity;
    }

    internal void ReleaseRead()=>_view.DangerousRelease();

    internal unsafe ReadOnlySpan<byte> ReadLeasedSlot(int slot)
    {
        if(_writable || (uint)slot>=(uint)Slots)throw new ArgumentOutOfRangeException(nameof(slot));
        return new((void*)(_view.DangerousGetHandle()+slot*Capacity),Capacity);
    }

    internal void CopyTo(byte[] target)
    {
        if(target.Length!=Capacity)throw new ArgumentException("RDP worker raster size changed");
        var address=AcquireRead(0);
        try { Marshal.Copy(address,target,0,target.Length); }
        finally { ReleaseRead(); }
    }

    public void Dispose()
    {
        _section.Dispose();
        _view.Dispose();
    }

    [DllImport("kernel32.dll",EntryPoint="CreateFileMappingW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFileMapping(nint file,nint security,uint protect,uint high,uint low,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern nint MapViewOfFile(SafeFileHandle mapping,uint access,uint high,uint low,nuint bytes);
    [DllImport("kernel32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(nint view);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess,SafeFileHandle source,SafeProcessHandle targetProcess,
        out nint target,uint access,[MarshalAs(UnmanagedType.Bool)] bool inherit,uint options);
}
#endif
