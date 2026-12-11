using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed class CoopClientWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBox _lobby = new() { MaxLength = 250 };
    private readonly TextBox _relay = new() { MaxLength = 250 };
    private readonly TextBox _username = new() { MaxLength = 128 };
    private readonly PasswordBox _password = new() { MaxLength = 256 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 4) };
    private readonly DockPanel _layout = new() { Margin = new(22) };
    private readonly StackPanel _login = new() { MaxWidth = 460, Margin = new(0, 14, 0, 0) };
    private readonly WrapPanel _toolbar = new() { Margin = new(0, 8, 0, 6) };
    private readonly ContentControl _room = new();
    private readonly TextBox _betterGiPath = new() { IsReadOnly = true, MinWidth = 250, MaxWidth = 600 };
    private readonly bool _startedInTray;
    private IDisposable? _permissionTick;
    private ISoulLinkDesktopPlugin? _plugin;
    private FrameworkElement? _view;
    private bool _authorized;
    private bool _busy;
    private bool _commandRunning;

    internal CoopClientWindow(bool startedInTray)
    {
        _startedInTray = startedInTray;
        Title = "SoulLink 联机狗粮";
        Width = 1160;
        Height = 800;
        MinWidth = 700;
        MinHeight = 570;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "WindowBackground");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        Content = _layout;

        var header = new TextBlock { Text = Title, FontSize = 26, FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(header, Dock.Top);
        _layout.Children.Add(header);
        DockPanel.SetDock(_toolbar, Dock.Top);
        _layout.Children.Add(_toolbar);
        var pathLabel = new Label { Content = "BetterGI 路径", Target = _betterGiPath };
        _toolbar.Children.Add(pathLabel);
        _toolbar.Children.Add(_betterGiPath);
        _toolbar.Children.Add(Action("选择 BetterGI.exe", BindBetterGiAsync));
        _toolbar.Children.Add(Action("更新狗粮模块", UpdateModuleAsync));
        _toolbar.Children.Add(Action("退出登录", LogoutAsync));
        var startInTray = new CheckBox
        {
            Content = "启动时最小化到托盘", IsChecked = App.Config.Settings.StartInTray,
            VerticalAlignment = VerticalAlignment.Center
        };
        startInTray.SetResourceReference(StyleProperty, "GlassCheckBox");
        startInTray.Click += (_, _) =>
        {
            App.Config.Settings.StartInTray = startInTray.IsChecked == true;
            ConfigStore.Save(App.Config);
        };
        _toolbar.Children.Add(startInTray);
        DockPanel.SetDock(_status, Dock.Top);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _layout.Children.Add(_status);
        _login.Children.Add(Field("联机服务器地址", _lobby));
        _login.Children.Add(Field("SoulLink 中转服务器 HTTPS 地址", _relay));
        _login.Children.Add(Field("SoulLink 账号", _username));
        _login.Children.Add(Field("密码", _password));
        _login.Children.Add(Action("登录", LoginAsync, primary: true));
        _lobby.Text = ServerEndpoints.Base;
        _relay.Text = RemoteLink.State.Endpoint;
        _username.Text = RemoteLink.State.Username;
        var body = new Grid();
        body.Children.Add(_login);
        body.Children.Add(_room);
        _layout.Children.Add(body);
        ShowLogin();
        Loaded += OnLoaded;
        DesktopPlugins.Changed += RefreshModuleView;
    }

    private static FrameworkElement Field(string text, Control field)
    {
        var panel = new StackPanel { Margin = new(0, 0, 0, 10) };
        panel.Children.Add(new Label { Content = text, Target = field, Padding = new(0, 0, 0, 4) });
        panel.Children.Add(field);
        return panel;
    }

    private Button Action(string label, Func<CancellationToken, Task> action, bool primary = false)
    {
        var button = new Button { Content = label, IsDefault = primary, Margin = new(0, 0, 8, 4) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        _permissionTick = TickHub.Register("联机狗粮独立客户端权限", 60, () =>
        {
            if (RemoteLink.State.SignedIn) _ = RunAsync(VerifyAccessAsync);
        });
        if (RemoteLink.State.SignedIn && ServerEndpoints.IsConfigured)
            await RunAsync(async ct =>
            {
                RemoteLink.StartSaved();
                await VerifyAccessAsync(ct);
            });
        if (_login.Visibility == Visibility.Visible)
        {
            if (_startedInTray) OpenWindow();
            (ServerEndpoints.IsConfigured ? (Control)_username : _lobby).Focus();
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        _busy = true;
        _login.IsEnabled = _toolbar.IsEnabled = false;
        try { await operation(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (!_lifetime.IsCancellationRequested)
        {
            AppendError(error);
            _status.Text = error is ArgumentException or InvalidOperationException
                ? error.Message : "操作未完成，请检查网络连接或本机配置。";
        }
        finally
        {
            _busy = false;
            _login.IsEnabled = _toolbar.IsEnabled = true;
        }
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        var lobby = ServerEndpoints.NormalizeBase(_lobby.Text);
        if (!Uri.TryCreate(lobby, UriKind.Absolute, out var lobbyUri) || lobbyUri.Scheme is not ("http" or "https") ||
            lobbyUri.AbsolutePath != "/" || lobbyUri.UserInfo.Length > 0 || lobbyUri.Query.Length > 0 || lobbyUri.Fragment.Length > 0)
            throw new ArgumentException("请输入联机服务器地址，可包含端口。");
        var relay = RemoteLink.ParseEndpoint(_relay.Text);
        if (string.IsNullOrWhiteSpace(_username.Text) || _password.Password.Length == 0)
            throw new ArgumentException("请输入 SoulLink 账号和密码。");
        _status.Text = "正在登录并核验联机权限…";
        var reply = await RemoteLink.LoginAsync(relay, _username.Text.Trim(), _password.Password, ct);
        _password.Clear();
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "登录失败。");
        App.Config.Settings.ServerBaseUrl = lobby;
        ConfigStore.Save(App.Config);
        LobbyApi.LoadFromConfig();
        await VerifyAccessAsync(ct);
    }

    private async Task VerifyAccessAsync(CancellationToken ct)
    {
        if (RemoteLink.CoopOwnerSession == null)
        {
            ShowLogin();
            _status.Text = "请登录 SoulLink 账号。";
            return;
        }
        var result = await RemoteLink.CheckCoopAccessAsync(CoopPresenceAccess.RoomId, ct);
        if (result != HttpStatusCode.OK)
        {
            ShowLogin();
            _status.Text = result switch
            {
                HttpStatusCode.Forbidden => "当前账号没有联机狗粮使用权限。",
                HttpStatusCode.Unauthorized => "登录已失效，请重新登录。",
                _ => "联机服务暂时不可用。"
            };
            return;
        }
        _authorized = true;
        App.CoopClientAuthorized = true;
        _login.Visibility = Visibility.Collapsed;
        _toolbar.Visibility = Visibility.Visible;
        _room.Visibility = Visibility.Visible;
        _status.Text = $"已登录 {RemoteLink.State.Username}";
        if (App.Config.Accounts.SingleOrDefault() is { } account)
            _betterGiPath.Text = BgiPathResolver.GetBoundPath(account.UserName);
        if (DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId) == null)
            await PrepareModuleAsync(ct, update: false);
        RefreshModuleView();
    }

    private async Task PrepareModuleAsync(CancellationToken ct, bool update)
    {
        var id = DesktopPlugins.CoopDogfoodId;
        var module = (await DesktopPlugins.ListAsync(ct)).Single(row => row.Id == id);
        if (module.InstalledVersion == null || update && module.Version != module.InstalledVersion)
        {
            _status.Text = "正在下载并验证联机狗粮模块…";
            await DesktopPlugins.ApplyAsync(id, module.InstalledVersion == null
                ? DesktopPluginAction.Download : DesktopPluginAction.Update, ct);
        }
        if (DesktopPlugins.GetActive(id) == null)
            await DesktopPlugins.ApplyAsync(id, DesktopPluginAction.Enable, ct);
        _status.Text = $"已登录 {RemoteLink.State.Username}";
    }

    private async Task UpdateModuleAsync(CancellationToken ct)
    {
        if (!_authorized) return;
        await PrepareModuleAsync(ct, update: true);
        RefreshModuleView();
    }

    private Task BindBetterGiAsync(CancellationToken ct)
    {
        if (!_authorized || App.Config.Accounts.SingleOrDefault() is not { } account)
            throw new InvalidOperationException("无法确认当前 Windows 会话。");
        var dialog = new OpenFileDialog { Title = "选择当前会话的 BetterGI.exe", Filter = "BetterGI|BetterGI.exe" };
        if (File.Exists(_betterGiPath.Text)) dialog.InitialDirectory = Path.GetDirectoryName(_betterGiPath.Text);
        if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(dialog.FileName, out var executable) || !File.Exists(executable) ||
            BgiPathResolver.HasSharedBoundDirectory(account.UserName, executable))
            throw new InvalidOperationException("请选择该会话独立使用的 BetterGI.exe。");
        BgiPathResolver.Pin(account.UserName, executable);
        ConfigStore.Save(App.Config);
        _betterGiPath.Text = executable;
        App.NotifySettingsChanged();
        DetachModuleView();
        RefreshModuleView();
        _status.Text = $"已绑定 {account.UserName} 的 BetterGI。";
        return Task.CompletedTask;
    }

    private async Task LogoutAsync(CancellationToken ct)
    {
        ShowLogin();
        ct.ThrowIfCancellationRequested();
        await RemoteLink.LogOutAsync();
        _status.Text = "已退出登录。";
    }

    private void ShowLogin()
    {
        _authorized = false;
        App.CoopClientAuthorized = false;
        DetachModuleView();
        _toolbar.Visibility = Visibility.Collapsed;
        _room.Visibility = Visibility.Collapsed;
        _login.Visibility = Visibility.Visible;
    }

    internal async Task<IpcResponse> ExecuteCommandAsync(InvokeRequest request)
    {
        if (request.Show)
        {
            OpenWindow();
            return new IpcResponse { Ok = true };
        }

        if (request.Action is not ("--online" or "--offline"))
            return new IpcResponse { ExitCode = 2, Message = "只支持 --online 和 --offline。" };
        if (!_authorized || _plugin == null || RemoteLink.CoopOwnerSession == null)
            return new IpcResponse { ExitCode = 1, Message = "请先登录并等待联机狗粮模块就绪。" };
        if (_busy || _commandRunning)
            return new IpcResponse { ExitCode = 1, Message = "客户端正在处理操作，请稍后重试。" };
        if (App.Config.Accounts.SingleOrDefault() is not { } account ||
            LobbyPage.ResolveCoopWaitRoomAccess() is not CoopPresenceAccess access)
            return new IpcResponse { ExitCode = 1, Message = "当前 Windows 会话尚未配置。" };

        var seats = access.AuthorizedSeats().Where(item =>
            access.ReadRoleSettings(item.Selection)?.LocalAccountId == account.Id).Take(2).ToArray();
        if (seats.Length != 1 || !access.HasUniqueSessionBinding(seats[0].Selection))
            return new IpcResponse { ExitCode = 1, Message = "请先为当前会话绑定唯一的联机角色。" };

        var seat = seats[0].Selection;
        bool online = request.Action == "--online";
        string operation = online ? "命令上线" : "命令下线";
        bool Allowed() => App.CoopClientAuthorized && RemoteLink.CoopOwnerSession != null && access.IsAuthorized(seat);
        _commandRunning = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        bool confirmed = false;
        string message;
        try
        {
            confirmed = online
                ? await access.JoinOnlineAsync(seat, Guid.NewGuid(), Allowed, timeout.Token) == CoopWriteOutcome.Confirmed
                : await access.OfflineFromCommandAsync(seat, Allowed, timeout.Token);
            message = confirmed ? online ? "已上线。" : "已下线。" : $"{operation}未获确认，请查看房间状态。";
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            message = $"{operation}在时限内未获确认，请查看房间状态。";
        }
        catch (Exception error)
        {
            AppendError(error);
            message = $"{operation}失败，请查看联机日志。";
        }
        finally { _commandRunning = false; }

        _status.Text = message;
        CoopModuleActivity.Write(account.Id, seat.Seat, operation, message);
        return new IpcResponse { Ok = confirmed, ExitCode = confirmed ? 0 : 1, Message = message };
    }

    internal void OpenWindow()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void RefreshModuleView()
    {
        if (!_authorized || _lifetime.IsCancellationRequested) return;
        var module = DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId);
        if (ReferenceEquals(_plugin, module)) return;
        DetachModuleView();
        if (module == null) return;
        _view = DesktopPlugins.CreateModuleView(module);
        _plugin = module;
        _room.Content = _view;
        module.SetLobbyViewActive(_view, true);
    }

    private void DetachModuleView()
    {
        if (_view != null) _plugin?.SetLobbyViewActive(_view, false);
        _room.Content = null;
        _plugin = null;
        _view = null;
    }

    private static void AppendError(Exception error) =>
        ApplicationLog.Write("app", "feature=coop_client error=" + error.GetType().Name);

    protected override void OnClosing(CancelEventArgs e)
    {
        _lifetime.Cancel();
        _permissionTick?.Dispose();
        DesktopPlugins.Changed -= RefreshModuleView;
        DetachModuleView();
        base.OnClosing(e);
    }
}
