#if NATIVE_RDP_CONNECTION_WORKER && NATIVE_A3_RETAINED_GPU
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace SoulLink.Services;

// The swap chain may only target an HWND owned by the worker. This nested,
// disabled child inherits the host slot's clipping, while WPF retains input.
internal sealed class NativeRdpWorkerGpuWindow : IDisposable
{
    private readonly nint _parent;
    private readonly Subclass _procedure;
    private readonly Dispatcher _ui=Dispatcher.CurrentDispatcher;
    private Rect _size;
    private long _repaint;
    internal nint Handle {get;}
    internal long Repaint => System.Threading.Volatile.Read(ref _repaint);
    internal bool IsShown => IsWindowVisible(Handle);

    internal NativeRdpWorkerGpuWindow(long parent,int hostPid)
    {
        _parent=(nint)parent;
        if(_parent==0 || GetWindowThreadProcessId(_parent,out uint actual)==0 || actual!=hostPid)
            throw new InvalidOperationException("RDP worker GPU slot has a different owner");
        _procedure=Paint;
        Handle=CreateWindowEx(0,"STATIC",null,0x58000004,0,0,1,1,_parent,0,0,0);
        if(Handle!=0 && SetWindowSubclass(Handle,_procedure,1,0))return;
        int error=Marshal.GetLastWin32Error();
        if(Handle!=0)DestroyWindow(Handle);
        throw new Win32Exception(error);
    }

    internal bool Resize()
    {
        if(!GetClientRect(_parent,out var next))return false;
        if(next==_size)return true;
        const uint moveWithoutCopy=0x0010|0x0004|0x0100; // No activate, z-order change or old client pixels.
        if(!_ui.Invoke(()=>SetWindowPos(Handle,0,0,0,Math.Max(1,next.Right),Math.Max(1,next.Bottom),moveWithoutCopy)))
            return false;
        _size=next;
        System.Threading.Interlocked.Increment(ref _repaint);
        return true;
    }

    private nint Paint(nint hwnd,uint message,nuint wparam,nint lparam,nuint id,nuint data)
    {
        if(message==0x0014)return 1; // WM_ERASEBKGND
        if(message==0x0084)return -1; // HTTRANSPARENT
        if(message!=0x000f)return DefSubclassProc(hwnd,message,wparam,lparam);
        if(GetUpdateRect(hwnd,0,false))System.Threading.Interlocked.Increment(ref _repaint);
        ValidateRect(hwnd,0);
        return 0;
    }

    public void Dispose()
    {
        _ui.Invoke(()=>
        {
            RemoveWindowSubclass(Handle,_procedure,1);
            DestroyWindow(Handle);
        });
    }

    internal static bool OwnedChild(long child,nint expectedParent,int workerPid)=>
        child!=0 && GetWindowThreadProcessId((nint)child,out uint owner)!=0 &&
        owner==workerPid && GetParent((nint)child)==expectedParent;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(int Left,int Top,int Right,int Bottom);
    private delegate nint Subclass(nint hwnd,uint message,nuint wparam,nint lparam,nuint id,nuint data);
    [DllImport("user32.dll",EntryPoint="CreateWindowExW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern nint CreateWindowEx(uint exStyle,string type,string? text,uint style,int x,int y,int width,int height,
        nint parent,nint menu,nint instance,nint parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd,nint insert,int x,int y,int width,int height,uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetUpdateRect(nint hwnd,nint rect,bool erase);
    [DllImport("user32.dll")]
    private static extern bool ValidateRect(nint hwnd,nint rect);
    [DllImport("comctl32.dll",SetLastError=true)]
    private static extern bool SetWindowSubclass(nint hwnd,Subclass procedure,nuint id,nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd,Subclass procedure,nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd,uint message,nuint wparam,nint lparam);
}
#endif
