using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class WebHost
{
    private static readonly object State = new();
    private static readonly Version ManagedHelperVersion = new(1, 0, 13);
    private static Process? _proc;
    private static Channel<ManagedWebAuthentication>? _authenticationUpdates;
    private static ManagedWebAuthentication? _authentication;
    private static bool _helperReady;
    private static int _externalPort;
    private static int _internalPort;

    internal static int InternalPort => Volatile.Read(ref _internalPort);
    internal static int ExternalPort => Volatile.Read(ref _externalPort);
    internal static int BrowserPort => App.Config?.Settings?.IsWebAccessEnabled == true
        ? ServiceRunning ? ExternalPort : InternalPort : 0;
    internal static event Action? StatusChanged;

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

    internal static bool HasManagedTaskEdit(int port) => port == ExternalPort && InternalPort > 0
        && WebServer.RunningPort == InternalPort && ServiceRunning;

    internal static void Apply(AppSettings? settings)
    {
        lock (State)
        {
            if (settings?.IsWebAccessEnabled != true)
            {
                StopCore();
                return;
            }
            int externalPort = settings.WebPort;
            int configuredInternal = settings.WebInternalPort;
            var authentication = new ManagedWebAuthentication(settings.WebPassword, WebServer.EnsureAuthToken());
            bool sameBackend = externalPort == _externalPort && _internalPort > 0
                && WebServer.RunningPort == _internalPort && (configuredInternal == 0 || configuredInternal == _internalPort);
            if (sameBackend && HasHelperProcess)
            {
                if (_authentication == authentication || _authenticationUpdates?.Writer.TryWrite(authentication) == true)
                {
                    _authentication = authentication;
                    return;
                }
                StopHelper();
            }

            if (!sameBackend) StopCore();
            // A different process on this port has no managed credential channel. Do not start a backend it could inherit.
            if (WebServer.IsAnywhereListening(externalPort))
            {
                StopCore();
                LogBus.Error("网页入口未启动", "网页端口已被其他进程占用，请关闭原网页服务或更换端口");
                return;
            }
            int internalPort = sameBackend ? _internalPort
                : configuredInternal > 0 ? configuredInternal : ResolveInternalPort(externalPort);
            if (internalPort <= 0)
            {
                LogBus.Error("网页入口未启动", "找不到可用的回环内部端口");
                return;
            }

            try
            {
                if (!sameBackend) WebServer.Apply(internalPort);
                if (WebServer.RunningPort != internalPort) throw new IOException("主程序回环端口绑定失败");
                _externalPort = externalPort;
                _internalPort = internalPort;
                StartService(externalPort, internalPort, authentication);
            }
            catch (Exception ex)
            {
                DisableExternal(ex.Message);
            }
        }
    }

    internal static void Stop()
    {
        lock (State) StopCore();
    }

    private static void StopCore()
    {
        StopHelper();
        _externalPort = 0;
        _internalPort = 0;
        WebServer.Stop();
    }

    private static void StopHelper()
    {
        var process = _proc;
        _proc = null;
        _helperReady = false;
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

    private static void DisableExternal(string reason)
    {
        StopHelper();
        if (_internalPort <= 0 || WebServer.RunningPort != _internalPort || WebServer.IsAnywhereListening(_externalPort))
        {
            StopCore();
            LogBus.Error("网页入口未启动", reason);
        }
        else
        {
            LogBus.Error("网页外部入口未启动", reason + "。本机仍可打开 http://127.0.0.1:" + _internalPort + "/");
        }
        StatusChanged?.Invoke();
    }

    internal static int ResolveInternalPort(int externalPort) => WebServer.ResolveInternalPort(externalPort);
    internal static string ServiceExePath => Path.Combine(AppIdentity.ExeDir, "SoulLink.TaskEdit.exe");

    private static void StartService(int externalPort, int internalPort, ManagedWebAuthentication authentication)
    {
        string exe = ServiceExePath;
        if (!File.Exists(exe)) throw new FileNotFoundException("网页服务程序缺失，请使用完整安装包");
        var info = FileVersionInfo.GetVersionInfo(exe);
        if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) < ManagedHelperVersion)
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
        start.ArgumentList.Add(externalPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--internal-port");
        start.ArgumentList.Add(internalPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--parent-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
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
                DisableExternal("无法同步更新后的网页鉴权配置");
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
                    _helperReady = true;
                    LogBus.Ok("网页入口已就绪", "http://" + WebServer.LocalIp() + ":" + _externalPort + "/");
                    StatusChanged?.Invoke();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    private static async Task MonitorServiceAsync(Process process)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { return; }
        lock (State)
        {
            if (!ReferenceEquals(_proc, process)) return;
            int exitCode = process.ExitCode;
            DisableExternal("网页服务已退出（退出代码 " + exitCode + "）");
        }
    }
}
