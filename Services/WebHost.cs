using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class WebHost
{
    private static readonly object State = new();
    private static readonly Version ManagedHelperVersion = new(1, 0, 17);
    private static readonly Version RelayOnlyHelperVersion = new(1, 0, 18);
    private static Process? _proc;
    private static Channel<ManagedWebAuthentication>? _authenticationUpdates;
    private static ManagedWebAuthentication? _authentication;
    private static TaskCompletionSource<bool>? _helperStarted;
    private static bool _helperReady;
    private static int _editorPort;
    private static int _internalPort;
    private static string? _lanAddress;
    private static bool _relayOnly;
    private static int _relayUsers;
    private static int _relayTaskUsers;
    private static bool _stopping;

    internal static int InternalPort => Volatile.Read(ref _internalPort);
    internal static int TaskEditPort => Volatile.Read(ref _editorPort);
    private static int ExternalPort => Volatile.Read(ref _relayOnly) ? 0 : TaskEditPort;
    internal static int BrowserPort => App.Config?.Settings?.IsWebAccessEnabled == true
        ? ServiceRunning ? ExternalPort : InternalPort : 0;
    internal static event Action? StatusChanged;
    internal static event Action? LanAddressChanged;
    internal static string? LanAddress => Volatile.Read(ref _lanAddress);

    internal static bool ServiceRunning => Volatile.Read(ref _helperReady) && HasHelperProcess;
    internal static bool ServiceStarting => !Volatile.Read(ref _helperReady) && HasHelperProcess;

    private static bool HasHelperProcess
    {
        get
        {
            try { return Volatile.Read(ref _proc) is { HasExited: false }; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal static bool HasManagedTaskEdit(int port) => port > 0 && port == TaskEditPort && InternalPort > 0
        && WebServer.RunningPort == InternalPort && ServiceRunning;

    internal static async Task<bool> WaitForManagedTaskEditAsync(int port, CancellationToken ct)
    {
        Task<bool>? started;
        lock (State)
        {
            if (HasManagedTaskEdit(port)) return true;
            started = port == _editorPort ? _helperStarted?.Task : null;
        }
        if (started == null) return false;
        try { return await started.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false) && HasManagedTaskEdit(port); }
        catch (TimeoutException) { return false; }
    }

    internal static OfficialRelayLease UseOfficialRelay() => new();

    internal sealed class OfficialRelayLease : IDisposable
    {
        private bool _usesMain;
        private bool _usesTaskEdit;
        private bool _disposed;

        internal int GetBackendPort(bool taskEdit, CancellationToken ct)
        {
            lock (State)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed || _stopping) return 0;
                if (!_usesMain)
                {
                    _usesMain = true;
                    _relayUsers++;
                }
                if (taskEdit && !_usesTaskEdit)
                {
                    _usesTaskEdit = true;
                    _relayTaskUsers++;
                }

                int port = CurrentBackendPort(taskEdit);
                if (port != 0) return port;
                ApplyCore(App.Config?.Settings);
                return CurrentBackendPort(taskEdit);
            }
        }

        public void Dispose()
        {
            lock (State)
            {
                if (_disposed) return;
                _disposed = true;
                if (!_usesMain) return;
                _relayUsers--;
                if (_usesTaskEdit) _relayTaskUsers--;
                if (_stopping || !_relayOnly) return;
                if (_relayUsers == 0) StopCore();
                else if (_usesTaskEdit && _relayTaskUsers == 0)
                {
                    StopHelper();
                    _editorPort = 0;
                }
            }
        }
    }

    private static int CurrentBackendPort(bool taskEdit)
    {
        if (_internalPort <= 0 || WebServer.RunningPort != _internalPort) return 0;
        if (!taskEdit) return _internalPort;
        return HasHelperProcess ? _editorPort : 0;
    }

    internal static void Apply(AppSettings? settings)
    {
        lock (State)
            if (!_stopping) ApplyCore(settings);
    }

    private static void ApplyCore(AppSettings? settings)
    {
        if (settings?.IsWebAccessEnabled != true)
        {
            if (_relayUsers == 0) StopCore();
            else ApplyRelayCore();
            return;
        }

        try
        {
            int editorPort = settings.WebPort;
            int configuredInternal = settings.WebInternalPort;
            var authentication = new ManagedWebAuthentication(settings.WebPassword, WebServer.EnsureAuthToken());
            bool sameBackend = !_relayOnly && editorPort == _editorPort && _internalPort > 0 &&
                WebServer.RunningPort == _internalPort && (configuredInternal == 0 || configuredInternal == _internalPort);
            if (sameBackend && HasHelperProcess)
            {
                if (UpdateAuthentication(authentication)) return;
                StopHelper();
            }
            if (!sameBackend) StopCore();
            // A different process on this port has no managed credential channel.
            if (editorPort <= 0 || WebServer.IsAnywhereListening(editorPort))
                throw new IOException("网页端口已被其他进程占用，请关闭原网页服务或更换端口");

            int internalPort = sameBackend ? _internalPort
                : configuredInternal > 0 ? configuredInternal : ResolveInternalPort(editorPort);
            if (internalPort <= 0) throw new IOException("找不到可用的回环内部端口");

            if (!sameBackend) WebServer.Apply(internalPort);
            if (WebServer.RunningPort != internalPort) throw new IOException("主程序回环端口绑定失败");
            _editorPort = editorPort;
            _internalPort = internalPort;
            StartService(editorPort, internalPort, authentication, relayOnly: false);
        }
        catch (Exception ex)
        {
            StopFailedHelper(ex.Message, relayOnly: false);
        }
    }

    private static void ApplyRelayCore()
    {
        try
        {
            string token = WebServer.EnsureAuthToken();
            if (!_relayOnly || CurrentBackendPort(taskEdit: false) == 0)
            {
                StopCore();
                int internalPort = FindLoopbackPort();
                if (internalPort <= 0) throw new IOException("找不到可用的回环内部端口");
                WebServer.Apply(internalPort);
                if (WebServer.RunningPort != internalPort) throw new IOException("主程序回环端口绑定失败");
                _internalPort = internalPort;
                _relayOnly = true;
            }
            if (_relayTaskUsers == 0) return;

            var authentication = new ManagedWebAuthentication("", token);
            if (HasHelperProcess && UpdateAuthentication(authentication)) return;
            StopHelper();
            _editorPort = FindLoopbackPort(_internalPort);
            if (_editorPort <= 0) throw new IOException("任务编辑回环端口不可用");
            StartService(_editorPort, _internalPort, authentication, relayOnly: true);
        }
        catch (Exception ex)
        {
            StopFailedHelper(ex.Message, relayOnly: true);
        }
    }

    private static bool UpdateAuthentication(ManagedWebAuthentication authentication)
    {
        if (_authentication != authentication && _authenticationUpdates?.Writer.TryWrite(authentication) != true)
            return false;
        _authentication = authentication;
        return true;
    }

    private static int FindLoopbackPort(int except = 0)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            if (port != except && WebServer.CanBindLoopback(port)) return port;
        }
        return 0;
    }

    internal static void Stop()
    {
        lock (State)
        {
            _stopping = true;
            StopCore();
        }
    }

    private static void StopCore()
    {
        StopHelper();
        _editorPort = 0;
        _internalPort = 0;
        _relayOnly = false;
        WebServer.Stop();
    }

    private static void StopHelper()
    {
        var process = _proc;
        _proc = null;
        if (_helperReady && !_relayOnly)
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _helperReady = false;
        SetLanAddress(null);
        _helperStarted?.TrySetResult(false);
        _helperStarted = null;
        _authenticationUpdates?.Writer.TryComplete();
        _authenticationUpdates = null;
        _authentication = null;
        if (process == null) return;

        try
        {
            if (!process.HasExited && !process.WaitForExit(1200))
            {
                process.Kill(entireProcessTree: false);
                process.WaitForExit(1200);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { process.Dispose(); }
    }

    private static void StopFailedHelper(string reason, bool relayOnly)
    {
        StopHelper();
        if (_internalPort <= 0 || WebServer.RunningPort != _internalPort || !relayOnly && WebServer.IsAnywhereListening(_editorPort))
        {
            StopCore();
            LogBus.Error(relayOnly ? "中转回环未启动" : "网页入口未启动", reason);
        }
        else if (relayOnly)
        {
            _editorPort = 0;
            LogBus.Error("中转任务编辑未启动", reason);
        }
        else
        {
            LogBus.Error("网页外部入口未启动", reason + "。本机仍可打开 http://127.0.0.1:" + _internalPort + "/");
        }
        StatusChanged?.Invoke();
    }

    internal static int ResolveInternalPort(int externalPort) => WebServer.ResolveInternalPort(externalPort);
    internal static string ServiceExePath => Path.Combine(AppIdentity.ExeDir, "SoulLink.TaskEdit.exe");

    private static void StartService(int editorPort, int internalPort, ManagedWebAuthentication authentication, bool relayOnly)
    {
        string exe = ServiceExePath;
        if (!File.Exists(exe)) throw new FileNotFoundException("网页服务程序缺失，请使用完整安装包");
        var info = FileVersionInfo.GetVersionInfo(exe);
        if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) <
            (relayOnly ? RelayOnlyHelperVersion : ManagedHelperVersion))
            throw new InvalidOperationException("网页服务程序版本过低，请使用完整安装包更新");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = AppIdentity.ExeDir,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
        };
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(editorPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--internal-port");
        start.ArgumentList.Add(internalPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--parent-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        if (relayOnly) start.ArgumentList.Add("--relay-only");
        start.Environment["SOULLINK_CONFIG"] = Path.GetFullPath(ConfigStore.ConfigPath);
        start.Environment["SOULLINK_DATA_DIR"] = Path.GetFullPath(AppIdentity.DataDir);
        start.Environment[ManagedWebAuthentication.EnvironmentName] = authentication.Encode();
        var updates = Channel.CreateBounded<ManagedWebAuthentication>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
        var process = Process.Start(start) ?? throw new IOException("无法启动网页服务");
        _proc = process;
        _helperStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _authentication = authentication;
        _authenticationUpdates = updates;
        _ = Task.Run(() => SendAuthenticationAsync(process, updates.Reader));
        _ = Task.Run(() => ReadHelperOutputAsync(process));
        _ = Task.Run(() => MonitorServiceAsync(process));
    }

    private static async Task SendAuthenticationAsync(Process process, ChannelReader<ManagedWebAuthentication> updates)
    {
        try
        {
            using var writer = process.StandardInput;
            await foreach (var authentication in updates.ReadAllAsync().ConfigureAwait(false))
            {
                await writer.WriteLineAsync(authentication.Encode()).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            lock (State)
            {
                if (!ReferenceEquals(_proc, process)) return;
                StopFailedHelper("无法同步更新后的网页鉴权配置", _relayOnly);
            }
        }
    }

    private static async Task ReadHelperOutputAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line != ManagedWebAuthentication.ReadySignal) continue;
                lock (State)
                {
                    if (!ReferenceEquals(_proc, process)) return;
                    if (_helperReady) continue;
                    _helperReady = true;
                    _helperStarted?.TrySetResult(true);
                    if (!_relayOnly)
                    {
                        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                        SetLanAddress(WebServer.PrivateLanAddress(ExternalPort));
                    }
                    if (_relayOnly) LogBus.Ok("中转任务编辑回环已就绪", "仅本机连接");
                    else LogBus.Ok("网页入口已就绪", "http://" + WebServer.LocalIp() + ":" + ExternalPort + "/");
                    StatusChanged?.Invoke();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    private static void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        lock (State)
        {
            if (ServiceRunning && !_relayOnly)
                SetLanAddress(WebServer.PrivateLanAddress(ExternalPort));
        }
    }

    private static void SetLanAddress(string? address)
    {
        if (string.Equals(Interlocked.Exchange(ref _lanAddress, address), address, StringComparison.Ordinal)) return;
        LanAddressChanged?.Invoke();
    }

    private static async Task MonitorServiceAsync(Process process)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { return; }
        lock (State)
        {
            if (!ReferenceEquals(_proc, process)) return;
            int exitCode = process.ExitCode;
            StopFailedHelper("网页服务已退出（退出代码 " + exitCode + "）", _relayOnly);
        }
    }
}
