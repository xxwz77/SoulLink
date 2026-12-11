using System;
using System.Threading; using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Rdp.ViewerProof;
using SoulLink.Services;

namespace SoulLink.Rdp.NativeShell;

internal enum A3ReadStop : uint { Ready=1, Deadline=2, Budget=3, Retired=4, Unsupported=5,
    Ended=6, ProfileRejected=7, AlreadyConsumed=8,
    ServerErrorInfo=9, FramingFailure=10, ServerMcsDisconnect=11,
    ServerLogonDeferred=12, ServerLogonFailed=13,
    ProfileNotProven=14, UnexpectedStaticChannel=15, ActiveShareInvalid=16,
    SurfaceDimensionsRejected=17, SurfaceAllocationRejected=18, UnexpectedWindowing=19, Invalid=0x100 }
internal enum A3LoginNotice : uint { None=0, NamedAndMatched=1, Plain=2, ServerFailure=3, DifferentIdentity=4,
    ServerLogonContinuing=5, ServerNeedsUserAction=6 }
internal enum A3FirstView { Neither, NamedLoginOnly, DisplayOnly, NamedLoginAndDisplay }

// Only the DLL's actual authenticated session call can produce this object.
// A sample file or an SLF1 header never creates a trusted share.
internal sealed class A3FirstFrameCarrier
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ReadReply
    {
        public uint Stop,Notice,FrameBytes,ShareId;
        public ulong TransportEpoch,ShareEpoch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadReplyV2
    {
        public ReadReply BaseReply;
        public uint DiagnosticPath, DiagnosticClass, ProtocolKind, HeaderFlags, ProfileMode, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadReplyV3
    {
        public ReadReplyV2 Prefix;
        public uint BitmapRejectReason, DeclaredRectangleCount, BitmapBppCategory, BitmapFlags;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Read(IntPtr session,out ReadReply reply,IntPtr frame,nuint cap);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ReadV2(IntPtr session,out ReadReplyV2 reply,IntPtr frame,nuint cap);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ReadV3(IntPtr session,out ReadReplyV3 reply,IntPtr frame,nuint cap);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Size();
    private int _retired;

    internal A3ReadStop Stop {get;}
    internal A3LoginNotice Notice {get;}
    internal NativeFrameRoute Route {get;}
    internal A3UnsupportedDiagnostic? RejectedUpdate {get;}
    internal A3BitmapRejectDiagnostic? RejectedBitmap {get;}
    private byte[]? _frame;
    internal bool Current => Volatile.Read(ref _retired)==0 && _frame!=null;
    private A3FirstFrameCarrier(A3ReadStop stop,A3LoginNotice notice,NativeFrameRoute route,byte[]? frame,
        A3UnsupportedDiagnostic? rejectedUpdate=null,A3BitmapRejectDiagnostic? rejectedBitmap=null)
    {
        Stop=stop;Notice=notice;Route=route;_frame=frame;RejectedUpdate=rejectedUpdate;RejectedBitmap=rejectedBitmap;
    }

    internal async ValueTask<PublicationResult> Publish(PublicationLease lease,ActivatedNativeShare owner,CancellationToken ct)
    {
        byte[]? frame=Volatile.Read(ref _frame);
        if(frame==null || !Current || ct.IsCancellationRequested) return PublicationResult.Stale;
        using var readOnly=new MemoryStream(frame,writable:false);
        return await lease.OnCompleteAsync(owner,1,readOnly,ct);
    }

    internal void Retire()
    {
        Interlocked.Exchange(ref _retired,1);
        var old=Interlocked.Exchange(ref _frame,null);
        if(old!=null) CryptographicOperations.ZeroMemory(old);
    }

    internal static A3FirstFrameCarrier ReadPinnedBorrowedSession(
        IntPtr hashCheckedDll,IntPtr ownedSession,int width,int height,CancellationToken ct)
    {
        var invalid=new A3FirstFrameCarrier(A3ReadStop.Invalid,A3LoginNotice.None,default,null);
        if(ct.IsCancellationRequested || hashCheckedDll==IntPtr.Zero || ownedSession==IntPtr.Zero ||
            width is <200 or >4096 || height is <200 or >4096 || (long)width*height>8388608) return invalid;
        if(!TryGetOptionalV3(hashCheckedDll,out var reader3)) return invalid;
        ReadV2? reader2=null;
        Read? reader1=null;
        if(reader3==null && (!TryGetOptionalV2(hashCheckedDll,out reader2) ||
            (reader2==null && !TryGet(hashCheckedDll,out reader1)))) return invalid;

        byte[] local=GC.AllocateUninitializedArray<byte>(48+width*height*4);
        try
        {
            if(ct.IsCancellationRequested) return invalid;
            uint rc;
            ReadReply got;
            ReadReplyV2 ext=default;
            ReadReplyV3 bitmap=default;
            var pinned=GCHandle.Alloc(local,GCHandleType.Pinned);
            try
            {
                // Decide ABI before reading. The read consumes the native stream once; there is no downgrade/retry after either call.
                if(reader3!=null)
                {
                    rc=reader3(ownedSession,out bitmap,pinned.AddrOfPinnedObject(),(nuint)local.Length);
                    ext=bitmap.Prefix;
                    got=ext.BaseReply;
                }
                else if(reader2!=null)
                {
                    rc=reader2(ownedSession,out ext,pinned.AddrOfPinnedObject(),(nuint)local.Length);
                    got=ext.BaseReply;
                }
                else rc=reader1!(ownedSession,out got,pinned.AddrOfPinnedObject(),(nuint)local.Length);
            }
            finally { pinned.Free(); }
            if(ct.IsCancellationRequested || !TryReadClassification(rc,got,out var stop,out var notice)) return invalid;
            A3UnsupportedDiagnostic? diagnostic=null;
            if((reader3!=null || reader2!=null) && !TryReadDiagnostic(stop,ext,out diagnostic)) return invalid;
            A3BitmapRejectDiagnostic? bitmapDiagnostic=null;
            if(reader3!=null && !TryReadBitmapDiagnostic(stop,bitmap,out bitmapDiagnostic)) return invalid;
            var route=new NativeFrameRoute(got.TransportEpoch,got.ShareEpoch,got.ShareId,width,height);
            if(got.FrameBytes==0) return new(stop,notice,route,null,diagnostic,bitmapDiagnostic);
            if(got.FrameBytes!=local.Length || stop is not (A3ReadStop.Ready or A3ReadStop.Deadline or A3ReadStop.Budget) ||
                notice is A3LoginNotice.ServerFailure or A3LoginNotice.DifferentIdentity ||
                !NativeCompleteFrame.TryDecode(local,out var frame) || frame.Route!=route) return invalid;
            if(notice is A3LoginNotice.ServerLogonContinuing or A3LoginNotice.ServerNeedsUserAction)
                return new(stop,notice,route,null);
            var result=new A3FirstFrameCarrier(stop,notice,route,local);
            local=null!;
            return result;
        }
        finally {if(local!=null) CryptographicOperations.ZeroMemory(local);}
    }

    private static bool TryReadClassification(uint rc,ReadReply got,out A3ReadStop stop,out A3LoginNotice notice)
    {
        stop=(A3ReadStop)got.Stop;notice=(A3LoginNotice)got.Notice;
        if(got.Stop!=rc || !Enum.IsDefined(stop) || !Enum.IsDefined(notice)) return false;
        // These exits occur before reading server login or frame data. A contradictory
        // envelope cannot claim it saw either, even if the numeric enums are known.
        if(stop is A3ReadStop.ProfileRejected or (>= A3ReadStop.ProfileNotProven and <= A3ReadStop.UnexpectedWindowing))
            return notice==A3LoginNotice.None && got.FrameBytes==0;
        return true;
    }

    private static bool TryReadDiagnostic(A3ReadStop stop,ReadReplyV2 ext,out A3UnsupportedDiagnostic? result)
    {
        result=null;
        if(stop!=A3ReadStop.Unsupported)
            return ext.DiagnosticPath==0 && ext.DiagnosticClass==0 && ext.ProtocolKind==0 &&
                ext.HeaderFlags==0 && ext.ProfileMode==0 && ext.Reserved==0;
        if(ext.BaseReply.FrameBytes!=0 || ext.Reserved!=0 || ext.ProfileMode!=1 ||
            ext.DiagnosticPath is <1 or >4 || ext.DiagnosticClass is <1 or >18 ||
            (ext.ProtocolKind>ushort.MaxValue && ext.ProtocolKind!=uint.MaxValue) || ext.HeaderFlags>0x00ff_ffff)
            return false;
        result=new(ext.DiagnosticPath,ext.DiagnosticClass,ext.ProtocolKind,ext.HeaderFlags,ext.ProfileMode);
        return true;
    }

    private static bool TryReadBitmapDiagnostic(A3ReadStop stop,ReadReplyV3 ext,out A3BitmapRejectDiagnostic? result)
    {
        result=null;
        var p=ext.Prefix;
        bool bitmap=stop==A3ReadStop.Unsupported && p.ProtocolKind==1 &&
            ((p.DiagnosticClass==6 && p.DiagnosticPath is 1 or 2) ||
             (p.DiagnosticClass==12 && p.DiagnosticPath is 3 or 4));
        if(!bitmap) return ext.BitmapRejectReason==0 && ext.DeclaredRectangleCount==0 &&
            ext.BitmapBppCategory==0 && ext.BitmapFlags==0;
        uint reason=ext.BitmapRejectReason&0xffff, scanCategory=ext.BitmapRejectReason>>16;
        bool described=reason is >=1 and <=18 && scanCategory==0;
        if(reason is >0x100 and <=0x1ff)
        {
            uint mask=reason&0xff;
            // An incomplete header carries only that bit. A nonzero scan category
            // can accompany only the fixed scan-relationship mismatch, never raw scan width.
            described=ext.DeclaredRectangleCount!=0 && ext.BitmapBppCategory==24 && ext.BitmapFlags==1 &&
                ((mask&1)==0 || mask==1) && (scanCategory==0 || (scanCategory<=8 && (mask&0x20)!=0));
        }
        if(!described || ext.DeclaredRectangleCount>ushort.MaxValue ||
            ext.BitmapBppCategory is not (0 or 8 or 15 or 16 or 24 or 32 or 255) ||
            (ext.BitmapFlags & ~0x0401u)!=0) return false;
        result=new(reason,ext.DeclaredRectangleCount,ext.BitmapBppCategory,ext.BitmapFlags,scanCategory);
        return true;
    }

    internal static bool VerifyOptionalV2Abi(IntPtr module) => TryGetOptionalV2(module,out _);
    internal static bool VerifyOptionalV3Abi(IntPtr module) => TryGetOptionalV3(module,out _);

    internal static bool VerifyInvalidHandleCannotReadV3(IntPtr module)
    {
        if(!TryGetOptionalV3(module,out var read) || read==null) return false;
        byte[] marker=[123];
        var pinned=GCHandle.Alloc(marker,GCHandleType.Pinned);
        try
        {
            uint rc=read(IntPtr.Zero,out var reply,pinned.AddrOfPinnedObject(),1);
            return rc==(uint)A3ReadStop.Invalid && reply.Prefix.BaseReply.Stop==rc && reply.Prefix.BaseReply.FrameBytes==0 &&
                marker[0]==123 &&
                TryReadDiagnostic(A3ReadStop.Invalid,reply.Prefix,out var protocol) && protocol==null &&
                TryReadBitmapDiagnostic(A3ReadStop.Invalid,reply,out var bitmap) && bitmap==null;
        }
        finally { pinned.Free(); }
    }

    internal static bool VerifyInvalidHandleCannotReadV2(IntPtr module)
    {
        if(!TryGetOptionalV2(module,out var read) || read==null) return false;
        byte[] marker=[123];
        var pinned=GCHandle.Alloc(marker,GCHandleType.Pinned);
        try
        {
            uint rc=read(IntPtr.Zero,out var reply,pinned.AddrOfPinnedObject(),1);
            return rc==(uint)A3ReadStop.Invalid && reply.BaseReply.Stop==rc && reply.BaseReply.FrameBytes==0 &&
                marker[0]==123 && TryReadDiagnostic(A3ReadStop.Invalid,reply,out var diagnostic) && diagnostic==null;
        }
        finally { pinned.Free(); }
    }

    internal static bool VerifyInvalidHandleCannotRead(IntPtr module)
    {
        if(!TryGet(module,out var read)) return false;
        byte[] marker=[123];
        var pinned=GCHandle.Alloc(marker,GCHandleType.Pinned);
        try
        {
            uint rc=read(IntPtr.Zero,out var reply,pinned.AddrOfPinnedObject(),1);
            return rc==(uint)A3ReadStop.Invalid && reply.Stop==rc && reply.FrameBytes==0 && marker[0]==123;
        }
        finally { pinned.Free(); }
    }

#if A3_COMPOSED_FIXTURE
    internal static A3FirstFrameCarrier ForFixture(A3LoginNotice notice,byte[] data)
    {
        if(!NativeCompleteFrame.TryDecode(data,out var frame)) throw new InvalidDataException();
        return new(A3ReadStop.Ready,notice,frame.Route,(byte[])data.Clone());
    }

    internal static A3FirstFrameCarrier ForTerminalFixture(uint reportedStop,uint wireStop,uint wireNotice)
    {
        var reply=new ReadReply{Stop=wireStop,Notice=wireNotice};
        return TryReadClassification(reportedStop,reply,out var stop,out var notice)
            ? new(stop,notice,default,null) : new(A3ReadStop.Invalid,A3LoginNotice.None,default,null);
    }

    internal static A3FirstFrameCarrier ForTerminalV2Fixture(uint stop,uint notice,uint path,uint classification,
        uint kind,uint flags,uint mode,uint reserved=0,uint frameBytes=0)
    {
        var reply=new ReadReplyV2{BaseReply=new(){Stop=stop,Notice=notice,FrameBytes=frameBytes},
            DiagnosticPath=path,DiagnosticClass=classification,ProtocolKind=kind,HeaderFlags=flags,ProfileMode=mode,Reserved=reserved};
        return TryReadClassification(stop,reply.BaseReply,out var classificationStop,out var typedNotice) &&
            TryReadDiagnostic(classificationStop,reply,out var diagnostic)
            ? new(classificationStop,typedNotice,default,null,diagnostic)
            : new(A3ReadStop.Invalid,A3LoginNotice.None,default,null);
    }

    internal static A3FirstFrameCarrier ForTerminalV3Fixture(uint stop,uint notice,uint path,uint classification,
        uint kind,uint protocolFlags,uint mode,uint reason,uint count,uint bpp,uint bitmapFlags)
    {
        var reply=new ReadReplyV3
        {
            Prefix=new(){BaseReply=new(){Stop=stop,Notice=notice},DiagnosticPath=path,DiagnosticClass=classification,
                ProtocolKind=kind,HeaderFlags=protocolFlags,ProfileMode=mode},
            BitmapRejectReason=reason,DeclaredRectangleCount=count,BitmapBppCategory=bpp,BitmapFlags=bitmapFlags
        };
        return TryReadClassification(stop,reply.Prefix.BaseReply,out var classificationStop,out var typedNotice) &&
            TryReadDiagnostic(classificationStop,reply.Prefix,out var diagnostic) &&
            TryReadBitmapDiagnostic(classificationStop,reply,out var bitmap)
            ? new(classificationStop,typedNotice,default,null,diagnostic,bitmap)
            : new(A3ReadStop.Invalid,A3LoginNotice.None,default,null);
    }
#endif
    private static bool TryGetOptionalV3(IntPtr module,out ReadV3? reader)
    {
        reader=null;
        bool gotSize=NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_reply_size_v3",out var size);
        bool gotRead=NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_v3",out var read);
        if(!gotSize && !gotRead) return true;
        if(!gotSize || !gotRead || Marshal.SizeOf<ReadReplyV3>()!=72 ||
            Marshal.GetDelegateForFunctionPointer<Size>(size)()!=72) return false;
        reader=Marshal.GetDelegateForFunctionPointer<ReadV3>(read);
        return true;
    }

    private static bool TryGetOptionalV2(IntPtr module,out ReadV2? reader)
    {
        reader=null;
        bool gotSize=NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_reply_size_v2",out var size);
        bool gotRead=NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_v2",out var read);
        if(!gotSize && !gotRead) return true;
        if(!gotSize || !gotRead || Marshal.SizeOf<ReadReplyV2>()!=56 ||
            Marshal.GetDelegateForFunctionPointer<Size>(size)()!=56) return false;
        reader=Marshal.GetDelegateForFunctionPointer<ReadV2>(read);
        return true;
    }

    private static bool TryGet(IntPtr module,out Read reader)
    {
        reader=null!;
        if(Marshal.SizeOf<ReadReply>()!=32 ||
            !NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_reply_size_v1",out var size) ||
            Marshal.GetDelegateForFunctionPointer<Size>(size)()!=32 ||
            !NativeLibrary.TryGetExport(module,"sl_native_active_first_frame_v1",out var read))
            return false;
        reader=Marshal.GetDelegateForFunctionPointer<Read>(read);
        return true;
    }
}
