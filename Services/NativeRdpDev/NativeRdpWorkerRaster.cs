#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// One unnamed section per connection. The synchronous request/reply exchanges
// ownership, so a later native poll cannot overwrite an unread CPU frame.
internal sealed class NativeRdpWorkerRaster : IDisposable
{
    private const uint Read=4,Write=2;
    private readonly SafeFileHandle _section;
    private readonly nint _view;
    internal int Capacity {get;}

    private NativeRdpWorkerRaster(SafeFileHandle section,int capacity,uint access)
    {
        _section=section;
        Capacity=capacity;
        _view=MapViewOfFile(section,access,0,0,(nuint)capacity);
        if(_view==0)
        {
            int error=Marshal.GetLastWin32Error();
            section.Dispose();
            throw new Win32Exception(error);
        }
    }

    private static int PacketSize(DevRdpRasterSize raster)
    {
        if(!raster.EligibleForRequest)throw new ArgumentException("Invalid RDP worker raster");
        return checked(48+raster.Width*raster.Height*4);
    }

    internal static NativeRdpWorkerRaster Create(DevRdpRasterSize raster)
    {
        int size=PacketSize(raster);
        return new(CreateFileMapping(new(-1),0,4,0,(uint)size,null),size,Read);
    }

    internal static NativeRdpWorkerRaster Receive(long handle,DevRdpRasterSize raster)=>
        new(new SafeFileHandle((nint)handle,ownsHandle:true),PacketSize(raster),Write);

    internal long DuplicateFor(SafeProcessHandle child)
    {
        if(!DuplicateHandle(GetCurrentProcess(),_section,child,out nint result,Write,false,0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }

    internal void Publish(byte[] data)
    {
        if(data.Length!=Capacity)throw new ArgumentException("RDP worker raster size changed");
        Marshal.Copy(data,0,_view,data.Length);
    }

    internal void CopyTo(byte[] target)
    {
        if(target.Length!=Capacity)throw new ArgumentException("RDP worker raster size changed");
        Marshal.Copy(_view,target,0,target.Length);
    }

    public void Dispose()
    {
        if(!_section.IsClosed)UnmapViewOfFile(_view);
        _section.Dispose();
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
