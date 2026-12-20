using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpRenderClient : IExperimentalRdpRenderClient
{
    private const string BundleName = "SoulLink.Experimental.RdpRenderClient.zip";
    private const string HardwareBundleName = "SoulLink.Experimental.RdpHardwareDecodeClient.zip";
    private const string HardwareProofEnvironment = "SOULLINK_RDP_D3D11VA_EVENT";
    private bool _explicitHardwareAdapter;
    internal const long StartupRenderDelayMilliseconds = 10000;
    private const string StateProperty = "SoulLink.Dev.Rdp.State.v1";
    private const string ModeProperty = "SoulLink.Dev.Rdp.Mode.v1";
    private const string ReadyProperty = "SoulLink.Dev.Rdp.Ready.v1";
    private const string FirstFrameProperty = "SoulLink.Dev.Rdp.FirstFrame.v1";
    private const string ReceivedFramesProperty = "SoulLink.Dev.Rdp.ReceivedFrames.v1";
    private const string PresentedFramesProperty = "SoulLink.Dev.Rdp.PresentedFrames.v1";
    private const string UploadedBytesProperty = "SoulLink.Dev.Rdp.UploadedBytes.v1";
    private const string WakeSequenceProperty = "SoulLink.Dev.Rdp.WakeSequence.v1";
    private const string WakePhaseProperty = "SoulLink.Dev.Rdp.WakePhase.v1";
    private const string WakeTriggerProperty = "SoulLink.Dev.Rdp.WakeTrigger.v1";
    private const string WakeFlagsProperty = "SoulLink.Dev.Rdp.WakeFlags.v1";
    private const string WakeElapsedProperty = "SoulLink.Dev.Rdp.WakeElapsedMs.v1";
    private const string WakePausedProperty = "SoulLink.Dev.Rdp.WakePausedMs.v1";
    private const string WakeReceivedProperty = "SoulLink.Dev.Rdp.WakeReceivedMs.v1";
    private const string WakePresentedProperty = "SoulLink.Dev.Rdp.WakePresentedMs.v1";
    private const string ProtocolProperty = "SoulLink.Dev.Rdp.Protocol.v1";
    private const string RemoteMaskWantedProperty = "SoulLink.Dev.Rdp.RemoteMaskWanted.v1";
    private const string RemoteMaskKindProperty = "SoulLink.Dev.Rdp.RemoteMaskKind.v1";
    private const string RemoteMaskProtocolProperty = "SoulLink.Dev.Rdp.RemoteMaskProtocol.v1";
    private const string RemoteMaskPresentedProperty = "SoulLink.Dev.Rdp.RemoteMaskPresented.v1";
    private const string RemoteMaskOptionsProperty = "SoulLink.Dev.Rdp.RemoteMaskOptions.v1";
    private const string ViewportStateProperty = "SoulLink.Dev.Rdp.ViewportState.v1";
    private const string WindowsKeyPolicyProperty = "SoulLink.Dev.Rdp.WindowsKeyPolicy.v1";
    private const uint WmClose = 0x0010;
    private static readonly uint ActivityMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.BgiActivity.v1");
    private static readonly uint ModeMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.RenderMode.v1");
    private static readonly uint ScaleMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.ScaleMode.v1");
    private static readonly uint ViewShownMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.ViewShown.v1");
    private static readonly uint ReducedFpsMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.ReducedFps.v1");
    private static readonly uint InputIdleMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.InputIdleSeconds.v1");
    private static readonly uint HostFullScreenMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.HostFullscreen.v1");
    private static readonly uint WindowsKeyPolicyMessage = RegisterWindowMessage(WindowsKeyPolicyProperty);
    private static readonly uint ViewportClickMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.ViewportClick.v1");
    private static readonly uint FocusInputMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.FocusInput.v1");
    private static readonly uint RemoteMaskGateMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.RemoteMaskGate.v1");
    private static readonly uint RemoteMaskMarkerMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.RemoteMaskMarker.v1");
    private static readonly uint RemoteMaskSuppressMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.RemoteMaskSuppress.v1");
    private static readonly uint RemoteMaskOptionsMessage = RegisterWindowMessage(RemoteMaskOptionsProperty);
    private readonly int _token = RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EventWaitHandle? _hardwareProofEvent;
    private IDisposable? _tick;
    private Process? _process;
    private SafeFileHandle? _job;
    private string? _directory;
    private CancellationTokenSource? _launchCancellation;
    private Task<bool>? _launchTask;
    private Task? _processExit;
    private Task _directoryCleanup = Task.CompletedTask;
    private string _accountId = "";
    private Account? _account;
    private string _sessionName = "";
    private nint _parent;
    private nint _window;
    private readonly RdpAutoBgiIdle _bgiIdle = new();
    private bool _closing;
    private Task? _closeTask;
    private RdpRenderMode _mode;
    private RdpRenderMode? _startupRenderMode;
    private long? _firstGraphicsAt;
    private RdpRemoteMaskLease? _remoteMask;
    private MaskGate? _sentMaskGate;
    private bool _maskMarkerUnsupported;
    private bool _maskPresentationTimedOut;
    private bool _maskWanted;
    private RdpPauseMaskOptions? _maskStyle;
    private int _sentMaskOptions = -1;
    private long _maskPresentationDeadline;
    private int _lastViewportState;
    private RdpRemoteMaskSession.Marker? _sentMaskMarker;
    private bool _pendingMaskSuppression;
    private RelayClient? _liveRelay;
    private Task<bool?>? _liveProbe;
    private long _nextLiveProbeAt;
    private long _liveStatusExpiresAt;
    private bool _directLive;
    private bool _pendingMode;
    private int _scaleMode;
    private bool _pendingScale;
    private int _reducedFrameRate;
    private int _bgiIdleSeconds;
    private bool _pendingReducedFps;
    private int _inputIdleSeconds;
    private bool _pendingInputIdle;
    private bool _pendingViewportShown;
    private bool _hostFullScreen;
    private bool _pendingHostFullScreen;
    private int _keyboardHookMode;
    private int _reportedKeyboardHookMode = -1;
    private long _startupAt;
    private bool _firstFrameLogged;
    private bool _rendererLogged;
    private long? _viewportShownAt;
    private bool _waitingForFrameLogged;
    private bool _reconnecting;
    private long _lastMetricsAt;
    private RenderMetrics _lastMetrics;
    private long _nextPauseSnapshotAt;
    private (BgiRuntimeStatus.Activity Activity, bool ReadyToPause)? _lastAutoDecision;
    private WakeProgress _lastWakeProgress;
    private long _frameRateSampleAt;
    private long _frameRateSampleCount;
    private int _frameRateState;

    private readonly record struct RenderMetrics(long ReceivedFrames, long PresentedFrames, long UploadedBytes);
    private readonly record struct WakeProgress(long Sequence, int Phase, WakeFlags Flags);

    [Flags]
    private enum WakeFlags
    {
        ResumeSent = 1,
        ResumeFailed = 2,
        RefreshSent = 4,
        RefreshFailed = 8,
        RefreshUnsupported = 16,
        FreshGraphics = 32,
        FreshPresentation = 64,
        RefreshRetried = 128,
        AutoTransportPauseBypassed = 256
    }
    private enum MaskGate { Disabled, Waiting, Visible, Gone }

    internal static bool IsPackaged => typeof(RdpRenderClient).Assembly.GetManifestResourceInfo(BundleName) != null;
    internal static bool IsHardwarePackaged => typeof(RdpRenderClient).Assembly.GetManifestResourceInfo(HardwareBundleName) != null;
    public event Action? StateChanged;
    internal event Action? Closed;
    public int EffectiveState { get; private set; }
    public bool HasPresentedFrame { get; private set; }
    public double? PresentedFramesPerSecond { get; private set; }
    public string? PresenterStatus { get; private set; }
    public string? ReceivedGraphicsCodecs => Volatile.Read(ref _nativeDiagnostics)?.ReceivedGraphicsCodecs;
    public bool HardwareDecodeRequested { get; private set; }
    public bool HardwareDecodeConfirmed { get; private set; }
    public int BgiActivity { get; private set; }
    public RdpRenderMode CurrentMode { get; private set; }
    public bool WaitingToApplyStartupMode => _startupRenderMode.HasValue;
    public bool LiveOverride { get; private set; }
    public RdpRemoteMaskSession.Status RemoteMaskStatus { get; private set; }
    public nint InputWindow => _displayRecoveryCancellation == null ? _window : 0;

    public async Task<bool> ConnectAsync(RdpRenderConnection connection, CancellationToken cancellationToken)
    {
        if (_closing) return false;
        _parent = connection.Parent;
        _accountId = connection.Account.Id;
        connection = connection with { GraphicsCodecMode = NormalizeCodecMode(connection.GraphicsCodecMode) };
        _account = connection.Account;
        _sessionName = connection.Account.UserName;
        _recoveryTarget = new(connection with { Password = "" }, ModuleMessaging.RdpTarget.From(connection.Account),
            connection.Account.PasswordCipher);
        HardwareDecodeRequested = connection.HardwareDecode && connection.GraphicsCodecMode != RdpGraphicsCodecMode.NonAvc;
        _explicitHardwareAdapter = HardwareDecodeRequested && connection.HardwareAdapterPreference is
            RdpHardwareAdapterPreference.Integrated or RdpHardwareAdapterPreference.Discrete;
        _startupRenderMode = connection.Account.RdpInitialRenderMode is RdpRenderMode.Pause
            ? RdpRenderMode.Normal : connection.Account.RdpInitialRenderMode;
        _mode = RdpRenderMode.Normal;
        _remoteMask = FreeRdpMaskRole.CreateLease(connection.Account, connection.Host);
        _scaleMode = NormalizeScaleMode(connection.Account.RdpScaleMode);
        _keyboardHookMode = Math.Clamp(connection.Account.RdpKeyboardHookMode, 0, 2);
        _reducedFrameRate = connection.Account.RdpReducedFrameRate;
        _bgiIdleSeconds = connection.Account.RdpBgiIdleSeconds;
        _inputIdleSeconds = connection.Account.RdpInputIdleSeconds;
        CurrentMode = _mode;
        return await StartRenderClientAsync(connection, cancellationToken);
    }

    private async Task<bool> StartRenderClientAsync(RdpRenderConnection connection, CancellationToken cancellationToken,
        Func<bool>? canStart = null)
    {
        var ready = _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _startupAt = Environment.TickCount64;
        var elapsed = Stopwatch.StartNew();
        using var launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _launchCancellation = launchCancellation;
        try
        {
            _launchTask = LaunchAsync(connection, elapsed, launchCancellation.Token, canStart);
            if (!await _launchTask) return false;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ApplicationLog.Write("RDP", $"FreeRDP 客户端启动失败 · 用时 {elapsed.ElapsedMilliseconds} ms · {error.GetType().Name} · 0x{error.HResult:X8}");
            throw;
        }
        finally
        {
            _launchCancellation = null;
        }

        if (_closing || _process is not { } process)
        {
            if (ready.Task.IsFaulted) await ready.Task;
            return false;
        }
        _tick = TickHub.Register("Experimental.RdpRender", 1, Tick);
        Tick();
        try
        {
            if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), cancellationToken)) return false;
        }
        catch (TimeoutException)
        {
            ApplicationLog.Write("RDP", $"FreeRDP 等待连接超时 · 启动共 {elapsed.ElapsedMilliseconds} ms · 已挂载子窗口 {_window != 0}", _sessionName);
            throw;
        }
        ApplicationLog.Write("RDP", $"FreeRDP 会话已连接，启动共 {elapsed.ElapsedMilliseconds} ms", _sessionName);
        return !_closing && ReferenceEquals(process, _process);
    }

    private async Task<bool> LaunchAsync(RdpRenderConnection connection, Stopwatch elapsed, CancellationToken cancellationToken,
        Func<bool>? canStart)
    {
        var certificateSha256 = await Task.Run(LocalRdpCertificate.ReadSha256, cancellationToken);
        var certificateMilliseconds = elapsed.ElapsedMilliseconds;
        bool useAvcRuntime = UsesAvcRuntime(connection.GraphicsCodecMode, HardwareDecodeRequested, connection.ForceSoftwareAvcRuntime);
        string bundle = useAvcRuntime ? HardwareBundleName : BundleName;
        _directory = await Task.Run(() => ExtractClient(bundle, connection.User, cancellationToken), cancellationToken);
        var preparationMilliseconds = elapsed.ElapsedMilliseconds;
        cancellationToken.ThrowIfCancellationRequested();
        if (_closing || !IsWindow(_parent) || canStart?.Invoke() == false)
            return false;

        string? graphicsOption = BuildGraphicsOption(connection.GraphicsCodecMode, HardwareDecodeRequested, connection.ForceSoftwareAvcRuntime);
        var start = PrepareStart(connection, useAvcRuntime, out _hardwareProofEvent);
        if (_remoteMask != null) OpenWakeEvent(start);
        string[] preferences = BuildConnectionPreferences(connection.Account);
        if (connection.Account.RdpRedirectPorts)
            ApplicationLog.Write("RDP", "FreeRDP Windows 客户端不支持 COM 端口重定向。", _sessionName);
        var statistics = RdpGraphicsStatistics.TryCreate(_sessionName);
        if (statistics != null) start.Environment[RdpGraphicsStatistics.EnvironmentKey] = statistics.Name;
        var diagnostics = new RdpNativeDiagnostics(_sessionName) { GraphicsStatistics = statistics, ReadWake = ReadNativeWake };
        Volatile.Write(ref _nativeDiagnostics, diagnostics);
        (Process Process, SafeFileHandle Job, Task Exit) launched;
        try
        {
            launched = await Task.Run(() => StartClient(start, connection, certificateSha256,
                preferences, graphicsOption, useAvcRuntime && !HardwareDecodeRequested, diagnostics), cancellationToken);
        }
        catch
        {
            CloseWakeEvent();
            statistics?.Dispose();
            throw;
        }

        _process = launched.Process;
        _job = launched.Job;
        _processExit = launched.Exit;
        _ = ObserveExitAsync(_process, _processExit);
        ApplicationLog.Write("RDP",
            $"FreeRDP 已启动 · 核对证书 {certificateMilliseconds} ms · 解包 {preparationMilliseconds - certificateMilliseconds} ms · 进程启动和参数传递 {elapsed.ElapsedMilliseconds - preparationMilliseconds} ms", _sessionName);
        cancellationToken.ThrowIfCancellationRequested();
        return !_closing && IsWindow(_parent);
    }

    public bool SetMode(RdpRenderMode mode)
    {
        if (_closing || !Enum.IsDefined(mode)
            || (mode == RdpRenderMode.Pause && ReadProperty(ProtocolProperty) == 1))
            return false;
        if (WaitingToApplyStartupMode)
        {
            _startupRenderMode = mode;
            return true;
        }
        if (!LiveOverride && !Post(ModeMessage, (int)mode)) return false;
        if (_mode != mode)
        {
            _maskPresentationTimedOut = false;
            _maskPresentationDeadline = 0;
        }
        _mode = mode;
        if (mode is not (RdpRenderMode.Off or RdpRenderMode.Auto)) _remoteMask?.Stop();
        return true;
    }

    public void SetTuning(int reducedFrameRate, int bgiIdleSeconds)
    {
        _bgiIdleSeconds = bgiIdleSeconds;
        if (_reducedFrameRate == reducedFrameRate) return;
        _reducedFrameRate = reducedFrameRate;
        _pendingReducedFps = !Post(ReducedFpsMessage, _reducedFrameRate);
        StateChanged?.Invoke();
    }

    public void SetScaleMode(int mode)
    {
        int scale = NormalizeScaleMode(mode);
        if (_scaleMode == scale) return;
        _scaleMode = scale;
        _pendingScale = !Post(ScaleMessage, scale);
    }

    public void SetInputIdleSeconds(int seconds)
    {
        if (_inputIdleSeconds == seconds) return;
        _inputIdleSeconds = seconds;
        _pendingInputIdle = !Post(InputIdleMessage, seconds);
    }

    private static int NormalizeScaleMode(int mode) => mode is 0 or 2 ? mode : 1;

    public bool SetKeyboardHookMode(int mode)
    {
        if (_closing) return false;
        _keyboardHookMode = Math.Clamp(mode, 0, 2);
        _ = Post(WindowsKeyPolicyMessage, _keyboardHookMode);
        return true;
    }

    public void NotifyViewportShown()
    {
        if (!_closing)
        {
            _viewportShownAt ??= Environment.TickCount64;
            _pendingViewportShown = !Post(ViewShownMessage, 1);
        }
    }

    public void NotifyViewportClick()
    {
        if (_closing || _displayRecoveryCancellation != null) return;
        long forwardedAt = RdpWakeClock.GetTickCount64();
        if (Post(ViewportClickMessage, 1))
            RecordViewportClick(forwardedAt);
    }

    public void RequestInputFocus()
    {
        if (!_closing && _displayRecoveryCancellation == null) _ = Post(FocusInputMessage, 1);
    }

    public void SetHostFullScreen(bool fullScreen)
    {
        if (_closing || _hostFullScreen == fullScreen) return;
        _hostFullScreen = fullScreen;
        _pendingHostFullScreen = !Post(HostFullScreenMessage, fullScreen ? 1 : 0);
    }

    public Task CloseAsync() => _closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        _closing = true;
        CloseWakeEvent();
        _displayRecoveryCancellation?.Cancel();
        _launchCancellation?.Cancel();
        _tick?.Dispose();
        _tick = null;
        _ready.TrySetResult(false);
        await Task.Yield();
        if (_remoteMask != null && !await _remoteMask.StopAsync())
            ApplicationLog.Write("RDP", "关闭 FreeRDP 时未能确认远端遮罩已隐藏", _sessionName);
        if (_launchTask is { } launch)
        {
            try { await launch; }
            catch (Exception) when (launch.IsCanceled || launch.IsFaulted) { }
        }
        CloseHardwareProofEvent();
        if (_process is { } process && _processExit is { } exit)
        {
            // The window may not exist while TLS or session negotiation is in progress.
            nint window = FindWindow(process.Id, _parent);
            if (window != nint.Zero && PostMessage(window, WmClose, nint.Zero, nint.Zero))
            {
                try { await exit.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (TimeoutException) { ApplicationLog.Write("RDP", "FreeRDP 未在 1 秒内响应关闭请求，开始回收客户端进程", _sessionName); }
            }

            CloseJob();
            try { await exit.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException)
            {
                ApplicationLog.Write("RDP", "FreeRDP 正在等待客户端进程退出", _sessionName);
                await exit;
            }
            CompleteExit(process);
        }
        await CleanupDirectoryAsync();
        Volatile.Write(ref _nativeDiagnostics, null);
        if (EffectiveState != 0 || _notifiedGraphicsCodecs != null) PublishDisconnected();
        NotifyClosed();
    }

    private void CloseJob()
    {
        _job?.Dispose();
        _job = null;
    }

    private void CloseHardwareProofEvent()
    {
        _hardwareProofEvent?.Dispose();
        _hardwareProofEvent = null;
    }

    private ProcessStartInfo PrepareStart(RdpRenderConnection connection, bool useAvcRuntime, out EventWaitHandle? proofEvent)
    {
        var start = new ProcessStartInfo(Path.Combine(_directory!, "sdl-freerdp.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = _directory!
        };
        start.ArgumentList.Add("/args-from:stdin");
        // WinPR loads legacy by name. Keep lookup local to this signed client's private directory.
        start.Environment["OPENSSL_MODULES"] = _directory!;
        start.Environment["WLOG_APPENDER"] = "CONSOLE";
        start.Environment["WLOG_PREFIX"] = "[SL_RDP][%lv][%mn][%fn] ";
        start.Environment["SOULLINK_RDP_CONTROL_TOKEN"] = _token.ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_PARENT_HWND"] = _parent.ToInt64().ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_KEYBOARD_HOOK_MODE"] = _keyboardHookMode.ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_SCALE_MODE"] = _scaleMode.ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_RENDER_MODE"] = ((int)_mode).ToString(CultureInfo.InvariantCulture);
        start.Environment.Remove("SOULLINK_RDP_BACKGROUND_MASK");
        start.Environment["SOULLINK_RDP_REMOTE_MASK_GATE"] = _remoteMask != null ? "1" : "0";
        start.Environment["SOULLINK_RDP_REDUCED_FPS"] = _reducedFrameRate.ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_INPUT_IDLE_SECONDS"] = _inputIdleSeconds.ToString(CultureInfo.InvariantCulture);
        start.Environment["SOULLINK_RDP_PRESENTER"] = connection.Account.RdpUseNativeDxgi ? "dxgi" : "sdl";
        start.Environment["SDL_RENDER_DRIVER"] = "opengl,direct3d11";
        // The independent DXGI presenter takes complete CPU frames from either decoding backend.
        start.Environment["SOULLINK_RDP_GPU_AVC444V2"] = "0";
        start.Environment.Remove("SOULLINK_RDP_REQUIRE_D3D11VA");
        start.Environment.Remove("SOULLINK_RDP_D3D11_ADAPTER_PREFERENCE");
        start.Environment.Remove("SOULLINK_RDP_FORCE_SOFTWARE");
        start.Environment["SOULLINK_RDP_CODEC_MODE"] = GetNativeCodecMode(connection.GraphicsCodecMode);
        if (!HardwareDecodeRequested && useAvcRuntime)
        {
            start.Environment.Remove("FREERDP_HWCTX_TYPE");
            if (connection.ForceSoftwareAvcRuntime)
                start.Environment["SOULLINK_RDP_FORCE_SOFTWARE"] = "1";
        }
        start.Environment.Remove(HardwareProofEnvironment);
        proofEvent = null;
        if (HardwareDecodeRequested)
        {
            string proofName = $@"Local\SoulLink.Dev.Rdp.D3D11VA.{Guid.NewGuid():N}";
            proofEvent = new EventWaitHandle(false, EventResetMode.ManualReset, proofName);
            start.Environment[HardwareProofEnvironment] = proofName;
            start.Environment["SOULLINK_RDP_REQUIRE_D3D11VA"] = "1";
            start.Environment["FREERDP_HWCTX_TYPE"] = "d3d11va";
            start.Environment["SOULLINK_RDP_D3D11_ADAPTER_PREFERENCE"] = GetNativeAdapterPreference(connection.HardwareAdapterPreference);
        }
        return start;
    }

    internal static string[] BuildConnectionPreferences(Account account)
    {
        int network = account.RdpNetworkConnectionType;
        int audio = Math.Clamp(account.RdpAudioMode, 0, 2);
        int flags = account.RdpPerformanceFlags;
        var options = new List<string>
        {
            network is >= 1 and <= 6 ? $"/network:{network}" : "/network:auto",
            $"/audio-mode:{audio}",
            (flags & 0x001) != 0 ? "-wallpaper" : "+wallpaper",
            (flags & 0x002) != 0 ? "-window-drag" : "+window-drag",
            (flags & 0x004) != 0 ? "-menu-anims" : "+menu-anims",
            (flags & 0x008) != 0 ? "-themes" : "+themes",
            (flags & 0x080) != 0 ? "+fonts" : "-fonts",
            (flags & 0x100) != 0 ? "+aero" : "-aero",
            (flags & 0x060) != 0
                ? "/tune:FreeRDP_DisableCursorShadow:true,FreeRDP_DisableCursorBlinking:true"
                : "/tune:FreeRDP_DisableCursorShadow:false,FreeRDP_DisableCursorBlinking:false",
            "/dynamic-resolution",
            account.RdpRedirectClipboard ? "+clipboard" : "-clipboard",
            account.RdpRedirectDrives ? "+drives" : "-drives"
        };
        if (audio == 0) options.Add("/sound:sys:winmm,quality:dynamic");
        if (account.RdpAudioCapture) options.Add("/microphone:sys:winmm");
        if (account.RdpRedirectPrinters) options.Add("/printer");
        if (account.RdpRedirectSmartCards) options.Add("/smartcard");
        return options.ToArray();
    }

    private static (Process Process, SafeFileHandle Job, Task Exit) StartClient(ProcessStartInfo start,
        RdpRenderConnection connection, string certificateSha256, string[] preferences, string? graphicsOption, bool softwareAvc,
        RdpNativeDiagnostics diagnostics)
    {
        var job = RdpClientJob.Create();
        var process = new Process { StartInfo = start };
        bool started = false;
        bool assigned = false;
        try
        {
            if (!process.Start()) throw new InvalidOperationException("无法启动 FreeRDP 客户端。");
            started = true;
            diagnostics.StartReading(process);
            var host = connection.Host.Contains(':') ? $"[{connection.Host}]" : connection.Host;
            using var arguments = process.StandardInput;
            RdpClientJob.Assign(job, process);
            assigned = true;
            arguments.WriteLine($"/cert:fingerprint:sha256:{certificateSha256},deny");
            arguments.WriteLine($"/v:{host}:{connection.Port}");
            arguments.WriteLine($"/u:{connection.User}");
            arguments.WriteLine($"/w:{connection.Width}");
            arguments.WriteLine($"/h:{connection.Height}");
            arguments.WriteLine($"/bpp:{connection.ColorDepth}");
            arguments.WriteLine("/t:SoulLink FreeRDP");
            arguments.WriteLine("/kbd:unicode:off");
            foreach (var preference in preferences) arguments.WriteLine(preference);
            arguments.WriteLine("/log-level:WARN");
            if (graphicsOption != null) arguments.WriteLine(graphicsOption);
            if (softwareAvc)
                arguments.WriteLine("/gdi:sw");
            arguments.WriteLine($"/p:{connection.Password}");
            return (process, job, diagnostics.WaitForExitAsync(process));
        }
        catch
        {
            diagnostics.StopReading();
            job.Dispose();
            try
            {
                // If assignment failed, only the process just started by this host needs to be stopped.
                if (started && !assigned && !process.HasExited) process.Kill();
                if (started) process.WaitForExit(1000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ApplicationLog.Write("RDP", $"FreeRDP 启动失败后的进程回收未完成 · {ex.GetType().Name}", connection.Account.UserName);
            }
            finally { process.Dispose(); }
            throw;
        }
    }

    private async Task ObserveExitAsync(Process process, Task exit)
    {
        await exit;
        if (!ReferenceEquals(_process, process)) return;
        if (!_closing && !_displayRecoveryAttempted && _ready.Task.IsCompletedSuccessfully && _ready.Task.Result &&
            _nativeDiagnostics?.RemoteDisplayDriverFailed == true && _recoveryTarget is { } target &&
            _remoteMask?.BoundLogin is { State: "Active" } login)
        {
            await RecoverAfterDisplayFailureAsync(process, target, login);
            return;
        }
        if (!_closing && _nativeDiagnostics?.RemoteDisplayDriverFailed == true)
            ApplicationLog.Write("RDP", _displayRecoveryAttempted ? "本连接已尝试恢复画面，等待手动重连"
                : "尚未确认原 Windows 登录，等待手动重连", _sessionName);
        CompleteExit(process);
        if (_remoteMask != null && !await _remoteMask.StopAsync())
            ApplicationLog.Write("RDP", "FreeRDP 进程已退出，远端遮罩未确认隐藏", _sessionName);
        await CleanupDirectoryAsync();
        NotifyClosed();
    }

    private void CompleteExit(Process process, bool recovering = false)
    {
        if (!ReferenceEquals(_process, process)) return;
        _tick?.Dispose();
        _tick = null;
        _process = null;
        _processExit = null;
        CloseJob();
        _window = nint.Zero;
        CloseWakeEvent();
        if (_nativeDiagnostics?.GraphicsStatistics is { } graphicsStatistics)
        {
            graphicsStatistics.Record(exiting: true);
            graphicsStatistics.Dispose();
        }
        RecordClientExit(process.ExitCode);
        string? adapterFailure = _explicitHardwareAdapter ? _nativeDiagnostics?.HardwareAdapterFailure : null;
        Volatile.Write(ref _nativeDiagnostics, null);
        _notifiedGraphicsCodecs = null;
        process.Dispose();
        if (!_closing && adapterFailure is { } failure) _ready.TrySetException(new InvalidOperationException(failure));
        else _ready.TrySetResult(false);
        CloseHardwareProofEvent();
        if (recovering)
        {
            EffectiveState = 8;
            HasPresentedFrame = false;
            PresentedFramesPerSecond = null;
            HardwareDecodeConfirmed = false;
            StateChanged?.Invoke();
        }
        else PublishDisconnected();
    }

    private void PublishDisconnected()
    {
        EffectiveState = 0;
        HasPresentedFrame = false;
        PresentedFramesPerSecond = null;
        HardwareDecodeConfirmed = false;
        _notifiedGraphicsCodecs = null;
        StateChanged?.Invoke();
    }

    private void NotifyClosed()
    {
        var closed = Closed;
        Closed = null;
        closed?.Invoke();
    }

    private void Tick()
    {
        if (_closing || _process is not { } process || process.HasExited) return;
        if (_explicitHardwareAdapter && _nativeDiagnostics?.HardwareAdapterFailure is { } failure)
        {
            if (!_ready.TrySetException(new InvalidOperationException(failure)) && _ready.Task.IsCompletedSuccessfully
                && _ready.Task.Result)
                _ = CloseAsync();
            return;
        }
        _nativeDiagnostics?.GraphicsStatistics?.Record();
        nint window = FindWindow(process.Id, _parent);
        if (window != _window)
        {
            _window = window;
            _pendingMode = true;
            _pendingMaskSuppression = true;
            _pendingScale = true;
            _pendingReducedFps = true;
            _pendingHostFullScreen = true;
            _reportedKeyboardHookMode = -1;
            _sentMaskGate = null;
            _sentMaskMarker = null;
            _removalWatch = null;
            _maskWanted = false;
            _maskStyle = null;
            _sentMaskOptions = -1;
            _maskPresentationTimedOut = false;
            _maskPresentationDeadline = 0;
            _lastMetrics = default;
            _lastMetricsAt = Environment.TickCount64;
            _lastWakeProgress = default;
        }

        bool liveChanged = UpdateLiveOverride();
        var effectiveMode = LiveOverride && !WaitingToApplyStartupMode ? RdpRenderMode.Off : _mode;
        if (_pendingMaskSuppression && Post(RemoteMaskSuppressMessage, LiveOverride ? 1 : 0))
            _pendingMaskSuppression = false;
        if (_pendingMode && Post(ModeMessage, (int)effectiveMode)) _pendingMode = false;
        if (_pendingScale && Post(ScaleMessage, _scaleMode)) _pendingScale = false;
        if (_pendingReducedFps && Post(ReducedFpsMessage, _reducedFrameRate)) _pendingReducedFps = false;
        if (_pendingInputIdle && Post(InputIdleMessage, _inputIdleSeconds)) _pendingInputIdle = false;
        if (_pendingHostFullScreen && Post(HostFullScreenMessage, _hostFullScreen ? 1 : 0)) _pendingHostFullScreen = false;
        if (_pendingViewportShown && Post(ViewShownMessage, 1)) _pendingViewportShown = false;
        int actualKeyboardMode = ReadProperty(WindowsKeyPolicyProperty) - 1;
        if (actualKeyboardMode != _keyboardHookMode)
            _ = Post(WindowsKeyPolicyMessage, _keyboardHookMode);
        else if (_reportedKeyboardHookMode != actualKeyboardMode)
        {
            _reportedKeyboardHookMode = actualKeyboardMode;
            ApplicationLog.Write("RDP", $"FreeRDP 已应用 Windows 组合键设置 · 模式 {actualKeyboardMode}", _sessionName);
        }

        var (activity, shouldPause) = ReadBgiActivity();
        if (_mode == RdpRenderMode.Auto)
        {
            if (_lastAutoDecision != (activity, shouldPause))
            {
                _lastAutoDecision = (activity, shouldPause);
                ApplicationLog.Write("RDP", $"FreeRDP 自动判定 · {DescribeActivity(activity)} · " +
                    $"空闲阈值 {_bgiIdleSeconds} 秒 · {(shouldPause ? "已达到" : "未达到")}", _sessionName);
            }
        }
        else _lastAutoDecision = null;
        var activityForClient = activity switch
        {
            BgiRuntimeStatus.Activity.Idle when !shouldPause => BgiRuntimeStatus.Activity.Unknown,
            BgiRuntimeStatus.Activity.Starting => BgiRuntimeStatus.Activity.Active,
            _ => activity
        };
        _ = Post(ActivityMessage, (int)activityForClient);
        int state = ReadProperty(ReadyProperty) == 1 ? ReadProperty(StateProperty) : 0;
        // Report a connecting viewport and defer input until Windows confirms the original login.
        if (_displayRecoveryCancellation != null)
        {
            if (state > 0 && ReadCounter(ReceivedFramesProperty) > 0) _ready.TrySetResult(true);
            return;
        }
        if (EffectiveState > 0 && (state == 0) != _reconnecting)
        {
            _reconnecting = state == 0;
            ApplicationLog.Write("RDP", _reconnecting ? "FreeRDP 客户端仍在运行，等待会话重新就绪"
                : "FreeRDP 会话重新就绪", _sessionName);
        }
        bool firstFrame = state > 0 && ReadProperty(FirstFrameProperty) == 1;
        bool frameRateChanged = UpdateFrameRate(state, firstFrame);
        bool maskCanBind = firstFrame || state > 0 && _mode == RdpRenderMode.Auto &&
            ReadCounter(ReceivedFramesProperty) > 0;
        if (state > 0) _remoteMask?.ObserveReady(maskCanBind);
        bool startupModeApplied = ApplyStartupMode(state, firstFrame);
        var maskStatus = UpdateRemoteMask(state, maskCanBind);
        RecordWakeProgress();
        bool hardwareConfirmed = HardwareDecodeConfirmed || _hardwareProofEvent?.WaitOne(0) == true;
        if (hardwareConfirmed && !HardwareDecodeConfirmed)
        {
            CloseHardwareProofEvent();
            ApplicationLog.Write("RDP", "FreeRDP 已确认 H.264 通过 D3D11VA 解码", _sessionName);
        }
        if (firstFrame && !_rendererLogged && ReadProperty("SoulLink.Dev.Rdp.Renderer.v1") is > 0 and var renderer)
        {
            _rendererLogged = true;
            string backend = renderer switch { 1 => "Direct3D 11", 2 => "OpenGL", 3 => "Direct3D 12", 4 => "Software", _ => "Other" };
            ApplicationLog.Write("RDP", $"FreeRDP 窗口呈现使用 {backend}", _sessionName);
        }
        if (firstFrame && !_firstFrameLogged)
        {
            _firstFrameLogged = true;
            ApplicationLog.Write("RDP", $"FreeRDP 首帧已呈现，距启动 {Environment.TickCount64 - _startupAt} ms", _sessionName);
        }
        if (!firstFrame && !_waitingForFrameLogged && !_firstFrameLogged && state is (1 or 4)
            && _viewportShownAt is { } shownAt && Environment.TickCount64 - shownAt >= 5000
            && IsWindowVisible(_parent) && !IsIconic(GetAncestor(_parent, 2)))
        {
            _waitingForFrameLogged = true;
            ApplicationLog.Write("RDP", $"FreeRDP 会话已连接，视口仍在等待首帧 · 已收图形更新 {ReadCounter(ReceivedFramesProperty)} · 本地提交 {ReadCounter(PresentedFramesProperty)}", _sessionName);
        }
        int mode = ReadProperty(ModeProperty) - 1;
        var currentMode = mode is >= 0 and <= 4 ? (RdpRenderMode)mode : _mode;
        int displayedState = _reconnecting ? EffectiveState : state;
        bool routeChanged = displayedState != EffectiveState || currentMode != CurrentMode;
        string? presenter = ReadProperty("SoulLink.Dev.Rdp.Presenter.v1") switch
        {
            1 => "实际呈现：SDL",
            2 => "实际呈现：原生 D3D11 + DXGI（CPU 画面上传）",
            3 => "实际呈现：SDL（原生 DXGI 已回退）",
            4 => "原生 DXGI 等待首帧",
            _ => null
        };
        if (presenter != PresenterStatus && presenter != null)
            ApplicationLog.Write("RDP", presenter, _sessionName);
        string? receivedCodecs = ReceivedGraphicsCodecs;
        if (presenter != PresenterStatus || liveChanged || startupModeApplied || routeChanged || frameRateChanged
            || firstFrame != HasPresentedFrame || (int)activity != BgiActivity
            || maskStatus != RemoteMaskStatus
            || hardwareConfirmed != HardwareDecodeConfirmed || receivedCodecs != _notifiedGraphicsCodecs)
        {
            if (routeChanged)
            {
                _lastMetricsAt = Environment.TickCount64;
                _lastMetrics = ReadRenderMetrics();
                _nextPauseSnapshotAt = _lastMetricsAt + 60000;
                ApplicationLog.Write("RDP", $"FreeRDP 客户端 · 画面状态 {displayedState} · 模式 {currentMode} · " +
                    $"{DescribeActivity(activity)} · 遮罩 {maskStatus} · 已收 {_lastMetrics.ReceivedFrames} · 已提交 {_lastMetrics.PresentedFrames}", _sessionName);
            }
            EffectiveState = displayedState;
            HasPresentedFrame = firstFrame;
            HardwareDecodeConfirmed = hardwareConfirmed;
            BgiActivity = (int)activity;
            CurrentMode = currentMode;
            RemoteMaskStatus = maskStatus;
            PresenterStatus = presenter;
            _notifiedGraphicsCodecs = receivedCodecs;
            StateChanged?.Invoke();
        }
        RecordMaskRemovalDelay(state, maskStatus);
        if (state == 0) return;
        _ready.TrySetResult(true);
        RecordRenderMetrics();
    }

    private static string DescribeActivity(BgiRuntimeStatus.Activity activity) => activity switch
    {
        BgiRuntimeStatus.Activity.Idle => "BetterGI 空闲",
        BgiRuntimeStatus.Activity.Active => "BetterGI 运行中",
        BgiRuntimeStatus.Activity.Starting => "BetterGI 启动中",
        _ => "BetterGI 状态未知"
    };

    private bool UpdateFrameRate(int state, bool firstFrame)
    {
        double? previous = PresentedFramesPerSecond;
        if (state is not (1 or 4) || !firstFrame)
        {
            _frameRateSampleAt = 0;
            PresentedFramesPerSecond = state is 2 or 3 ? 0 : null;
            return previous != PresentedFramesPerSecond;
        }

        long now = Environment.TickCount64;
        long elapsed = now - _frameRateSampleAt;
        if (_frameRateSampleAt != 0 && _frameRateState == state && elapsed < 1000) return false;
        long frames = ReadCounter(PresentedFramesProperty);
        PresentedFramesPerSecond = _frameRateSampleAt == 0 || _frameRateState != state || frames < _frameRateSampleCount
            ? null : Math.Round((frames - _frameRateSampleCount) * 1000d / elapsed, 1);
        _frameRateSampleAt = now;
        _frameRateSampleCount = frames;
        _frameRateState = state;
        return previous != PresentedFramesPerSecond;
    }

    private bool UpdateLiveOverride()
    {
        int sessionId = AccountStateCenter.Get(_accountId)?.SessionId ?? 0;
        long now = Environment.TickCount64;
        var relay = sessionId > 0 && _account is { } account
            ? RelayClient.FindLiveForAccount(account, sessionId, out _) : null;
        if (relay?.IsRemoteControlEnabled != true) relay = null;
        if (!ReferenceEquals(relay, _liveRelay))
        {
            _liveRelay = relay;
            _liveProbe = null;
            _directLive = false;
            _nextLiveProbeAt = 0;
        }
        if (_liveProbe is { IsCompleted: true } probe)
        {
            if (probe.IsCompletedSuccessfully && probe.Result is { } directLive)
            {
                _directLive = directLive;
                _liveStatusExpiresAt = now + 5000;
            }
            _liveProbe = null;
        }
        if (relay != null && _liveProbe == null && now >= _nextLiveProbeAt)
        {
            _nextLiveProbeAt = now + 1000;
            _liveProbe = Task.Run(() => ReadLiveViewersAsync(relay, sessionId));
        }
        bool live = sessionId > 0 && (RdpLiveDemand.HasViewers(_accountId, sessionId)
            || _directLive && now < _liveStatusExpiresAt);
        if (live == LiveOverride) return false;
        LiveOverride = live;
        _pendingMode = true;
        _pendingMaskSuppression = true;
        ApplicationLog.Write("RDP", live ? "直播开始，已申请切换至停止本机渲染"
            : "直播结束，已申请恢复所选画面模式", _sessionName);
        return true;
    }

    private static async Task<bool?> ReadLiveViewersAsync(RelayClient relay, int sessionId)
        => (await RdpLiveDemand.ReadCaptureAsync(relay, sessionId).ConfigureAwait(false))?.Watching;

    private RdpRemoteMaskSession.Status UpdateRemoteMask(int state, bool hasGraphics)
    {
        bool maskMode = !LiveOverride && hasGraphics && !WaitingToApplyStartupMode
            && _mode is (RdpRenderMode.Pause or RdpRenderMode.Off or RdpRenderMode.Auto);
        bool hasProtocol = _remoteMask != null && ReadProperty(RemoteMaskProtocolProperty) == 2;
        bool supported = hasProtocol && !_maskMarkerUnsupported;
        RdpRemoteMaskSession.Marker? marker = null;
        bool frontendOnly = ReadProperty(RemoteMaskKindProperty) == 2;
        int viewportState = ReadProperty(ViewportStateProperty);
        if (viewportState != 0 && viewportState != _lastViewportState)
        {
            _lastViewportState = viewportState;
            string viewport = viewportState switch { 1 => "已隐藏", 2 => "可见但窗口在后台", _ => "前台可见" };
            ApplicationLog.Write("RDP", $"FreeRDP 视口{viewport} · 画面状态 {state} · 模式 {_mode}", _sessionName);
        }
        var settings = App.Config.Settings;
        var transportStyle = settings.GetRdpPauseMask(frontendOnly: false, _account);
        var frontendStyle = settings.GetRdpPauseMask(frontendOnly: true, _account);
        int options = (transportStyle.Enabled ? 1 : 0) | (frontendStyle.Enabled ? 2 : 0);
        if (options != _sentMaskOptions && ReadProperty(RemoteMaskOptionsProperty) == 1
            && Post(RemoteMaskOptionsMessage, options))
            _sentMaskOptions = options;
        var style = frontendOnly ? frontendStyle : transportStyle;
        long removalTicket = ReadCounter(MaskRemovalTicketProperty);
        bool wanted = maskMode && style.Enabled && ReadProperty(RemoteMaskWantedProperty) == 1;
        bool maskChanged = wanted != _maskWanted || style != _maskStyle;
        if (maskChanged)
        {
            _maskWanted = wanted;
            _maskStyle = style;
            _maskPresentationTimedOut = false;
            _maskPresentationDeadline = 0;
        }
        RdpRemoteMaskLease.Removal? confirmedRemoval = null;
        var status = _remoteMask?.Update(wanted && supported && !_maskPresentationTimedOut,
            AccountStateCenter.Get(_accountId)?.SessionId ?? 0, frontendOnly, style, out marker, out confirmedRemoval)
            ?? RdpRemoteMaskSession.Status.Off;
        if (!wanted && status == RdpRemoteMaskSession.Status.Removing)
            ObservePendingRemoval(removalTicket);
        else
            _removalWatch = null;

        var gate = status switch
        {
            RdpRemoteMaskSession.Status.Removing => MaskGate.Waiting,
            RdpRemoteMaskSession.Status.Off when hasProtocol && IsMaskRecoveryState(state) => MaskGate.Gone,
            RdpRemoteMaskSession.Status.Off when maskMode && style.Enabled && supported && !_maskPresentationTimedOut => MaskGate.Waiting,
            RdpRemoteMaskSession.Status.Off or RdpRemoteMaskSession.Status.Unavailable => MaskGate.Disabled,
            _ => MaskGate.Waiting
        };
        bool markerConfirmed = false;
        if (status == RdpRemoteMaskSession.Status.Visible && supported)
        {
            if (marker is not { X: >= 0 and <= ushort.MaxValue, Y: >= 0 and <= ushort.MaxValue })
            {
                _maskMarkerUnsupported = true;
                _remoteMask?.Stop();
                status = RdpRemoteMaskSession.Status.Removing;
                gate = MaskGate.Waiting;
            }
            else
            {
                long packed = (ushort)marker.X | ((long)marker.Y << 16) | ((long)marker.Nonce << 32);
                bool previouslySent = marker == _sentMaskMarker;
                markerConfirmed = previouslySent && _sentMaskGate == MaskGate.Visible
                    && packed != 0 && ReadCounter(RemoteMaskPresentedProperty) == packed;
                long now = Environment.TickCount64;
                if (markerConfirmed || _mode != RdpRenderMode.Auto && viewportState is (1 or 2))
                    _maskPresentationDeadline = 0;
                else if (_maskPresentationDeadline == 0)
                    _maskPresentationDeadline = now + 8000;
                if (!markerConfirmed && _maskPresentationDeadline != 0 && now >= _maskPresentationDeadline)
                {
                    _maskPresentationTimedOut = true;
                    _remoteMask!.Stop();
                    status = RdpRemoteMaskSession.Status.Removing;
                    // Tell the viewer to discard the marker and wait for a fresh, unmasked frame.
                    gate = MaskGate.Disabled;
                    ApplicationLog.Write("RDP", "未收到遮罩画面确认，正在撤销遮罩", _sessionName);
                }
                else if (previouslySent || Post(RemoteMaskMarkerMessage, (nint)packed))
                {
                    _sentMaskMarker = marker;
                    gate = MaskGate.Visible;
                }
            }
        }
        else
        {
            if (status == RdpRemoteMaskSession.Status.Unavailable && _sentMaskMarker != null)
            {
                _maskPresentationTimedOut = true;
                _remoteMask?.Stop();
                status = RdpRemoteMaskSession.Status.Removing;
            }
            _sentMaskMarker = null;
            _maskPresentationDeadline = 0;
        }
        if ((maskChanged || gate != _sentMaskGate || gate == MaskGate.Visible && state != 3
            || gate == MaskGate.Gone && IsMaskRecoveryState(state))
            && (gate == MaskGate.Gone ? PostMaskGone(removalTicket, confirmedRemoval)
                : Post(RemoteMaskGateMessage, (int)gate)))
            _sentMaskGate = gate;
        if (status == RdpRemoteMaskSession.Status.Off && maskMode && style.Enabled
            && (_maskPresentationTimedOut || !supported && (wanted || _mode == RdpRenderMode.Off)))
            status = RdpRemoteMaskSession.Status.Unavailable;
        if (status == RdpRemoteMaskSession.Status.Visible && !markerConfirmed)
            status = RdpRemoteMaskSession.Status.Waiting;
        if (status != RemoteMaskStatus)
            ApplicationLog.Write("RDP", $"远端遮罩状态 {status}", _sessionName);
        return status;
    }

    private bool ApplyStartupMode(int state, bool firstFrame)
    {
        if (_startupRenderMode is not { } mode || state == 0) return false;
        long now = Environment.TickCount64;
        if (_firstGraphicsAt == null)
        {
            if (!firstFrame && ReadCounter(ReceivedFramesProperty) == 0) return false;
            _firstGraphicsAt = now;
        }
        if (now - _firstGraphicsAt.Value < StartupRenderDelayMilliseconds
            || !Post(ModeMessage, (int)(LiveOverride ? RdpRenderMode.Off : mode)))
            return false;
        _mode = mode;
        _startupRenderMode = null;
        ApplicationLog.Write("RDP", $"FreeRDP 启动期结束，已应用画面模式 {mode}", _sessionName);
        return true;
    }

    private (BgiRuntimeStatus.Activity Activity, bool ShouldPause) ReadBgiActivity()
    {
        var state = AccountStateCenter.Get(_accountId);
        BgiRuntimeStatus.RefreshVisible(state);
        var activity = BgiRuntimeStatus.ExecutionActivity(state);
        if (_mode == RdpRenderMode.Auto && activity == BgiRuntimeStatus.Activity.Idle)
            BgiRuntimeStatus.ObserveExternalStartup(state);
        var decision = _bgiIdle.Observe(activity, Environment.TickCount64, _bgiIdleSeconds);
        return (decision.Activity, decision.IdleElapsed);
    }

    private void RecordWakeProgress()
    {
        long sequence = ReadCounter(WakeSequenceProperty);
        if (sequence <= 0) return;

        var progress = new WakeProgress(sequence, ReadProperty(WakePhaseProperty),
            (WakeFlags)ReadProperty(WakeFlagsProperty));
        if (progress == _lastWakeProgress || progress.Phase == 0) return;
        string trigger = ReadProperty(WakeTriggerProperty) switch
        {
            1 => "自动模式点击",
            2 => "切换正常渲染",
            3 => "切换停止渲染",
            4 => "自动模式键盘输入",
            _ => "请求恢复画面"
        };
        string phase = progress.Phase switch
        {
            1 => "恢复中",
            2 => "新画面已显示",
            3 => "恢复超时",
            4 => "恢复已取消",
            5 => "后台已收到并缓存新画面 · 等待显示",
            _ => "状态待确认"
        };
        var details = new System.Collections.Generic.List<string>();
        long paused = ReadCounter(WakePausedProperty);
        if (paused > 0) details.Add($"此前 RDP 暂停 {paused} ms");
        void Note(WakeFlags flag, string message)
        {
            if ((progress.Flags & flag) != 0) details.Add(message);
        }
        Note(WakeFlags.ResumeSent, "解除暂停请求已发送");
        Note(WakeFlags.ResumeFailed, "解除暂停发送失败");
        Note(WakeFlags.RefreshSent, "整屏刷新请求已发送");
        Note(WakeFlags.RefreshFailed, "整屏刷新发送失败");
        Note(WakeFlags.RefreshUnsupported, "远端未协商整屏刷新");
        Note(WakeFlags.RefreshRetried, "已请求重试整屏刷新");
        Note(WakeFlags.AutoTransportPauseBypassed, "本次连接的自动模式继续接收远端画面");
        long received = ReadCounter(WakeReceivedProperty);
        long presented = ReadCounter(WakePresentedProperty);
        if (received > 0) details.Add($"新图形确认 {received - 1} ms");
        if (presented > 0) details.Add($"首帧提交 {presented - 1} ms");
        if (progress.Phase != 1) AppendWakeTrace(details);
        string stages = details.Count > 0 ? " · " + string.Join(" · ", details) : "";
        long elapsed = ReadCounter(WakeElapsedProperty);
        if (ReadCounter(WakeSequenceProperty) != sequence) return;
        _lastWakeProgress = progress;
        if (progress.Phase is >= 1 and <= 5)
            _nativeDiagnostics?.ObserveWake(new(sequence, progress.Phase));
        ApplicationLog.Write("RDP", $"RDP 唤醒 #{sequence} · {trigger} · {phase} · {elapsed} ms{stages}", _sessionName);
    }

    private void RecordRenderMetrics()
    {
        long now = Environment.TickCount64;
        long interval = now - _lastMetricsAt;
        if (interval < 10000) return;

        var metrics = ReadRenderMetrics();
        var previous = _lastMetrics;
        _lastMetricsAt = now;
        _lastMetrics = metrics;
        if ((EffectiveState is 2 or 3 or 6 || IsMaskRecoveryState(EffectiveState)) && now >= _nextPauseSnapshotAt)
        {
            _nextPauseSnapshotAt = now + 60000;
            ApplicationLog.Write("RDP", $"FreeRDP 暂停状态采样 · 状态 {EffectiveState} · 模式 {CurrentMode} · " +
                $"{DescribeActivity((BgiRuntimeStatus.Activity)BgiActivity)} · 遮罩 {RemoteMaskStatus} · " +
                $"累计图形更新 {metrics.ReceivedFrames} · 累计本地提交 {metrics.PresentedFrames}", _sessionName);
        }
        bool reportAfterClick = _reportRateAfterClick;
        _reportRateAfterClick = false;
        if ((!reportAfterClick && metrics == previous) || metrics.ReceivedFrames < previous.ReceivedFrames
            || metrics.PresentedFrames < previous.PresentedFrames || metrics.UploadedBytes < previous.UploadedBytes)
            return;

        double seconds = interval / 1000.0;
        ApplicationLog.Write("RDP", FormattableString.Invariant(
            $"FreeRDP 画面 {CurrentMode} · 状态 {EffectiveState} · 配置降帧 {_reducedFrameRate} fps · 图形更新 {(metrics.ReceivedFrames - previous.ReceivedFrames) / seconds:F1}/s · 本地提交 {(metrics.PresentedFrames - previous.PresentedFrames) / seconds:F1}/s · 纹理上传 {(metrics.UploadedBytes - previous.UploadedBytes) / (seconds * 1048576):F2} MiB/s"),
            _sessionName);
    }

    private RenderMetrics ReadRenderMetrics() => new(ReadCounter(ReceivedFramesProperty),
        ReadCounter(PresentedFramesProperty), ReadCounter(UploadedBytesProperty));

    private long ReadCounter(string property)
        => _window == nint.Zero ? 0 : GetProp(_window, property).ToInt64();

    private int ReadProperty(string property)
        => _window == nint.Zero ? 0 : (int)GetProp(_window, property);

    private RdpNativeDiagnostics.WakeObservation? ReadNativeWake(int processId)
    {
        nint window = Volatile.Read(ref _window);
        if (window == nint.Zero || GetWindowThreadProcessId(window, out uint owner) == 0 || owner != processId)
            return null;
        long sequence = GetProp(window, WakeSequenceProperty).ToInt64();
        int phase = (int)GetProp(window, WakePhaseProperty);
        return sequence > 0 && phase is >= 1 and <= 5 &&
            GetProp(window, WakeSequenceProperty).ToInt64() == sequence &&
            GetWindowThreadProcessId(window, out owner) != 0 && owner == processId
            ? new(sequence, phase) : null;
    }

    private bool Post(uint message, nint value)
        => message != 0 && _window != nint.Zero && _process is { } process
           && GetWindowThreadProcessId(_window, out uint pid) != 0 && pid == process.Id
           && PostMessage(_window, message, value, (nint)_token);

    private static nint FindWindow(int pid, nint parent)
    {
        if (!IsWindow(parent)) return nint.Zero;
        nint result = nint.Zero;
        EnumChildWindows(parent, (window, _) =>
        {
            if (GetWindowThreadProcessId(window, out uint owner) == 0 || owner != pid
                || GetProp(window, ModeProperty) == nint.Zero)
                return true;
            result = window;
            return false;
        }, nint.Zero);
        return result;
    }

    private string ExtractClient(string bundle, string login, CancellationToken cancellationToken)
    {
        using var archive = typeof(RdpRenderClient).Assembly.GetManifestResourceStream(bundle)
            ?? throw new InvalidOperationException("当前模块缺少 FreeRDP 客户端。");
        var directory = Directory.CreateTempSubdirectory("SoulLink-RdpRender-").FullName;
        try
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
            foreach (var file in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = file.Name;
                if (name.Length == 0 || name != file.FullName || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || Path.GetExtension(name) is not (".exe" or ".dll" or ".txt"))
                    throw new InvalidDataException("FreeRDP 客户端包含无效文件。");
                file.ExtractToFile(Path.Combine(directory, name));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var executable = Path.Combine(directory, "sdl-freerdp.exe");
            if (!File.Exists(executable))
                throw new InvalidDataException("FreeRDP 客户端缺少可执行文件。");
            try
            {
                using var provider = typeof(RdpRenderClient).Assembly.GetManifestResourceStream("SoulLink.FreeRdp.OpenSsl.legacy.dll")
                    ?? throw new InvalidDataException("FreeRDP 缺少 OpenSSL legacy 提供程序。");
                using var output = new FileStream(Path.Combine(directory, "legacy.dll"), FileMode.CreateNew, FileAccess.Write);
                provider.CopyTo(output);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ApplicationLog.Write("RDP", $"FreeRDP OpenSSL legacy 解包失败 · {ex.GetType().Name} · 0x{ex.HResult:X8}", _sessionName);
                throw;
            }
            ApplicationLog.Write("RDP", $"FreeRDP {typeof(RdpRenderClient).Assembly.GetName().Version?.ToString(3)} · {(bundle == HardwareBundleName ? "AVC" : "标准")} 运行包 · OpenSSL legacy 已解包", _sessionName);
            if (!RdpClientFileDescription.TryApply(executable, login))
                ApplicationLog.Write("RDP", "FreeRDP 无法设置远程画面进程说明，已保留原说明", _sessionName);
            return directory;
        }
        catch
        {
            TryDeleteDirectory(directory);
            throw;
        }
    }

    private Task CleanupDirectoryAsync()
    {
        if (_directory is not { } directory) return _directoryCleanup;
        _directory = null;
        return _directoryCleanup = Task.Run(() =>
        {
            if (!TryDeleteDirectory(directory))
                ApplicationLog.Write("RDP", "FreeRDP 临时目录清理失败", _sessionName);
        });
    }

    internal static bool TryDeleteDirectory(string directory)
    {
        if (Path.GetDirectoryName(directory) != Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            || !Path.GetFileName(directory).StartsWith("SoulLink-RdpRender-", StringComparison.Ordinal))
            return false;
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsCallback(nint window, nint data);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = CharSet.Unicode)]
    private static extern nint GetProp(nint window, string name);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint window, EnumWindowsCallback callback, nint data);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
