using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal interface IDevSustainManualWriter
{
    bool HasManualWriter {get;}
    uint WriteInput(in NativeManualRequest input);
}

internal sealed partial class A3PinnedNativeBundle
{
    private const string ManualInputSize="sl_native_local_manual_input_request_size_v1";
    private const string ManualInputExport="sl_native_local_manual_input_v1";

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint NativeManualWriter(nint nativeOwner,in NativeManualRequest request);

    private NativeManualWriter? TryLoadManualWriter()
    {
        if(!_deferred || !_outputControl || Marshal.SizeOf<NativeManualRequest>()!=NativeManualRequest.Bytes ||
            !Has(ManualInputSize) || !Has(ManualInputExport) || Call(ManualInputSize)!=NativeManualRequest.Bytes)return null;
        var send=Get<NativeManualWriter>(ManualInputExport);
        var blank=new NativeManualRequest{Size=NativeManualRequest.Bytes};
        return send(0,in blank)==0x100?send:null; // explicit invalid-handle guard: no socket or frame
    }

    internal bool VerifyManualInputAbiWithoutSocket()=>TryLoadManualWriter()!=null;
}