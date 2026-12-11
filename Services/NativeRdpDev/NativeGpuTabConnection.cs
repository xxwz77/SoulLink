#if NATIVE_A3_RETAINED_GPU
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vortice.DXGI;

namespace SoulLink.Services;

internal readonly record struct NativeGpuAdapter(string Name,uint Low,int High,string HardwareId,bool Intel,bool HasOutput,
    bool SinglePciDevice=false)
{
    internal string NodeLabel=>$"{unchecked((uint)High):X8}-{Low:X8}";
    internal string SettingKey=>$"{HardwareId}:{NodeLabel}";
    internal string PreferenceKey=>SinglePciDevice?HardwareId:SettingKey;

    internal static NativeGpuAdapter? Resolve(A3TabGraphicsDiagnostic.GpuChoice choice)
        => Resolve(choice,Enumerate());

    internal static NativeGpuAdapter? Resolve(A3TabGraphicsDiagnostic.GpuChoice choice,IReadOnlyList<NativeGpuAdapter> available)
    {
        if(choice.SavedDevice==A3TabGraphicsDiagnostic.AutomaticDevice)
            return FindSingle(available.Where(adapter=>adapter.HasOutput)) ??
                FindSingle(available.Where(adapter=>!adapter.Intel)) ?? FindSingle(available.Where(adapter=>adapter.Intel));
        var found=available.Where(adapter=>adapter.Intel==choice.Intel).ToArray();
        if(choice.Exact is {} exact)
            return FindSingle(found.Where(adapter=>adapter.Low==exact.Low && adapter.High==exact.High));
        if(choice.SavedDevice is {} saved)
        {
            if(FindSingle(found.Where(adapter=>adapter.SettingKey==saved)) is {} live)return live;
            int end=saved.IndexOf(':');
            string hardware=end>=0?saved[..end]:saved;
            found=found.Where(adapter=>adapter.HardwareId==hardware).ToArray();
            if(found.Length>1 && found.All(adapter=>adapter.SinglePciDevice))
                return FindSingle(found.Where(adapter=>adapter.HasOutput)) ??
                    found.OrderBy(adapter=>adapter.High).ThenBy(adapter=>adapter.Low).First();
            if(found is [var sameHardware])return sameHardware;
            return null;
        }
        if(found is [var only])return only;
        if(FindSingle(found.Where(adapter=>adapter.HasOutput)) is {} display)return display;
        if(found.Length>1)
            ApplicationLog.Write("rdp-native-startup","gfx_gpu stage=adapter-ambiguous luids="+
                string.Join(',',found.Select(adapter=>$"{unchecked((uint)adapter.High):X8}-{adapter.Low:X8}")));
        return null;
    }

    private static NativeGpuAdapter? FindSingle(IEnumerable<NativeGpuAdapter> adapters)=>
        adapters.Take(2).ToArray() is [var single]?single:null;

    internal static IReadOnlyList<NativeGpuAdapter> Enumerate()
    {
        try{return ReadAdapters();}
        catch(Exception error)
        {
            ApplicationLog.Write("rdp-native-startup",$"gfx_gpu stage=adapters-unavailable error={error.GetType().Name}");
            return [];
        }
    }

    private static IReadOnlyList<NativeGpuAdapter> ReadAdapters()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var found = new List<NativeGpuAdapter>();
        for (uint index = 0; factory.EnumAdapters1(index, out var item).Success && item != null; ++index)
        {
            using (item)
            {
                var adapter = item.Description1;
                bool intel=adapter.VendorId==0x8086;
                bool matches=intel || adapter.VendorId == 0x10DE &&
                    adapter.Description.Contains("RTX", StringComparison.OrdinalIgnoreCase);
                if (!matches || adapter.Flags.HasFlag(AdapterFlags.Software)) continue;
                var luid = adapter.Luid;
                if(luid.LowPart==0 && luid.HighPart==0)continue;
                bool hasOutput=false;
                for(uint outputIndex=0;item.EnumOutputs(outputIndex,out var output).Success && output!=null;outputIndex++)
                {
                    using(output)
                        if(output.Description.AttachedToDesktop)hasOutput=true;
                    if(hasOutput)break;
                }
                string hardware=$"{adapter.VendorId:X4}-{adapter.DeviceId:X8}-{adapter.SubsystemId:X8}-{adapter.Revision:X8}";
                found.Add(new(adapter.Description.Trim(),unchecked((uint)luid.LowPart),luid.HighPart,hardware,intel,hasOutput));
            }
        }
        var duplicateIntel=found.Where(adapter=>adapter.Intel).GroupBy(adapter=>adapter.HardwareId)
            .Where(group=>group.Skip(1).Any()).Select(group=>group.Key).ToArray();
        if(duplicateIntel.Length==0)return found;

        string[] pci=PresentPciDevices();
        for(int i=0;i<found.Count;i++)
        {
            var adapter=found[i];
            if(!duplicateIntel.Contains(adapter.HardwareId,StringComparer.Ordinal))continue;
            var fields=adapter.HardwareId.Split('-');
            string prefix=$"PCI\\VEN_{fields[0]}&DEV_{fields[1][4..]}&SUBSYS_{fields[2]}&REV_{fields[3][6..]}\\";
            if(pci.Where(id=>id.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)).Take(2).Count()==1)
                found[i]=adapter with{SinglePciDevice=true};
        }
        return found;
    }

    private static string[] PresentPciDevices()
    {
        const uint presentOnEnumerator=0x100 | 0x1;
        if(CM_Get_Device_ID_List_SizeW(out uint length,"PCI",presentOnEnumerator)!=0 || length is 0 or > 1_048_576)
            return [];
        var ids=new char[length];
        return CM_Get_Device_ID_ListW("PCI",ids,length,presentOnEnumerator)==0
            ?new string(ids).Split('\0',StringSplitOptions.RemoveEmptyEntries):[];
    }

    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length,string filter,uint flags);

    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter,[Out] char[] ids,uint length,uint flags);
}

internal sealed class NativeGpuTabConnection : INativeRdpConnection
{
    private readonly TaskCompletionSource<NativeSavedLogin> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<NativeTabDisconnect> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _token;
    private readonly ContentControl _mount;
    private readonly Guid _attempt;
    private readonly Action _reportFault;
    private readonly NativeManualInputController _controls;
    private NativeGpuTabViewport? _viewport;
    private sealed record PaintedScope(NativeManualScope Scope);
    private PaintedScope? _manualScope;
    private NativeTabLogoffCommand.Owner? _windowsOwner;
    private NativePeerProof _binding;
    private DevRdpRasterSize? _size;
    private sealed record NativeAccess(NativePeerProof? Binding,DevRdpRasterSize? Size,uint Status,
        Func<A3PinnedNativeBundle.GpuReadout> ReadStatus,Func<ulong,bool,DevSustainReply> Poll,
        Func<uint,uint>? SetReduced,Func<uint>? Repaint,Func<ulong,uint,DevNativeOutputReply>? PollOutput,
        Func<SameStreamSessionHint?>? ReadWindows,IExactNativeManualInput? Manual);

    private NativeGpuTabConnection(ContentControl mount, Guid attempt, Action reportFault,CancellationToken token)
    {
        _mount = mount;
        _attempt = attempt;
        _reportFault=reportFault;
        _controls = new(attempt);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _token = _stop.Token;
    }

    public NativePeerProof Binding => _binding;
    public DevRdpRasterSize? NegotiatedSize => _size;
    public Task<NativeTabDisconnect> Disconnected => _finished.Task;
    internal static NativeSavedLogin Fallback => new(NativeLoginOutcome.GraphicsCandidateUnavailable);

    // Transfers ownership of the bundle, including on failure. Auth and subsequent
    // DXGI work are bound to the same physical worker until release and HWND retirement.
    internal static async Task<NativeSavedLogin> OpenAsync(ContentControl mount, Guid attempt, NativeTabApproval plan,
        DeferredPeerEvidence evidence, NativeDeferredCredentialGate gate, A3PinnedNativeBundle bundle, Socket socket,
        NativeGpuAdapter adapter,uint offer,Action reportFault,Func<bool> current,CancellationToken token)
    {
        var connection = new NativeGpuTabConnection(mount,attempt,reportFault,token);
        bool workerStarted = false;
        try
        {
            var setReduced = bundle.BindGpuReduction();
            var repaintFrozen = bundle.BindGpuFrozenRepaint();
            var pollOutput = bundle.BindGpuOutput();
            nint hwnd = await connection.MountAsync(plan.Requested,adapter.Name,setReduced!=null,repaintFrozen!=null,token)
                .ConfigureAwait(false);
            if (!current() || connection._token.IsCancellationRequested) return Fallback;
            nint native=0;
            connection.StartOwner(plan,adapter,offer,current,Open,Release);
            workerStarted = true;
            return await connection.FirstAsync().ConfigureAwait(false);

            NativeAccess Open()
            {
                var opened=bundle.StartApprovedGpu(plan.Target,plan.Requested,evidence,socket,gate,
                    adapter.Low,adapter.High,hwnd,offer,current,connection._token);
                native=opened.Session;
                var proof=native!=0?gate.ReadHeldPeerAsync(connection._token).GetAwaiter().GetResult():null;
                return new(proof,opened.Negotiated,opened.Status,()=>bundle.ReadGpuStatus(native),
                    (after,visible)=>bundle.PollGpu(native,after,visible),
                    setReduced==null?null:value=>setReduced(native,value),
                    repaintFrozen==null?null:()=>repaintFrozen(native),
                    pollOutput==null?null:(after,intent)=>pollOutput(native,after,intent),
                    bundle.BindGpuWindowsSession(native),bundle.BindGpuManual(native,attempt,plan.Requested));
            }
            void Release()
            {
                try{bundle.ReleaseOwned(native);}
                finally{bundle.Dispose();}
            }
        }
        catch (Exception error)
        {
            connection.Log($"stage=mount error={error.GetType().Name}");
            if (connection._token.IsCancellationRequested) return default;
            if (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                reportFault();
                return Fallback;
            }
            return default;
        }
        finally
        {
            if (!workerStarted)
            {
                bundle.Dispose();
                await connection.RetireViewport().ConfigureAwait(false);
                connection._stop.Dispose();
            }
        }
    }

    private async Task<nint> MountAsync(DevRdpRasterSize size,string adapter,bool reduced,bool repaint,CancellationToken token)
    {
        var viewport=await _mount.Dispatcher.InvokeAsync(() =>
        {
            var view=new NativeGpuTabViewport(size,adapter,RequestStop,reduced,repaint);
            _viewport=view;
            view.ReadRemoteMaskOwner=()=>_token.IsCancellationRequested?null:Volatile.Read(ref _windowsOwner);
            view.EnableManualInput(_controls,ReadPaintedScope);
            _mount.Content=view;
            _mount.Visibility=Visibility.Visible;
            return view;
        },DispatcherPriority.Normal,token).Task.ConfigureAwait(false);
        return await viewport.WindowReady.WaitAsync(TimeSpan.FromSeconds(5),token).ConfigureAwait(false);
    }

    private void StartOwner(NativeTabApproval plan,NativeGpuAdapter adapter,uint offer,Func<bool> current,
        Func<NativeAccess> open,Action release)
    {
        var thread=new Thread(()=>Run(plan,adapter,offer,current,open,release))
        {IsBackground=true,Name="SoulLink RDP GPU owner"};
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private async Task<NativeSavedLogin> FirstAsync()
    {
        var result=await _first.Task.ConfigureAwait(false);
        if(result.Session==null)await _finished.Task.ConfigureAwait(false);
        return result;
    }

#if NATIVE_RDP_CONNECTION_WORKER
    internal static async Task<(NativeGpuTabConnection Connection,nint Window)> PrepareWorkerAsync(ContentControl mount,
        Guid attempt,DevRdpRasterSize size,NativeGpuAdapter adapter,Action reportFault,CancellationToken token)
    {
        var connection=new NativeGpuTabConnection(mount,attempt,reportFault,token);
        try{return (connection,await connection.MountAsync(size,adapter.Name,true,true,token).ConfigureAwait(false));}
        catch
        {
            await connection.CancelWorkerPreparationAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Task<NativeSavedLogin> StartWorkerAsync(NativeRdpWorkerClient client,NativeRdpWorkerStarted started,
        NativePeerProof binding,NativeGpuAdapter adapter,uint offer,Func<bool> current)
    {
        var worker=new NativeRdpWorkerGpu(client,started);
        StartOwner(binding.Approval,adapter,offer,current,()=>new(binding,started.Raster,0,worker.ReadStatus,
            (after,visible)=>worker.Poll(after,visible?0u:1u).Sustain,
            worker.SupportsReduced?worker.SetReduced:null,worker.SupportsRepaint?worker.Repaint:null,
            worker.SupportsOutput?worker.Poll:null,worker.ReadWindows,worker),
            ()=>client.DisposeAsync().AsTask().GetAwaiter().GetResult());
        return FirstAsync();
    }

    internal async Task CancelWorkerPreparationAsync()
    {
        RequestStop();
        try{await RetireViewport().ConfigureAwait(false);}
        finally{_stop.Dispose();}
    }
#endif

    private void Run(NativeTabApproval plan,NativeGpuAdapter adapter,uint offer,Func<bool> current,
        Func<NativeAccess> open,Action release)
    {
        ulong sequence = 0, generation = 0;
        ulong afterResume = 0;
        long visibleStamp = 0, loggedManualStamp = 0;
        bool firstPicture = false;
        var firstBudget = new NativeGpuFirstPictureBudget();
        IExactNativeManualInput? manual = null;
        DevSustainReply? firstScope = null;
        var end = NativeTabDisconnect.Ended;
        var failure = new NativeSavedLogin(NativeLoginOutcome.Unknown);
        string stage = "login";
        try
        {
            Log($"stage=login adapter={adapter.Name} luid={unchecked((uint)adapter.High):X8}:{adapter.Low:X8} offer={offer}");
            var login=open();
            if (login.Binding==null)
            {
                var status = login.ReadStatus();
                RecordStatus(status, $"login-refused native=0x{login.Status:X}");
                if (login.Status == 0x30c)
                    failure = new(NativeLoginOutcome.SizeMismatch, Negotiated: login.Size);
                else if (NativeGpuPicturePolicy.ReadFailure(status.Abi, status.Offer, offer, status.Reason, status.Hresult) ==
                    NativeGpuFailureEvidence.CapabilityRejected) Unsupported();
                else ObserveConfirmedFault(status);
                return;
            }
            stage = "peer";
            if (login.Binding is not {} exact || exact.Approval != plan || !current() || login.Size != plan.Requested) return;
            _binding = exact;
            _size = login.Size;
            var readWindows = login.ReadWindows;
            var pollOutput = login.PollOutput;
            var setReduced = login.SetReduced;
            var repaintRetained = login.Repaint;
            long nextSessionCheck = 0;
            var outputAttempt = new EnduranceAttempt(plan.Target.Profile == "A2" ? EnduranceSlot.A2 : EnduranceSlot.A3, exact.TransportId);
            var outputControl = pollOutput != null ? new DevNativeOutputControl(outputAttempt, TimeProvider.System) : null;
            NativeTabLogoffCommand.Owner? idleOwner = null;
            NativeBgiRemoteIdle? remoteIdle = null;
            (long Intent,long Clip)? lastIntent = null;
            Func<bool>? currentIntent = null;
            DevNativeOutputState? reportedOutput = null;
            manual = login.Manual;
            if (manual is null)
            {
                Log("stage=manual-abi-unavailable");
                Unsupported();
                return;
            }
            stage = "first-poll";
            bool reduced = false;
            uint decodedUnits = 0;
            long nextMaskFrameSample = 0, nextHealthSample = 0;
            long completedRepaint = 0, nextRepaint = 0;
            while (!_token.IsCancellationRequested)
            {
                bool wantsReduced = _viewport?.GraphicsMode == DevGraphicsMode.Reduced;
                if (wantsReduced != reduced)
                {
                    uint result = setReduced?.Invoke(wantsReduced ? 1u : 0u) ?? 0x104u;
                    if (result != 0)
                    {
                        Log($"stage=mode-reduction-rejected native=0x{result:X}");
                        ObserveConfirmedFault(login.ReadStatus());
                        return;
                    }
                    reduced = wantsReduced;
                    _viewport?.ObserveReduced(reduced);
                    RecordStatus(login.ReadStatus(), reduced ? "mode-reduced-applied" : "mode-normal-cadence");
                }
                long stamp = _viewport?.PresentationStamp ?? 0;
                bool visible = stamp > 0 && (visibleStamp == 0 || visibleStamp == stamp);
                long now = Environment.TickCount64;
                long maskDeadline = _viewport?.RemoteMaskCaptureDeadline ?? 0;
                bool maskSample = maskDeadline > now && (visible || _viewport?.CanSampleRemoteMask(now) == true);
                bool requestFrame = visible || maskSample;
                if (!visible)
                {
                    PublishManual(null);
                    visibleStamp = 0;
                }
                else if (visibleStamp != stamp)
                {
                    visibleStamp = stamp;
                    afterResume = firstPicture ? Math.Max(sequence, login.ReadStatus().PresentSequence) : sequence;
                }
                if (!_controls.Pump(ReadInteractionScope, manual))
                {
                    Log("stage=manual-write-failed");
                    return;
                }
                DevNativeOutputReply? outputReply = null;
                if (pollOutput != null && outputControl != null && _viewport is { } viewport)
                {
                    var owner = Volatile.Read(ref _windowsOwner);
                    if (!ReferenceEquals(owner,idleOwner))
                    {
                        idleOwner=owner;
                        remoteIdle=owner==null ? null : new NativeBgiRemoteIdle(owner,outputAttempt);
                        lastIntent=null;
                        currentIntent=null;
                    }
                    var intent=!requestFrame && generation!=0 ? viewport.ReadRemotePauseIntent() : null;
                    if(intent!=lastIntent)
                    {
                        lastIntent=intent;
                        currentIntent=intent==null ? null : () => !_token.IsCancellationRequested &&
                            viewport.ReadRemotePauseIntent()==intent && ReferenceEquals(owner,Volatile.Read(ref _windowsOwner));
                    }
                    var wire = currentIntent?.Invoke()==true ? readWindows?.Invoke() : null;
                    var planOutput = new EndurancePresentation(requestFrame,0,RequestsRemotePause:wire!=null,
                        RemoteModeStillCurrent:currentIntent);
                    var idle=remoteIdle?.Observe(planOutput,wire,_token);
                    bool suppress=outputControl.ChooseIntent(wire!=null && currentIntent?.Invoke()==true,idle,generation!=0)
                        == DevNativeOutputControl.RequestSuppress;
                    outputReply=pollOutput(sequence,requestFrame?0u:suppress?2u:1u);
                }
                var poll = outputReply?.Sustain ?? login.Poll(sequence,requestFrame);
                if (_token.IsCancellationRequested) return;
                A3PinnedNativeBundle.GpuReadout? observedStatus = null;
                A3PinnedNativeBundle.GpuReadout ReadStatus() => observedStatus ??= login.ReadStatus();
                if (poll.Stop == 6)
                {
                    RecordStatus(ReadStatus(), "transport-disconnected stop=0x6");
                    end = NativeTabDisconnect.TransportLost;
                    return;
                }
                if (poll.Stop is not (1 or 2 or 3) || poll.FrameBytes != 0)
                {
                    RecordStatus(ReadStatus(), $"poll-ended stop=0x{poll.Stop:X}");
                    ObserveConfirmedFault(ReadStatus());
                    return;
                }
                if (firstScope is { } named && (!SameScope(named, poll) || poll.Notice != 1))
                {
                    Log("stage=graphics-scope-changed");
                    return;
                }
                if (firstScope == null && ValidNamedScope(poll)) firstScope = poll;
                bool drawablePoll = visible && _viewport?.PresentationStamp == stamp;
                _viewport?.ObservePicturePoll(drawablePoll ? stamp : 0, firstScope.HasValue);
                if (poll.PublishedSequence > sequence || now >= nextHealthSample)
                {
                    nextHealthSample = now + 1000;
                    if (ObserveConfirmedFault(ReadStatus())) return;
                }
                if (maskSample && Environment.TickCount64 >= nextMaskFrameSample)
                {
                    nextMaskFrameSample = Environment.TickCount64 + 1000;
                    RecordStatus(ReadStatus(), $"remote-mask-frame-window transport_pdus={poll.AcceptedPdus}");
                }
                if (!visible && _viewport?.ObserveFrozenPoll(stamp) == true && _viewport.GraphicsMode == DevGraphicsMode.Hidden)
                    RecordStatus(ReadStatus(), "mode-hidden-confirmed");
                if (outputReply is { } raw && outputControl != null)
                {
                    if (!outputControl.Observe(raw))
                    {
                        Log("stage=output-evidence-rejected");
                        return;
                    }
                    var output=outputControl.Read();
                    _viewport?.ObserveRemoteOutput(output);
                    if (reportedOutput!=output.State)
                    {
                        reportedOutput=output.State;
                        Log($"stage=remote-output state={output.State} capability={output.Capabilities} commands={output.Commands} avc_frames={output.BitmapUpdates}");
                    }
                }
                if (!_token.IsCancellationRequested && repaintRetained != null && _viewport is { } repaintView &&
                    repaintView.PresentationStamp == stamp)
                {
                    long repaint = repaintView.RetainedRepaintRequest;
                    if (repaint > completedRepaint && Environment.TickCount64 >= nextRepaint)
                    {
                        // A fresh remote present already redraws the current client area.
                        if (visible && poll.PublishedSequence > sequence) completedRepaint = repaint;
                        else
                        {
                            nextRepaint = Environment.TickCount64 + DevSustainSession.PollWaitMs;
                            uint result = repaintRetained();
                            if (result != 1) completedRepaint = repaint;
                            if (result > 2) Log($"stage=retained-repaint-failed native=0x{result:X}");
                        }
                    }
                }
                if (poll.PublishedSequence > sequence)
                {
                    var status = ReadStatus();
                    if (firstScope is not { } currentScope || !ValidPresentation(poll, status, offer, generation, currentScope))
                    {
                        RecordStatus(status, "presentation-rejected");
                        return;
                    }
                    sequence = poll.PublishedSequence;
                    _viewport?.ObserveCodecs(status.CodecMask);
                    bool newDecodedContent = status.Generation != generation || status.DecodedUnits > decodedUnits;
                    decodedUnits = status.DecodedUnits;
                    bool restored = false;
                    if (_viewport is { } shown && shown.PresentationStamp == stamp && shown.RemoteOutput?.MayBeSuppressing != true)
                    {
                        if (maskSample && newDecodedContent) shown.ObserveRemoteMaskFrame(maskDeadline);
                        if (visible && sequence > afterResume)
                        {
                            restored = shown.ObservePresentedPoll(stamp, sequence, status.Generation);
                            if (restored && firstPicture) RecordStatus(status, "mode-resume-present");
                        }
                    }
                    if (!firstPicture && restored && _viewport?.PresentationStamp == stamp)
                    {
                        if (_token.IsCancellationRequested || !current()) return;
                        firstPicture = true;
                        RecordStatus(status, "first-present");
                        _first.TrySetResult(new(NativeLoginOutcome.Authenticated, this));
                        stage = "presenting";
                    }
                    else if (generation != 0 && status.Generation != generation)
                    {
                        // ResetGraphics may rebuild the surface on the same authenticated stream.
                        // The native reader has released input tied to the retired surface.
                        _controls.Relock();
                        PublishManual(null);
                        loggedManualStamp = 0;
                        RecordStatus(status, "surface-recreated");
                    }
                    generation = status.Generation;
                }
                if (!firstPicture && firstBudget.Exceeded(Environment.TickCount64,
                    drawablePoll && _viewport?.PresentationStamp == stamp ? stamp : 0, firstScope.HasValue))
                {
                    var status = ReadStatus();
                    if (!ObserveConfirmedFault(status))
                    {
                        RecordStatus(status, "named-visible-first-present-timeout");
                        failure = new(NativeLoginOutcome.FirstPictureTimedOut);
                    }
                    return;
                }
                if (firstPicture && firstScope is { } authenticated && readWindows != null && Environment.TickCount64 >= nextSessionCheck)
                {
                    nextSessionCheck = Environment.TickCount64 + 500;
                    ObserveWindowsSession(exact, readWindows(), authenticated);
                }
                if (firstPicture && firstScope is { } authorized && visible && _viewport is { } inputView && inputView.PresentationStamp == stamp &&
                    inputView.ReadPictureHealth().PresentedStamp == stamp && sequence > afterResume &&
                    manual.ReadManualScope(stamp, sequence) is {Valid:true} input &&
                    input.GraphicsGeneration == generation && input.Transport == authorized.Transport &&
                    input.ShareEpoch == authorized.ShareEpoch && input.ShareId == authorized.Share)
                {
                    PublishManual(input);
                    if (loggedManualStamp != stamp)
                    {
                        loggedManualStamp = stamp;
                        Log($"stage=manual-proof generation={generation} seq={sequence} view_epoch={stamp}");
                    }
                }
                else PublishManual(null);
            }
            end = NativeTabDisconnect.Ended;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { end = NativeTabDisconnect.Ended; }
        catch (Exception error) when (stage is ("first-poll" or "presenting") &&
            error is (System.IO.IOException or SocketException or OperationCanceledException))
        {
            Log($"stage=transport-io phase={stage} error={error.GetType().Name}");
            end=NativeTabDisconnect.TransportLost;
        }
        catch (Exception error)
        {
            Log($"stage={stage} error={error.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _windowsOwner, null);
            // Release COM/DXGI and socket on the originating worker before giving
            // up the HWND or allowing the tab fence to admit a replacement.
            if (_viewport is {} view && !_mount.Dispatcher.HasShutdownStarted)
                _ = _mount.Dispatcher.InvokeAsync(view.HideForDrain, DispatcherPriority.Send);
            PublishManual(null);
            _viewport?.StopManualFromOwner();
            if (manual != null) _controls.Pump(static () => null, manual);
            try { release(); }
            catch (Exception error) { Log($"stage=native-release error={error.GetType().Name}"); }
            finally
            {
                _first.TrySetResult(failure);
                _ = RetireAfterDrain(end);
            }
        }

        void Unsupported()
        {
            if (_token.IsCancellationRequested) return;
            _reportFault();
            end = NativeTabDisconnect.GraphicsUnavailable;
            failure = Fallback;
        }

        bool ObserveConfirmedFault(A3PinnedNativeBundle.GpuReadout status)
        {
            if (_token.IsCancellationRequested) return false;
            var evidence = NativeGpuPicturePolicy.ReadFailure(status.Abi, status.Offer, offer, status.Reason, status.Hresult);
            if (evidence == NativeGpuFailureEvidence.None) return false;
            if (evidence == NativeGpuFailureEvidence.CapabilityRejected && !firstPicture)
            {
                RecordStatus(status, "capability-rejected");
                Unsupported();
                return true;
            }
            if (evidence == NativeGpuFailureEvidence.CapabilityRejected && unchecked((int)status.Hresult) >= 0) return false;
            RecordStatus(status, $"picture-pipeline-failed evidence={evidence} wire_codec={NativeGpuPicturePolicy.Codec(status.LastWireCodec)}");
            _viewport?.ObservePictureFault();
            end = NativeTabDisconnect.PicturePresentationFailed;
            failure = new(NativeLoginOutcome.PicturePresentationFailed);
            return true;
        }
    }

    private void ObserveWindowsSession(NativePeerProof exact, SameStreamSessionHint? observed, DevSustainReply scope)
    {
        if (observed is not { } hint || hint.TransportEpoch != scope.Transport ||
            hint.ShareEpoch != scope.ShareEpoch || hint.ShareId != scope.Share)
        {
            Volatile.Write(ref _windowsOwner, null);
            return;
        }
        if (Volatile.Read(ref _windowsOwner)?.Wire == hint) return;
        Volatile.Write(ref _windowsOwner, NativeTabLogoffCommand.Prepare(exact, hint, SessionService.CurrentSessionId,
            WtsSessionQuery.WTSGetActiveConsoleSessionId(), RdpSessionOperation.ResolveOwner,
            static id => RdpSessionOperation.Inspect(id, requireActualDisconnectedState: true)));
    }

    private NativeManualScope? ReadInteractionScope() => _viewport?.WorkerScope();

    private NativeManualScope? ReadPaintedScope() =>
        !_token.IsCancellationRequested && Volatile.Read(ref _manualScope) is {} present &&
        _viewport?.PresentationStamp == present.Scope.PresenterEpoch ? present.Scope : null;

    private void PublishManual(NativeManualScope? verified)
    {
        if (Volatile.Read(ref _manualScope)?.Scope != verified)
            Volatile.Write(ref _manualScope, verified.HasValue ? new(verified.Value) : null);
    }

    internal static bool ValidPresentation(DevSustainReply poll, A3PinnedNativeBundle.GpuReadout status, uint offer,
        ulong generation, DevSustainReply previous) =>
        ValidNamedScope(poll) &&
        status.Abi == 1 && status.Offer == offer && status.Reason == 0 && unchecked((int)status.Hresult) >= 0 && status.Presented != 0 &&
        status.PresentSequence == poll.PublishedSequence && status.PresentSequence != 0 &&
        status.Generation != 0 && status.CpuReadbacks == 0 && status.CodecMask != 0 &&
        (generation == 0 || status.Generation >= generation && SameScope(previous, poll));

    private static bool ValidNamedScope(DevSustainReply poll) =>
        poll.Notice == 1 && poll.Reserved == 0 && poll.Transport != 0 && poll.ShareEpoch != 0 && poll.Share != 0;

    private static bool SameScope(DevSustainReply first, DevSustainReply next) =>
        first.Transport == next.Transport && first.ShareEpoch == next.ShareEpoch && first.Share == next.Share;

    private async Task RetireAfterDrain(NativeTabDisconnect end)
    {
        try { await RetireViewport().ConfigureAwait(false); }
        finally
        {
            _finished.TrySetResult(end);
            _stop.Dispose();
        }
    }

    private async Task RetireViewport()
    {
        if (_viewport is not {} viewport || _mount.Dispatcher.HasShutdownStarted) return;
        try
        {
            await _mount.Dispatcher.InvokeAsync(() =>
            {
                viewport.ReleaseDeviceWindow();
                if (ReferenceEquals(_mount.Content, viewport))
                {
                    _mount.Content = null;
                    _mount.Visibility = Visibility.Collapsed;
                }
            }, DispatcherPriority.Normal).Task.ConfigureAwait(false);
        }
        catch (Exception error) { Log($"stage=hwnd-retire error={error.GetType().Name}"); }
    }

    private void RequestStop()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        RequestStop();
        await _finished.Task.ConfigureAwait(false);
    }

    private void Log(string message) => ApplicationLog.Write("rdp-native-startup", $"gfx_gpu attempt={_attempt:N} {message}");

    private void RecordStatus(A3PinnedNativeBundle.GpuReadout value, string stage) =>
        Log($"stage={stage} caps=0x{value.CapVersion:X8} flags=0x{value.CapFlags:X} codec_mask=0x{value.CodecMask:X} " +
            $"codec=0x{value.LastWireCodec:X} surface={value.LastSurfaceId} reason={value.Reason} hr=0x{value.Hresult:X8} mf_stage={value.MfStage} " +
            $"generation={value.Generation} seq={value.PresentSequence} frame={value.LastFrameId} presented={value.Presented} " +
            $"decoded={value.DecodedUnits} dropped={value.Dropped} gpu_copies={value.SameDeviceCopies} dispatches={value.Dispatches} cpu_readbacks={value.CpuReadbacks}");
}
#endif
