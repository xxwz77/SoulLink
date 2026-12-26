using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink;

[JsonConverter(typeof(JsonStringEnumConverter<CoopClientStartup>))]
internal enum CoopClientStartup { Normal, Minimized, Tray }

// The desktop has its own close behavior and a different default. Do not reuse
// MinimizeToTray here. Only the old standalone startup choice needs migration.
internal sealed record CoopClientWindowSettings(CoopClientStartup Startup, bool CloseToTray)
{
    private static string FileName => Path.Combine(AppIdentity.ConfigDir, "coop-window.json");

    internal static CoopClientWindowSettings Load(bool legacyStartInTray)
    {
        try
        {
            if (File.Exists(FileName) && JsonSerializer.Deserialize<CoopClientWindowSettings>(
                File.ReadAllBytes(FileName)) is { } saved && Enum.IsDefined(saved.Startup)) return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            App.AppendErrorLog("CoopClient.WindowSettings", error);
        }
        return new(legacyStartInTray ? CoopClientStartup.Tray : CoopClientStartup.Normal, false);
    }

    internal void Save()
    {
        Directory.CreateDirectory(AppIdentity.ConfigDir);
        string temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, FileName, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

public partial class App
{
#if COOP_STANDALONE_CLIENT
    internal static bool IsCoopClient => true;
#else
    internal static bool IsCoopClient { get; }
#endif
    private CancellationTokenSource? _coopClientCommands;
    private static object? _coopClientAuthorizedSession;
    internal static bool CoopClientAuthorized => Volatile.Read(ref _coopClientAuthorizedSession) is { } session &&
        ReferenceEquals(session, RemoteLink.CoopOwnerSession);
    internal static void SetCoopClientAuthorizedSession(object? session) => Volatile.Write(ref _coopClientAuthorizedSession, session);

    private void StartCoopClient(string[] args)
    {
        if (args is [ "--online" or "--offline" ] or ["--help"])
        {
            AttachConsole(uint.MaxValue);
            var result = args[0] == "--help"
                ? new IpcResponse { Message = "SoulLink.CoopClient.exe [--online | --offline | --tray]。请在独立客户端已登录的 Windows 会话中执行。" }
                : Ipc.Send(new InvokeRequest { Action = args[0] }, 20000) ??
                    new IpcResponse { ExitCode = 1, Message = "未收到当前会话的联机狗粮客户端回复。请确认客户端已启动并登录。" };
            Console.WriteLine(result.Message);
            Shutdown(result.ExitCode);
            return;
        }
        bool explicitTray = args is ["--tray"];
        if (!explicitTray && args.Length != 0)
        {
            AttachConsole(uint.MaxValue);
            Console.Error.WriteLine("参数无效。请使用 --help 查看用法。");
            Shutdown(2);
            return;
        }
        if (!Ipc.TryAcquire(requireMutex: true))
        {
            if (!explicitTray) Ipc.Send(new InvokeRequest { Show = true }, 5000);
            Shutdown();
            return;
        }
        try
        {
            Config = ConfigStore.Load();
            LobbyApi.LoadFromConfig();
            var currentUser = SessionService.BareName(SessionService.CurrentUser);
            Config.Accounts = Config.Accounts.Where(account => AccountScope.UsesLocalDelivery(account) &&
                string.Equals(SessionService.BareName(account.UserName), currentUser, StringComparison.OrdinalIgnoreCase))
                .Take(1).ToList();
            if (Config.Accounts.Count == 0) Config.Accounts.Add(new Account { UserName = currentUser });
            Config.Settings.OnlyAutomationAccounts = false;
            ThemeManager.Apply();
            RunRecordHost.Start();
            AccountStateCenter.Start(Config);
            // The standalone client imports its signed bundle before restoring cached modules.
            // A stale installation must not start jobs as soon as the account signs in.
            ScheduleRunnerHost.StartOnce(() => Config);
            var settings = CoopClientWindowSettings.Load(Config.Settings.StartInTray);
            bool startInTray = explicitTray || settings.Startup == CoopClientStartup.Tray &&
                RemoteLink.State.SignedIn && ServerEndpoints.IsConfigured;
            var window = new CoopClientWindow(settings, showOnLoginFailure: startInTray && !explicitTray);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            _tray = new TrayIcon("SoulLink 联机狗粮", "打开联机狗粮", includeQuickAction: false);
            _tray.ShowRequested += () => Dispatcher.Invoke(window.OpenWindow);
            _tray.ExitRequested += () => Dispatcher.Invoke(window.RequestExit);
            SessionEnding += (_, e) => { if (!e.Cancel) window.BeginSessionEnd(); };
            if (startInTray) ShowInTrayAtStartup(window);
            else
            {
                if (settings.Startup == CoopClientStartup.Minimized)
                {
                    window.ShowActivated = false;
                    window.WindowState = WindowState.Minimized;
                }
                window.Show();
                window.ShowActivated = true;
            }
            _coopClientCommands = new CancellationTokenSource();
            _ = Ipc.ListenAsync((request, sameUser) => sameUser
                ? Dispatcher.InvokeAsync(() => window.ExecuteCommandAsync(request)).Task.Unwrap()
                : Task.FromResult(new IpcResponse { ExitCode = 1, Message = "请在同一 Windows 会话中执行命令。" }),
                _coopClientCommands.Token);
        }
        catch (Exception error)
        {
            AppendErrorLog("CoopClient.Start", error);
            MessageBox.Show("无法启动联机狗粮独立客户端。请查看应用日志。", "SoulLink 联机狗粮");
            Shutdown(1);
        }
    }

    private void StopCoopClient()
    {
        SetCoopClientAuthorizedSession(null);
        _coopClientCommands?.Cancel();
        _coopClientCommands?.Dispose();
        _tray?.Dispose();
        if (Ipc.Owned == null) return;
        ScheduleRunnerHost.Shutdown();
        AccountStateCenter.Stop();
        DesktopPlugins.Shutdown();
        RemoteLink.Stop();
        RunRecordHost.Shutdown(applicationExit: true);
        TickHub.Stop();
        ApplicationLog.Flush();
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);
}
