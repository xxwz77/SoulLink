using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Buffers.Binary;
using SoulLink.Rdp.NativeShell;

namespace SoulLink.Services;

// Owns the peer-reviewed package and exact activated session. Contains no dialing API, no prompt,
// and no alternate credential source. The bundle must be provided by trusted first-party DEV code.
internal sealed partial class A3PinnedNativeBundle : IDisposable
{
    private const uint Abi=0x534c0001;
    // Filled in only after the exact separately reviewed A2 package exists.
    private const string ReviewedA2DllHash="403C02585E3226606B303E552DE063C7747E8F0B686658F968CBC02B7574161E";
    private const string A2SnapshotExport="sl_native_a2_os_binding_snapshot_v1";
    private const string A2StartExport="sl_native_login_a2_os_binding_v1";
    private readonly bool _a2Only;

    private readonly bool _sustain,_outputControl,_configuredGeometry,_deferred;
    // Exact additive A2/A3 geometry build; never fall back from this independently pinned module.
    private const string ReviewedGeometryDllHash="2B9E046B37F813A12FB40F7A0E66E89B8CC9A41E3FCC87C92D9EBE58586346B3";
    private const string A2GeometryStartExport="sl_native_login_a2_os_binding_geometry_v1";
    private const string A3GeometryStartExport="sl_native_login_a3_os_binding_geometry_v1";
    private const string ReviewedOutputDllHash="A8A4153A41CBB46FAEF235AE08F2714B814A2E131FB390BBA8E1754F5665F2A7";
    private const string OutputSize="sl_native_active_output_reply_size_v1";
    private const string OutputPoll="sl_native_active_output_poll_v1";
    private const string ReviewedSustainDllHash="C5A1AFC455FA3E960F49AED32F9C7588AB007E953E115F0DB11B873A3757154C";
    private const string SustainSize="sl_native_active_sustain_reply_size_v1";
    private const string SustainPoll="sl_native_active_sustain_poll_v1";
    private A3PinnedNativeBundle(bool a2Only,bool sustain=false,bool output=false,bool geometry=false,bool deferred=false)=>
        (_a2Only,_sustain,_outputControl,_configuredGeometry,_deferred)=(a2Only,sustain,output,geometry,deferred);
    internal static A3PinnedNativeBundle? OpenConfiguredGeometry(string root,EnduranceSlot slot)=>
        ReviewedGeometryDllHash.Length==64 && slot is EnduranceSlot.A2 or EnduranceSlot.A3
            ?OpenPinned(root,slot==EnduranceSlot.A2,true,true,true,Path.GetFileName(root)==DeferredPackageDirectory):null;
    internal static A3PinnedNativeBundle? OpenNegotiatedOutput(string root,EnduranceSlot slot)=>
        slot is EnduranceSlot.A2 or EnduranceSlot.A3?OpenPinned(root,slot==EnduranceSlot.A2,true,true):null;
    internal static A3PinnedNativeBundle? OpenSustained(string trustedRoot,EnduranceSlot slot)=>
        slot is EnduranceSlot.A2 or EnduranceSlot.A3?OpenPinned(trustedRoot,slot==EnduranceSlot.A2,true):null;
    private const uint LoadDllDirectoryAndSystem32=0x00000900;
    private const uint LoadSystem32=0x00000800;
    internal const string Endpoint="127.0.0.4:3389";
    private static readonly (string Name,string Hash)[] Pins =
    [
        ("libunwind.dll",LibUnwindHash),
        ("libc++.dll",LibCppHash),
        ("soullink_official_login.dll","29315FFD66A19657627735DD3D68D71ECFEF8E92F4EDC09EF9D9643768BD2A89")
    ];
    private readonly List<nint> _loaded=[];
    private readonly List<FileStream> _fileProofs=[];
    private readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> _directories=[];
    private nint Module => _loaded[^1];

    internal static A3PinnedNativeBundle? Open(string trustedRoot)=>OpenPinned(trustedRoot,false);
    internal static IA2VerifiedNativeModule? OpenA2(string trustedRoot)
    {
        if(ReviewedA2DllHash.Length!=64) return null;
        var verified=OpenPinned(trustedRoot,true);
        return verified is null ? null : new A2Module(verified);
    }

#if A3_COMPOSED_FIXTURE
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GeometryA2Guard(nint envelope,nint proof,
        ushort width,ushort height,nint reply);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GeometryA3Guard(nint envelope,
        ushort width,ushort height,nint reply);

    internal static bool VerifyGeometryAbiWithoutProfileOrSocket(string root)
    {
        using var a2=OpenConfiguredGeometry(root,EnduranceSlot.A2);
        using var a3=OpenConfiguredGeometry(root,EnduranceSlot.A3);
        if(a2?.VerifyOutputAbiWithoutSocket()!=true || a3?.VerifyOutputAbiWithoutSocket()!=true)return false;
        byte[] guard=new byte[32];
        var pin=GCHandle.Alloc(guard,GCHandleType.Pinned);
        try
        {
            nint inner=pin.AddrOfPinnedObject()+8;
            bool Expected()=>BinaryPrimitives.ReadUInt32LittleEndian(guard.AsSpan(8))==0x100 &&
                guard.AsSpan(12,12).IndexOfAnyExcept((byte)0)<0 &&
                guard.AsSpan(0,8).IndexOfAnyExcept((byte)0xa5)<0 &&
                guard.AsSpan(24,8).IndexOfAnyExcept((byte)0xa5)<0;
            Array.Fill(guard,(byte)0xa5);
            if(a2.Get<GeometryA2Guard>(A2GeometryStartExport)(0,0,1920,1080,inner)!=0x100 || !Expected())return false;
            Array.Fill(guard,(byte)0xa5);
            return a3.Get<GeometryA3Guard>(A3GeometryStartExport)(0,1920,1080,inner)==0x100 && Expected();
        }
        finally {pin.Free();}
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint SnapshotA2Guard(nint projection,nint output);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint StartA2Guard(nint input,nint proof,nint output);

    internal static bool VerifyA2AbiWithoutProfileOrSocket(string root,bool sustain=false)
    {
        if(ReviewedA2DllHash.Length!=64) return false;
        using var module=OpenPinned(root,true,sustain);
        if(module is null) return false;
        byte[] marker=new byte[34];
        Array.Fill(marker,(byte)0xa5);
        var pin=GCHandle.Alloc(marker,GCHandleType.Pinned);
        try
        {
            var snapshot=module.Get<SnapshotA2Guard>(A2SnapshotExport);
            var start=module.Get<StartA2Guard>(A2StartExport);
            nint inner=pin.AddrOfPinnedObject()+1;
            return snapshot(0,0)==0x100 && snapshot(0,inner)==0x100 &&
                marker[0]==0xa5 && marker[^1]==0xa5 &&
                marker.AsSpan(1,32).IndexOfAnyExcept((byte)0)<0 &&
                start(0,0,0)==0x100 && module.VerifyNoSessionGuard() &&
                module.VerifyNoSessionGuardV2() && module.VerifyNoSessionGuardV3();
        }
        finally{pin.Free();}
    }
#endif

    private static A3PinnedNativeBundle? OpenPinned(string trustedRoot,bool a2Only,bool sustain=false,bool output=false,bool geometry=false,bool deferred=false,bool a3GraphicsProbe=false,bool a3InputWakeCandidate=false,bool a3Gpu=false)
    {
        var bundle=new A3PinnedNativeBundle(a2Only,sustain,output,geometry,deferred);
        try
        {
            if(!Environment.Is64BitProcess || !OperatingSystem.IsWindows() ||
                !Path.IsPathFullyQualified(trustedRoot)) return Reject();
            string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot));
            string volume=Path.GetPathRoot(root)!;
            if(volume.Length!=3 || new DriveInfo(volume).DriveType!=DriveType.Fixed) return Reject();
            var payload=SoulLinkRdpModule.ReadVerifiedPayload(root);
            if(payload==null && SoulLinkRdpModule.IsExtractedPackage(root))return Reject();
            // Hold the exact canonical chain without deletion sharing until the package/handle
            // is retired. Do not let a same-name folder change between hashing and LoadLibraryEx.
            var directories=new Stack<string>();
            for(string? dir=root;dir!=null;dir=Path.GetDirectoryName(dir)) directories.Push(dir);
            foreach(string dir in directories)
            {
                var h=CreateFileW(dir,0x80,3,0,3,0x02200000,0);
                if(h.IsInvalid || !GetFileInformationByHandle(h,out var info) ||
                    (info.Attributes&0x410)!=0x10 || !VerifyFinalPath(h,dir))
                { h.Dispose(); return Reject(); }
                bundle._directories.Add(h);
            }

            // Validate and lock the whole signed payload before loading any library.
            // Inter-module imports resolve from the verified libraries preloaded below.
            if(payload!=null)
                foreach(var (name,hash) in payload.Files)
                    if(!HoldVerifiedFile(name,hash))return Reject();

            foreach(var (packageName,priorHash) in Pins)
            {
                string name=packageName;
                string hash=priorHash;
                if(packageName=="soullink_official_login.dll")
                {
#if NATIVE_A3_RETAINED_GPU
                    if(a3Gpu)
                    {
                        name=A3GpuDll;
                        hash=A3GpuHash;
                    }
                    else
#endif
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
                    if(a3GraphicsProbe)
                    {
                        name=A3TabGraphicsDll;
                        hash=A3TabGraphicsHash;
                    }
                    else
#endif
#if NATIVE_A3_INPUT_WAKE_CANDIDATE
                    if(a3InputWakeCandidate)
                    {
                        name=A3InputWakeDll;
                        hash=A3InputWakeHash;
                    }
                    else
#endif
                    {
                        hash=deferred?DeferredPackageHash:geometry?ReviewedGeometryDllHash:output?ReviewedOutputDllHash:
                            sustain?ReviewedSustainDllHash:a2Only?ReviewedA2DllHash:priorHash;
                    }
                }
                string file=Path.Combine(root,name);
                if(payload==null ? !HoldVerifiedFile(name,hash) : payload.HashOf(name)==null)
                    return Reject();
                nint lib=0;
                try
                {
                    nint already=GetModuleHandleW(name);
                    if(already!=0 && !IsModulePath(already,file)) return Reject();
                    lib=LoadLibraryExW(file,0,payload!=null?LoadSystem32:LoadDllDirectoryAndSystem32);
                    if(lib==0 || !IsModulePath(lib,file)) return Reject();
                    bundle._loaded.Add(lib);
                    lib=0;
                }
                finally { if(lib!=0) NativeLibrary.Free(lib); }
            }
            if(bundle.Call("sl_native_login_abi_v1")!=Abi ||
                bundle.Call("sl_native_login_input_size_v1")!=128 ||
                bundle.Call("sl_native_active_first_frame_reply_size_v1")!=32 ||
                Marshal.SizeOf<StartRequest>()!=128 || Marshal.SizeOf<StartReply>()!=16 ||
                (a2Only
                    ? !(bundle.Has(A2SnapshotExport) && bundle.Has(A2StartExport))
                    : !(bundle.Has("sl_native_login_a3_os_binding_v1") && bundle.Has("sl_native_a3_os_binding_ready_v1"))) ||
                !bundle.Has("sl_native_login_session_release_v1") ||
                !bundle.Has("sl_native_active_first_frame_v1") ||
                !A3FirstFrameCarrier.VerifyOptionalV2Abi(bundle.Module) ||
                !A3FirstFrameCarrier.VerifyOptionalV3Abi(bundle.Module) ||
                (sustain && (!bundle.Has(A2SnapshotExport) || !bundle.Has(A2StartExport) ||
                    !bundle.Has("sl_native_a3_os_binding_ready_v1") || !bundle.Has("sl_native_login_a3_os_binding_v1") ||
                    !bundle.Has(SustainSize) || !bundle.Has(SustainPoll) || bundle.Call(SustainSize)!=128 ||
                    Marshal.SizeOf<DevSustainReply>()!=128)) ||
                (output && (!bundle.Has(OutputSize) || !bundle.Has(OutputPoll) ||
                    bundle.Call(OutputSize)!=DevNativeOutputControl.ReplySize ||
                    Marshal.SizeOf<DevNativeOutputReply>()!=DevNativeOutputControl.ReplySize)) ||
                (geometry && (!bundle.Has(A2GeometryStartExport) || !bundle.Has(A3GeometryStartExport))) ||
                (a3InputWakeCandidate && !bundle.HasInputWakeAbi()))return Reject();
            return bundle;

            bool HoldVerifiedFile(string name,string expected)
            {
                string file=Path.Combine(root,name);
                if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)return false;
                var held=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                try
                {
                    if(!VerifyFilePath(held,file))return false;
                    string actual=Convert.ToHexString(SHA256.HashData(held));
                    if(actual!=expected)return false;
                    bundle._fileProofs.Add(held);
                    held=null!;
                    return true;
                }
                finally {held?.Dispose();}
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException
            or BadImageFormatException or DllNotFoundException or EntryPointNotFoundException)
        { return Reject(); }

        A3PinnedNativeBundle? Reject() {bundle.Dispose(); return null;}
    }

    internal bool IsLocalBindingReady() => Call("sl_native_a3_os_binding_ready_v1")==0;
    internal bool VerifyNoSessionGuard() => A3FirstFrameCarrier.VerifyInvalidHandleCannotRead(Module);
    internal bool VerifyNoSessionGuardV2() => A3FirstFrameCarrier.VerifyInvalidHandleCannotReadV2(Module);
    internal bool VerifyNoSessionGuardV3() => A3FirstFrameCarrier.VerifyInvalidHandleCannotReadV3(Module);

    private bool Has(string name)=>NativeLibrary.TryGetExport(Module,name,out _);
    private uint Call(string name)=>Get<Word>(name)();
    private T Get<T>(string name) where T:Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module,name));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBytes { public IntPtr Pointer; public UIntPtr Length; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartRequest
    {
        public uint Size,AbiVersion;
        public ulong OwnedSocket;
        public NativeBytes Endpoint,CertificateDns,TargetName,TargetDomain,SuppliedName,SuppliedDomain,SuppliedSecret;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartReply { public uint Status; public ushort Width,Height; public nint Session; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint Word();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint Start(ref StartRequest request,out StartReply reply);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Release(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint SnapshotA2(ref StartRequest projection,nint outputProof32);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint StartA2(ref StartRequest request,nint expectedProof32,out StartReply reply);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint StartA2Geometry(ref StartRequest request,nint expectedProof32,
        ushort requestedWidth,ushort requestedHeight,out StartReply reply);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint StartA3Geometry(ref StartRequest request,
        ushort requestedWidth,ushort requestedHeight,out StartReply reply);

    private bool AcceptRequestedGeometry(DevRdpRasterSize? size)=>_configuredGeometry
        ? size?.EligibleForRequest==true : size==null;

    private static bool ReportGeometry(DevRdpRasterSize? request,uint status,in StartReply reply,Action<DevGeometryStatus>? report)
    {
        if(request is not {} expected)return true;
        var result=DevNativeGeometryOutcome.Map(expected,status,reply.Status,reply.Width,reply.Height,reply.Session!=0);
        try{report?.Invoke(result);} catch(Exception){return false;}
        return result.State==DevGeometryState.ExactNegotiated;
    }

    private sealed class A2Module(A3PinnedNativeBundle loaded) : IA2VerifiedNativeModule
    {
        public A2ListenerBindingProof? ReadCurrentWindowsBinding(SoulLinkNativeTarget selected)=>loaded.SnapshotA2Binding(selected);
        public (nint Session,int Width,int Height) ActivateA2(SoulLinkNativeHostLease host,
            IA3AuthorizedSocketLease approved,A2ListenerBindingProof expected,ReadOnlyMemory<char> saved,CancellationToken ct)=>
            loaded.StartBoundA2(host,approved,expected,saved,ct);
        public A3FirstFrameCarrier ReadBorrowed(nint session,int width,int height,CancellationToken ct)=>
            loaded.ReadBorrowed(session,width,height,ct);
        public void ReleaseOwned(nint session)=>loaded.ReleaseOwned(session);
        public void Dispose()=>loaded.Dispose();
    }

    private static byte[] A2Endpoint(SoulLinkNativeTarget target)=>
        Encoding.ASCII.GetBytes(target.Host+":"+target.Port.ToString(CultureInfo.InvariantCulture));

    internal A2ListenerBindingProof? SnapshotA2Binding(SoulLinkNativeTarget selected)
    {
        if(!_a2Only || !BoundDevA2.Exact(selected)) return null;
        var start=Get<SnapshotA2>(A2SnapshotExport);
        var pins=new List<GCHandle>();
        try
        {
            nint Pin(byte[] bytes)
            {
                var pinned=GCHandle.Alloc(bytes,GCHandleType.Pinned);
                pins.Add(pinned);
                return pinned.AddrOfPinnedObject();
            }
            NativeBytes Project(byte[] bytes)=>new(){Pointer=Pin(bytes),Length=(nuint)bytes.Length};
            byte[] proof=new byte[32];
            var projection=new StartRequest
            {
                Size=128,AbiVersion=Abi,OwnedSocket=ulong.MaxValue,
                Endpoint=Project(A2Endpoint(selected)),TargetName=Project("A2"u8.ToArray()),
                TargetDomain=Project(Encoding.UTF8.GetBytes(Environment.MachineName))
            };
            // This projection has no password, supplied name, dial or fallback.
            return start(ref projection,Pin(proof))==0 ? A2ListenerBindingProof.FromVerifiedModule(proof) : null;
        }
        finally {foreach(var pin in pins) pin.Free();}
    }

    internal (nint Session,int Width,int Height) StartBoundA2(SoulLinkNativeHostLease host,
        IA3AuthorizedSocketLease socket,A2ListenerBindingProof expected,ReadOnlyMemory<char> saved,CancellationToken ct,
        DevRdpRasterSize? geometry=null,Action<DevGeometryStatus>? report=null)
    {
        if(!_a2Only || !AcceptRequestedGeometry(geometry) || !BoundDevA2.Exact(host.Target) || saved.Length is <=0 or >256 ||
            !host.IsCurrent() || ct.IsCancellationRequested) return default;
        if(!expected.Matches(SnapshotA2Binding(host.Target))) return default;
        byte[] secret=new byte[1024], proof=new byte[32];
        expected.CopyDigest(proof);
        var pins=new List<GCHandle>();
        try
        {
            int bytes=new UTF8Encoding(false,true).GetBytes(saved.Span,secret);
            if(bytes<=0) return default;
            nint Pin(byte[] value)
            {
                var pinned=GCHandle.Alloc(value,GCHandleType.Pinned);pins.Add(pinned);
                return pinned.AddrOfPinnedObject();
            }
            NativeBytes Project(byte[] data,int? count=null)=>new()
                {Pointer=Pin(data),Length=(nuint)(count??data.Length)};
            var name=Project("A2"u8.ToArray());
            var domain=Project(Encoding.UTF8.GetBytes(Environment.MachineName));
            var request=new StartRequest
            {
                Size=128,AbiVersion=Abi,Endpoint=Project(A2Endpoint(host.Target)),
                TargetName=name,TargetDomain=domain,SuppliedName=name,SuppliedDomain=domain,SuppliedSecret=Project(secret,bytes)
            };
            var start=_configuredGeometry?null:Get<StartA2>(A2StartExport);
            var startGeometry=_configuredGeometry?Get<StartA2Geometry>(A2GeometryStartExport):null;
            var release=Get<Release>("sl_native_login_session_release_v1");
            nint proofAddress=Pin(proof);
            if(ct.IsCancellationRequested || !host.IsCurrent() ||
                !socket.TryTransferApprovedSocket(host,ct,out ulong owned) || owned is 0 or ulong.MaxValue) return default;
            request.OwnedSocket=owned;
            host.Trace?.Mark(A3DevMarker.NativeStartEntered);
            StartReply reply;
            uint status=geometry is {} expectedSize
                ?startGeometry!(ref request,proofAddress,expectedSize.Width,expectedSize.Height,out reply)
                :start!(ref request,proofAddress,out reply);
            bool sizeMatches=ReportGeometry(geometry,status,reply,report);
            host.Trace?.NativeWord(status);
            if(status!=0x200 || reply.Status!=status || reply.Session==0 || !sizeMatches || ct.IsCancellationRequested || !host.IsCurrent())
            {
                host.Trace?.Mark(status==0x100?A3DevMarker.NativeInvalidArguments:A3DevMarker.NativeRejected);
                if(reply.Session!=0) release(reply.Session);
                return default;
            }
            host.Trace?.Mark(A3DevMarker.TlsAcceptedByActivation);
            host.Trace?.Mark(A3DevMarker.RdpActivated);
            return (reply.Session,reply.Width,reply.Height);
        }
        finally
        {
            foreach(var pin in pins) pin.Free();
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(proof);
        }
    }

    // Only used after exact scope revalidation and first-party ownership transfer. Before this,
    // any rejection retains the socket in the lease. Once transferred this native ABI consumes it.
    internal (nint Session, int Width, int Height) Activate(SoulLinkNativeHostLease approved,
        IA3AuthorizedSocketLease socket,ReadOnlyMemory<char> saved,CancellationToken ct,
        DevRdpRasterSize? geometry=null,Action<DevGeometryStatus>? report=null)
    {
        if(_a2Only || !AcceptRequestedGeometry(geometry) || saved.Length is <=0 or >256 || !approved.IsCurrent() || ct.IsCancellationRequested) return default;
        byte[] secret = new byte[1024];
        var pins = new List<GCHandle>();
        try
        {
            int bytes=new UTF8Encoding(false,true).GetBytes(saved.Span,secret);
            if(bytes<=0) return default;
            byte[] name="A3"u8.ToArray(), machine=Encoding.UTF8.GetBytes(Environment.MachineName),
                endpoint=Encoding.ASCII.GetBytes(Endpoint);
            NativeBytes Pin(byte[] data,int count)
            {
                var pinned=GCHandle.Alloc(data,GCHandleType.Pinned);
                pins.Add(pinned);
                return new(){ Pointer=pinned.AddrOfPinnedObject(),Length=(UIntPtr)count };
            }
            var u=Pin(name,name.Length); var domain=Pin(machine,machine.Length);
            var request=new StartRequest
            {
                Size=128,AbiVersion=Abi,Endpoint=Pin(endpoint,endpoint.Length),
                TargetName=u,TargetDomain=domain,SuppliedName=u,SuppliedDomain=domain,SuppliedSecret=Pin(secret,bytes)
            };
            var start=_configuredGeometry?null:Get<Start>("sl_native_login_a3_os_binding_v1");
            var startGeometry=_configuredGeometry?Get<StartA3Geometry>(A3GeometryStartExport):null;
            var release=Get<Release>("sl_native_login_session_release_v1");
            if(!approved.IsCurrent() || ct.IsCancellationRequested ||
                !socket.TryTransferApprovedSocket(approved,ct,out ulong owned) || owned is 0 or ulong.MaxValue) return default;
            request.OwnedSocket=owned;
            approved.Trace?.Mark(A3DevMarker.NativeStartEntered);
            StartReply reply;
            uint status=geometry is {} expectedSize
                ?startGeometry!(ref request,expectedSize.Width,expectedSize.Height,out reply)
                :start!(ref request,out reply);
            bool sizeMatches=ReportGeometry(geometry,status,reply,report);
            approved.Trace?.NativeWord(status);
            if(status!=0x200 || reply.Status!=status || reply.Session==0 || !sizeMatches || ct.IsCancellationRequested ||
                !approved.IsCurrent())
            {
                approved.Trace?.Mark(status==0x100 ? A3DevMarker.NativeInvalidArguments : A3DevMarker.NativeRejected);
                if(reply.Session!=0) release(reply.Session);
                return default;
            }
            approved.Trace?.Mark(A3DevMarker.TlsAcceptedByActivation);
            approved.Trace?.Mark(A3DevMarker.RdpActivated);
            return (reply.Session,reply.Width,reply.Height);
        }
        finally { foreach(var pin in pins) pin.Free(); CryptographicOperations.ZeroMemory(secret); }
    }

    internal A3FirstFrameCarrier ReadBorrowed(nint handle,int width,int height,CancellationToken ct)=>
        !_sustain ? A3FirstFrameCarrier.ReadPinnedBorrowedSession(Module,handle,width,height,ct) :
            throw new InvalidOperationException("Sustained lease cannot use legacy first-frame ABI");
    internal void ReleaseOwned(nint handle) { if(handle!=0) Get<Release>("sl_native_login_session_release_v1")(handle); }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DisconnectSession(nint session);

    // Called only on the connection owner's thread, before disposal of the
    // borrowed session and its pinned library. Older modules have release only.
    internal Action BindDisconnect(nint session, Guid attempt)
    {
        const string export="sl_native_session_disconnect_v1";
        var disconnect=Has(export)?Get<DisconnectSession>(export):null;
        return () =>
        {
            long start=Environment.TickCount64;
            var result=disconnect?.Invoke(session) switch
            {
                0=>"sent", 1=>"write-failed", 2=>"timeout", null=>"legacy", _=>"invalid"
            };
            // The worker exits immediately after this callback. Do not leave the
            // last status in the asynchronous log queue.
            ApplicationLog.WriteCritical("rdp-native-startup",
                $"worker attempt={attempt:N} stage=disconnect reason=client-stop mcs={result} elapsed_ms={Environment.TickCount64-start}");
        };
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PollSustained(nint session,nint reply,nint frame,nuint bytes,ulong after,uint wait);

    // Load-and-call test only; null input has no profile, live socket, or authentication side effects.
    internal bool VerifySustainAbiWithoutSocket()
    {
        if(!_sustain) return false;
        byte[] guard=new byte[144];
        Array.Fill(guard,(byte)0xa5);
        var pin=GCHandle.Alloc(guard,GCHandleType.Pinned);
        try
        {
            nint inner=pin.AddrOfPinnedObject()+8;
            uint rc=Get<PollSustained>(SustainPoll)(0,inner,0,0,0,DevSustainSession.PollWaitMs);
            return rc==0x100 && BinaryPrimitives.ReadUInt32LittleEndian(guard.AsSpan(8))==rc &&
                guard.AsSpan(0,8).IndexOfAnyExcept((byte)0xa5)<0 &&
                guard.AsSpan(12,124).IndexOfAnyExcept((byte)0)<0 &&
                guard.AsSpan(136,8).IndexOfAnyExcept((byte)0xa5)<0;
        }
        finally{pin.Free();}
    }

    internal IDevSustainOwnedNative HoldSustained(nint exclusivelyOwned, bool readOnlyGfx=false)
    {
        if(!_sustain || exclusivelyOwned==0) throw new InvalidOperationException("Missing exact sustained owner");
        if(_outputControl)return new OutputOwned(this,exclusivelyOwned,Get<PollNativeOutput>(OutputPoll),
            readOnlyGfx?null:TryLoadManualWriter(),readOnlyGfx?null:TryLoadWindowsSessionHint(),
            readOnlyGfx?null:TryCreateInputWake());
        return new SustainOwned(this,exclusivelyOwned,Get<PollSustained>(SustainPoll));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PollNativeOutput(nint session,out DevNativeOutputReply reply,nint frame,nuint bytes,ulong after,uint wait,uint intent);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ProbeNativeOutput(nint session,nint reply,nint frame,nuint bytes,ulong after,uint wait,uint intent);

    internal bool VerifyOutputAbiWithoutSocket()
    {
        if(!_outputControl)return false;
        byte[] guard=new byte[DevNativeOutputControl.ReplySize+16];
        var pin=GCHandle.Alloc(guard,GCHandleType.Pinned);
        try
        {
            nint inner=pin.AddrOfPinnedObject()+8;
            var call=Get<ProbeNativeOutput>(OutputPoll);
            for(uint intent=0;intent<2;intent++)
            {
                Array.Fill(guard,(byte)0xa5);
                uint rc=call(0,inner,0,0,0,DevSustainSession.PollWaitMs,intent);
                if(rc!=0x100 || BinaryPrimitives.ReadUInt32LittleEndian(guard.AsSpan(8))!=rc ||
                    guard.AsSpan(0,8).IndexOfAnyExcept((byte)0xa5)>=0 ||
                    guard.AsSpan(12,DevNativeOutputControl.ReplySize-4).IndexOfAnyExcept((byte)0)>=0 ||
                    guard.AsSpan(8+DevNativeOutputControl.ReplySize,8).IndexOfAnyExcept((byte)0xa5)>=0)return false;
            }
            return true;
        }
        finally{pin.Free();}
    }

#if NATIVE_RDP_CONNECTION_WORKER
    // The worker owns the write view until its reply. The host copies to an
    // independent lease before sending another poll on the same channel.
    internal static DevNativeOutputReply PollWorkerOutput(IDevSustainOutputNative owned,
        NativeRdpWorkerRaster raster, NativeRdpBitmapPoll poll) =>
        owned is OutputOwned session
            ? session.PollBuffer(poll.Copy != 0 ? raster.WriteSlot(checked((int)poll.Copy-1)) : 0,
                poll.Copy != 0 ? (nuint)raster.Capacity : 0, poll.After, poll.Wait, poll.Intent)
            : throw new InvalidOperationException("Missing native output owner");
#endif

    private sealed class OutputOwned(A3PinnedNativeBundle bundle,nint owner,PollNativeOutput native,
        NativeManualWriter? manual,NativeWindowsSessionReader? windows,NativeInputWake? wake)
        : IDevSustainOutputNative,IDevSustainManualWriter,IExactWindowsSessionHint,IDevInputWakeHint
    {
        private nint _owner=owner;
        public Action? WakeOnInput=>wake==null?null:wake.Signal;
        public bool HasManualWriter=>_owner!=0 && manual!=null;
        public uint WriteInput(in NativeManualRequest input)=>HasManualWriter?manual!(_owner,in input):0x400;
        public SameStreamSessionHint? ReadWindowsSessionHint()=>
            windows!=null && _owner!=0 ? ReadVerifiedWindowsHint(windows,_owner):null;
        public DevSustainReply Poll(byte[]? output,ulong afterSequence,uint waitMs)=>
            throw new InvalidOperationException("Negotiated output owner cannot fall back to the legacy read entry");

        public DevNativeOutputReply PollOutput(byte[]? output,ulong afterSequence,uint waitMs,uint intent)
        {
            if(_owner==0)return new(){Sustain=new(){Stop=6}};
            GCHandle pin=default;
            try
            {
                if(output!=null)pin=GCHandle.Alloc(output,GCHandleType.Pinned);
                nint frame=pin.IsAllocated?pin.AddrOfPinnedObject():0;
                nuint size=(nuint)(output?.Length??0);
                return PollBuffer(frame,size,afterSequence,waitMs,intent);
            }
            finally{if(pin.IsAllocated)pin.Free();}
        }

        internal DevNativeOutputReply PollBuffer(nint frame,nuint size,ulong afterSequence,uint waitMs,uint intent)
        {
            if(_owner==0)return new(){Sustain=new(){Stop=6}};
            DevNativeOutputReply read;
            uint result=wake==null
                ?native(_owner,out read,frame,size,afterSequence,waitMs,intent)
                :wake.Poll(_owner,out read,frame,size,afterSequence,waitMs,intent);
            return read.Sustain.Stop==result?read:new(){Sustain=new(){Stop=0x104}};
        }

        public void Dispose()
        {
            nint release=Interlocked.Exchange(ref _owner,0);
            if(release==0)return;
            try{wake?.Dispose();}
            finally
            {
                try{bundle.ReleaseOwned(release);}
                finally{bundle.Dispose();}
            }
        }
    }

    private sealed class SustainOwned(A3PinnedNativeBundle bundle,nint owner,PollSustained poll) : IDevSustainOwnedNative
    {
        private nint _owner=owner;
        public DevSustainReply Poll(byte[]? output,ulong afterSequence,uint waitMs)
        {
            if(_owner==0) return new(){Stop=6};
            nint reply=Marshal.AllocHGlobal(128);
            GCHandle pin=default;
            try
            {
                if(output!=null) pin=GCHandle.Alloc(output,GCHandleType.Pinned);
                uint result=poll(_owner,reply,pin.IsAllocated?pin.AddrOfPinnedObject():0,
                    (nuint)(output?.Length??0),afterSequence,waitMs);
                var typed=Marshal.PtrToStructure<DevSustainReply>(reply);
                return typed.Stop==result?typed:new(){Stop=0x104};
            }
            finally
            {
                if(pin.IsAllocated) pin.Free();
                Marshal.FreeHGlobal(reply);
            }
        }

        public void Dispose()
        {
            nint release=Interlocked.Exchange(ref _owner,0);
            if(release==0) return;
            try{bundle.ReleaseOwned(release);}
            finally{bundle.Dispose();}
        }
    }

    private static bool VerifyFilePath(FileStream file,string expected) =>
        GetFileInformationByHandle(file.SafeFileHandle,out var info) && (info.Attributes&0x410)==0 &&
        info.Links==1 && VerifyFinalPath(file.SafeFileHandle,expected);

    private static bool VerifyFinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle handle,string expected)
    {
        StringBuilder path=new(32768);
        uint n=GetFinalPathNameByHandleW(handle,path,(uint)path.Capacity,0);
        return n>0 && n<path.Capacity &&
            path.ToString().Equals(@"\\?\"+Path.TrimEndingDirectorySeparator(expected),StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsModulePath(nint mod,string expected)
    {
        StringBuilder path=new(32768);
        uint n=GetModuleFileNameW(mod,path,(uint)path.Capacity);
        return n>0 && n<path.Capacity && path.ToString().Equals(expected,StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        foreach(var mod in Enumerable.Reverse(_loaded))NativeLibrary.Free(mod);
        _loaded.Clear();
        foreach(var proof in Enumerable.Reverse(_fileProofs))proof.Dispose();
        _fileProofs.Clear();
        foreach(var directory in Enumerable.Reverse(_directories)) directory.Dispose();
        _directories.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        internal uint Attributes,CreationLo,CreationHi,AccessLo,AccessHi,WriteLo,WriteHi,
            Volume,SizeHi,SizeLo,Links,IndexHi,IndexLo;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string file,uint access,
        uint share,nint security,uint creation,uint flags,nint template);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,out FileInfoByHandle file);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern nint LoadLibraryExW(string file,nint reserved,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetModuleFileNameW(nint module,StringBuilder path,uint length);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle h,
        StringBuilder path,uint length,uint flags);
}
