using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SoulLink.Services;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
var agentAssembly = typeof(MfFrameEncoder).Assembly;
// A slow test or a broken fallback must never read the interactive display.
NativeLibrary.SetDllImportResolver(agentAssembly, (name, _, _) =>
    name.Equals("user32.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("gdi32.dll", StringComparison.OrdinalIgnoreCase)
        ? throw new InvalidOperationException("Synthetic fixture cannot open the desktop")
        : IntPtr.Zero);
var captureType = agentAssembly.GetType("SoulLink.Relay.DxgiDdaCapture", throwOnError: true)!;
var recorderType = agentAssembly.GetType("SoulLink.Relay.SessionRecorder", throwOnError: true)!;
using var capture = (IDisposable)Activator.CreateInstance(captureType, InstanceMembers, null, [true], null)!;

void SetField(string name, object? value) => captureType.GetField(name, InstanceMembers)!.SetValue(capture, value);
object? Invoke(string method, params object?[] args) => captureType.GetMethod(method, InstanceMembers)!.Invoke(capture, args);
long Sequence() => (long)captureType.GetProperty("FrameSequence", InstanceMembers)!.GetValue(capture)!;
void SetRecorderField(string name, object? value) => recorderType.GetField(name, StaticMembers)!.SetValue(null, value);
object? GetRecorderField(string name) => recorderType.GetField(name, StaticMembers)!.GetValue(null);
object? InvokeRecorder(string method, params object?[] args) => recorderType.GetMethod(method, StaticMembers)!.Invoke(null, args);

(byte[]? Pixels, int Width, int Height) ReadLatest()
{
    var args = new object?[] { null, null };
    var pixels = (byte[]?)Invoke("ReadLatestBgra", args);
    return (pixels, (int)args[0]!, (int)args[1]!);
}

(ID3D11Device Device, ID3D11DeviceContext Context) OpenDevice()
{
    D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
        new[] { FeatureLevel.Level_11_0 }, out var device, out _, out var context).CheckError();
    SetField("_device", device);
    SetField("_context", context);
    return (device!, context!);
}

byte[] CopyFrame(ID3D11Device device, ID3D11DeviceContext context, int width, int height, byte marker, long accumulated)
{
    var pixels = Enumerable.Range(0, width * height * 4).Select(i => (byte)(marker + i)).ToArray();
    using var source = device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)width,
        Height = (uint)height,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default
    });
    context.UpdateSubresource(pixels, source, 0, (uint)(width * 4));
    Invoke("CopyToSharedTexture", source, width, height, accumulated);
    return pixels;
}

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

bool IsPrimaryOutput(OutputDescription output, IntPtr primaryMonitor, bool useDesktopOrigin) =>
    (bool)captureType.GetMethod("IsPrimaryOutput", StaticMembers)!.Invoke(null, [output, primaryMonitor, useDesktopOrigin])!;

static OutputDescription Output(IntPtr monitor, int left, int top, int right, int bottom, bool attached = true) =>
    new()
    {
        Monitor = monitor,
        DesktopCoordinates = new RawRect(left, top, right, bottom),
        AttachedToDesktop = attached
    };

IntPtr primaryMonitor = new(2);
var nvidiaSecondary = Output(new IntPtr(1), -1920, 0, 0, 1080);
var intelPrimary = Output(primaryMonitor, 0, 0, 1920, 1080);
var virtualPrimary = Output(IntPtr.Zero, 0, 0, 1920, 1080);
Check(!IsPrimaryOutput(nvidiaSecondary, primaryMonitor, useDesktopOrigin: false) &&
    IsPrimaryOutput(intelPrimary, primaryMonitor, useDesktopOrigin: false),
    "a primary display on an integrated GPU takes precedence over the first NVIDIA secondary output");
Check(!IsPrimaryOutput(virtualPrimary, primaryMonitor, useDesktopOrigin: false) &&
    IsPrimaryOutput(virtualPrimary, primaryMonitor, useDesktopOrigin: true),
    "an origin-matching virtual output is eligible after searching all adapters for the primary monitor handle");
Check(IsPrimaryOutput(Output(new IntPtr(3), 0, 0, 1440, 900), primaryMonitor, useDesktopOrigin: true) &&
    IsPrimaryOutput(virtualPrimary, IntPtr.Zero, useDesktopOrigin: true),
    "an attached virtual/RDP primary output works with a different or unavailable monitor handle");
Check(!IsPrimaryOutput(Output(primaryMonitor, 0, 0, 1920, 1080, attached: false), primaryMonitor, useDesktopOrigin: false) &&
    !IsPrimaryOutput(Output(IntPtr.Zero, 0, 0, 1920, 1080, attached: false), primaryMonitor, useDesktopOrigin: true),
    "outputs detached from this desktop are excluded in both passes");
Check(!IsPrimaryOutput(nvidiaSecondary, primaryMonitor, useDesktopOrigin: true) &&
    !IsPrimaryOutput(Output(new IntPtr(4), 0, 1080, 1920, 2160), primaryMonitor, useDesktopOrigin: true) &&
    !IsPrimaryOutput(Output(IntPtr.Zero, 0, 0, 0, 0), IntPtr.Zero, useDesktopOrigin: true),
    "offset secondary and empty output bounds do not qualify as the primary fallback");
Check(!IsPrimaryOutput(intelPrimary, primaryMonitor, useDesktopOrigin: true),
    "the fallback pass does not retry a primary output already selected by its monitor handle");

var (device, context) = OpenDevice();
var oldCpuFrame = new byte[16];
SetField("_lastBgra", oldCpuFrame);
SetField("_lastWidth", 2);
SetField("_lastHeight", 2);
Check(ReferenceEquals(ReadLatest().Pixels, oldCpuFrame), "CPU fallback starts with the cached CPU frame");

bool BlocksFallback() => (bool)captureType.GetProperty("BlocksCaptureFallback", InstanceMembers)!.GetValue(capture)!;
Check(!BlocksFallback(), "ordinary first-frame timeouts retain the normal fallback chain");
foreach (int code in new[] { unchecked((int)0x80070005), unchecked((int)0x887A002B), unchecked((int)0x887A0028) })
{
    Invoke("ObserveAcquisitionError", code);
    Invoke("ObserveProtection", new OutduplFrameInfo { LastMouseUpdateTime = 1 });
    Check(BlocksFallback() && ReadLatest() == (null, 0, 0), "access denial blocks fallback and stale pixels until a present");
    Invoke("ObserveProtection", new OutduplFrameInfo { LastPresentTime = 1 });
    Check(!BlocksFallback() && ReadLatest().Pixels == null, "a fresh unmasked present restores access without reviving old pixels");
}

var gpuFrame = CopyFrame(device, context, 2, 2, 24, 1);
Check(captureType.GetField("_lastBgra", InstanceMembers)!.GetValue(capture) == null && Sequence() == 1,
    "GPU capture invalidates the CPU cache without reading back eagerly");
var current = ReadLatest();
Check(current.Pixels?.SequenceEqual(gpuFrame) == true && current.Width == 2 && current.Height == 2,
    "CPU fallback reads the newer GPU pixels instead of replaying the old CPU frame");
Check(ReferenceEquals(ReadLatest().Pixels, current.Pixels) && Sequence() == 1,
    "an unchanged desktop reuses the readback and keeps the frame sequence");

var nextGpuFrame = CopyFrame(device, context, 2, 2, 52, 2);
SetField("_context", null);
Check(ReadLatest() == (null, 0, 0), "a failed readback cannot return the previous CPU pixels");
SetField("_context", context);
Check(ReadLatest().Pixels?.SequenceEqual(nextGpuFrame) == true && Sequence() == 3,
    "fallback recovers the current pixels when readback resumes");

var resizedFrame = CopyFrame(device, context, 4, 3, 100, 1);
var resized = ReadLatest();
Check(resized.Pixels?.SequenceEqual(resizedFrame) == true && resized.Width == 4 && resized.Height == 3 && Sequence() == 4,
    "resizing publishes pixels and dimensions from the same capture");

Invoke("ReleaseCaptureResources");
Check(ReadLatest() == (null, 0, 0) && Sequence() == 4, "device reset clears pixels and size while preserving frame order");
(device, context) = OpenDevice();
var restartedFrame = CopyFrame(device, context, 4, 3, 156, 1);
Check(ReadLatest().Pixels?.SequenceEqual(restartedFrame) == true && Sequence() == 5,
    "the replacement device supplies fresh pixels with a newer sequence");

Invoke("ReleaseCaptureResources");
SetField("_active", true); // Simulate successful duplication creation without a desktop present.
SetRecorderField("_capture", capture);
SetRecorderField("_captureMode", 0);
SetRecorderField("_captureProbeComplete", true);
SetRecorderField("_captureSwapGeneration", 3L);
SetRecorderField("_probeClock", Stopwatch.StartNew());
SetRecorderField("_probeSeeded", true); // Skip live GDI capture in the synthetic recovery test.
Check(InvokeRecorder("CaptureBgraWithProbe", null, null, false) == null
    && GetRecorderField("_captureProbeComplete") is false
    && GetRecorderField("_captureSwapGeneration") is 4L,
    "an empty replacement duplication reopens the first-frame probe and resets static-frame deduplication");
Check(InvokeRecorder("CaptureBgraWithProbe", null, null, false) == null
    && GetRecorderField("_captureSwapGeneration") is 4L,
    "waiting for the replacement desktop keeps one probe generation");

(device, context) = OpenDevice();
var desktopFrame = CopyFrame(device, context, 4, 3, 200, 1);
var firstCapture = ReadLatest();
Check(ReferenceEquals(InvokeRecorder("EvaluateDdaProbe", capture, firstCapture.Pixels, "", firstCapture.Width, firstCapture.Height),
        firstCapture.Pixels)
    && firstCapture.Pixels?.SequenceEqual(desktopFrame) == true
    && GetRecorderField("_captureProbeComplete") is true
    && GetRecorderField("_probeClock") == null,
    "the first desktop frame from the replacement device completes the probe");
SetRecorderField("_capture", null);

const int SampleWidth = 240, SampleHeight = 140;
var darkDesktop = new byte[SampleWidth * SampleHeight * 4];
var visibleDesktop = Enumerable.Repeat((byte)80, darkDesktop.Length).ToArray();
var pointerOnly = (byte[])darkDesktop.Clone();
int pointerPixel = (5 * SampleWidth + 5) * 4;
pointerOnly[pointerPixel] = pointerOnly[pointerPixel + 1] = pointerOnly[pointerPixel + 2] = 240;

object? InvokeCaptureClass(string method, params object?[] args) =>
    captureType.GetMethod(method, StaticMembers)!.Invoke(null, args);
int VisibleSamples(byte[] frame) =>
    (int)InvokeCaptureClass("CountVisibleSamples", frame, SampleWidth, SampleHeight)!;
bool IsBlack(byte[]? frame) =>
    (bool)InvokeCaptureClass("IsBlackFrame", frame, SampleWidth, SampleHeight)!;
bool CanUseBitBlt(byte[] frame, int width = SampleWidth, int height = SampleHeight) =>
    (bool)Invoke("IsUsableBitBltFrame", frame, width, height)!;
bool ObserveBlackFrameCheck(bool confirmed) =>
    (bool)Invoke("ObserveBlackFrameCheck", confirmed)!;
bool NeedsCpuFrame(long now) =>
    (bool)Invoke("NeedsCpuVideoFrame", now)!;

Check(IsBlack(darkDesktop) && IsBlack(pointerOnly) && !IsBlack(null) && !IsBlack(visibleDesktop),
    "black-frame classification ignores a lone cursor sample and rejects missing captures");
Check(VisibleSamples(darkDesktop) == 0 && VisibleSamples(pointerOnly) == 1 && VisibleSamples(visibleDesktop) >= 24,
    "an equally black BitBlt reference cannot confirm the contrast");
Check(!ObserveBlackFrameCheck(true) && !ObserveBlackFrameCheck(false) &&
    !ObserveBlackFrameCheck(true) && ObserveBlackFrameCheck(true),
    "only consecutive corroborating checks can enter or leave the fallback");

SetField("_lastWidth", SampleWidth);
SetField("_lastHeight", SampleHeight);
SetField("_desktopProtection", null);
Check(!CanUseBitBlt(visibleDesktop), "BitBlt is blocked when the protection state is unknown");
Invoke("ObserveProtection", new OutduplFrameInfo { AccumulatedFrames = 1 });
Check(CanUseBitBlt(visibleDesktop) && !CanUseBitBlt(visibleDesktop, width: SampleWidth + 1),
    "an unmasked desktop present allows a same-size BitBlt frame");
Invoke("ObserveProtection", new OutduplFrameInfo { ProtectedContentMaskedOut = true });
Invoke("ObserveAcquisitionError", unchecked((int)0x80004005));
Check(BlocksFallback() && ReadLatest().Pixels == null, "a transient device error cannot lift protection or reuse older pixels");
Check(!CanUseBitBlt(visibleDesktop), "a protected update immediately blocks BitBlt");
Invoke("ObserveProtection", new OutduplFrameInfo { LastMouseUpdateTime = 1 });
Check(!CanUseBitBlt(visibleDesktop), "pointer-only updates cannot clear a protected desktop");
Invoke("ObserveProtection", new OutduplFrameInfo { LastPresentTime = 2 });
Check(CanUseBitBlt(visibleDesktop), "a new unmasked desktop present clears protection");

SetField("_nextBlackFrameCheck", 1000L);
Check(!NeedsCpuFrame(999) && NeedsCpuFrame(1000), "ordinary zero-copy frames only take the CPU sample path when due");
SetField("_desktopProtection", true);
Check(!NeedsCpuFrame(1000), "known protected desktop content suppresses the extra CPU probe");
Check(Invoke("CanAdoptForVideo", darkDesktop, SampleWidth, SampleHeight) is true,
    "a masked black snapshot can rejoin through DDA without asking GDI for a contrast frame");

SetField("_usingBitBltFallback", true);
SetRecorderField("_captureSwapGeneration", 7L);
SetRecorderField("_captureFallbackReason", "DDA black frames");
Check(InvokeRecorder("CaptureDdaVideoBgra", capture, true, null, null) == null
    && captureType.GetProperty("UsingBitBltFallback", InstanceMembers)!.GetValue(capture) is false
    && GetRecorderField("_captureSwapGeneration") is 8L
    && GetRecorderField("_captureFallbackReason") is "",
    "the actual viewer capture path exits BitBlt when the DDA protection flag becomes active");
