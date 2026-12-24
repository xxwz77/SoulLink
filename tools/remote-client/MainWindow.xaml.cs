using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace SoulLink.RemoteClient;

public partial class MainWindow : Window
{
    private const string ViewerAddress = "https://remote-client.soullink.invalid/viewer";
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DiscoveryDelay = TimeSpan.FromMilliseconds(1500);
    private readonly CancellationTokenSource _window = new();
    private readonly ClientSettings _settings = ClientSettings.Load();
    private readonly RemoteKeyboardCapture _keyboard;
    private RemoteConnections? _connection;
    private CancellationTokenSource? _query;
    private Playback? _playback;
    private TaskCompletionSource? _stopping;
    private bool _viewerReady;
    private bool _loading;
    private bool _closing;
    private bool _closed;
    private bool _restoringSettings;
    private bool _restoredPassword;
    private bool _inputCaptured;
    private readonly Dictionary<Key, string> _heldKeys = [];
    private string _fieldRoute = "lan";
    private long _generation;
    private enum InputKind { Ordered, RelativeMove, AbsoluteMove }
    private readonly record struct InputCommand(string Json, InputKind Kind = InputKind.Ordered, int Dx = 0, int Dy = 0);

    private sealed class Playback(long generation, RemoteConnections connection, RemoteSession session)
    {
        internal long Generation { get; } = generation;
        internal RemoteConnections Connection { get; } = connection;
        internal RemoteSession Session { get; } = session;
        internal CancellationTokenSource Life { get; } = new();
        internal System.Threading.Timer? Timer { get; set; }
        internal long Deadline { get; set; }
        internal bool Background { get; set; }
        internal string TimeoutMessage { get; set; } = "60 秒无键鼠操作，已断开。";
        internal Channel<InputCommand> Input { get; } = Channel.CreateBounded<InputCommand>(64);
        internal Task Movement { get; set; } = Task.CompletedTask;
        internal Task Video { get; set; } = Task.CompletedTask;
        internal Channel<bool> FrameReceipts { get; } = Channel.CreateBounded<bool>(4);
        internal bool Displayed { get; set; }
    }

    public MainWindow()
    {
        _keyboard = new RemoteKeyboardCapture(ForwardKey);
        InitializeComponent();
        InitializeAppearance();
        _fieldRoute = _settings.Route is "tunnel" or "account" ? _settings.Route : "lan";
        Routes.SelectedIndex = _fieldRoute == "tunnel" ? 1 : _fieldRoute == "account" ? 2 : 0;
        LoadSettingsFields(_fieldRoute);
        SetMenu(_settings.MenuOpen, persist: false);
        InputMode.SelectedIndex = _settings.GameMode ? 1 : 0;
        RestoreModeHelp();
        InputMode.SelectionChanged += InputMode_SelectionChanged;
        Loaded += InitializeViewer;
        Loaded += (_, _) => ScheduleSessionDiscovery();
        Closing += Window_Closing;
        Deactivated += (_, _) => UpdateWindowTimeout();
        Activated += (_, _) => UpdateWindowTimeout();
        StateChanged += (_, _) => UpdateWindowTimeout();
        PreviewMouseMove += (_, _) => NoteActivity();
        PreviewKeyDown += (_, _) => NoteActivity();
        Address.TextChanged += SettingsDestinationChanged;
        Username.TextChanged += SettingsDestinationChanged;
        Password.PasswordChanged += (_, _) =>
        {
            if (_restoringSettings) return;
            _restoredPassword = false;
            ScheduleSessionDiscovery();
        };
        Routes.SelectionChanged += RouteChanged;
    }

    private async void InitializeViewer(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeViewer;
        try
        {
            string userData = Path.Combine(ClientSettings.DirectoryPath, "WebView");
            var environment = await CoreWebView2Environment.CreateAsync(null, userData);
            if (_closing) return;
            Viewer.DefaultBackgroundColor = System.Drawing.Color.FromArgb(16, 16, 26);
            await Viewer.EnsureCoreWebView2Async(environment);
            if (_closing) return;
            var core = Viewer.CoreWebView2;
            using var embedded = typeof(MainWindow).Assembly.GetManifestResourceStream("SoulLink.RemoteClient.viewer.html")
                ?? throw new InvalidOperationException("播放器资源缺失。");
            using var buffer = new MemoryStream();
            embedded.CopyTo(buffer);
            byte[] page = buffer.ToArray();
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.AddWebResourceRequestedFilter("https://remote-client.soullink.invalid/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                bool match = args.Request.Uri == ViewerAddress;
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(match ? page : [], writable: false),
                    match ? 200 : 404, match ? "OK" : "Not Found",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != ViewerAddress;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.WebMessageReceived += ViewerMessage;
            core.ProcessFailed += async (_, _) =>
            {
                _viewerReady = false;
                await StopAsync("播放器已停止，请重新打开客户端。");
                Status.Text = "播放器已停止，请重新打开客户端。";
                RefreshButtons();
            };
            core.Navigate(ViewerAddress);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Status.Text = "本机缺少 Microsoft Edge WebView2 Runtime。安装后重新打开即可。";
        }
        catch (Exception)
        {
            if (!_closing) Status.Text = "无法初始化播放器，请检查 WebView2 Runtime。";
        }
    }

    private string Route => (Routes.SelectedItem as ComboBoxItem)?.Tag as string ?? "lan";

    private void SaveSettingsFields()
    {
        var profile = _settings.ForRoute(_fieldRoute);
        string address = Address.Text.Trim();
        if (Uri.TryCreate(address, UriKind.Absolute, out var parsed) && parsed.UserInfo.Length > 0)
            address = "";
        string username = Username.Text.Trim();
        if (!string.Equals(profile.Address, address, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(profile.Username, username, StringComparison.OrdinalIgnoreCase))
            profile.Device = profile.Session = "";
        profile.Address = address;
        profile.Username = username;
        string password = RememberPassword.IsChecked == true ? Password.Password : "";
        if (!string.Equals(profile.ReadPassword(), password, StringComparison.Ordinal)) profile.StorePassword(password);
        _settings.Save();
    }

    private void LoadSettingsFields(string route)
    {
        _restoringSettings = true;
        AccountFields.Visibility = route == "account" ? Visibility.Visible : Visibility.Collapsed;
        AddressLabel.Content = route == "account" ? "SoulLink 服务器 HTTPS 地址" : "电脑地址";
        PasswordLabel.Content = route == "account" ? "账号密码" : "网页远控口令";
        PasswordHelp.Text = route == "account" ? "输入 SoulLink 账号的登录密码。" : "填写目标电脑设置的网页远控口令。";
        System.Windows.Automation.AutomationProperties.SetName(Password, (string)PasswordLabel.Content);
        var profile = _settings.ForRoute(route);
        Address.Text = profile.Address;
        Username.Text = profile.Username;
        Password.Password = profile.ReadPassword();
        _restoredPassword = Password.Password.Length > 0;
        RememberPassword.IsChecked = _restoredPassword;
        _restoringSettings = false;
    }

    private void SettingsDestinationChanged(object sender, TextChangedEventArgs e)
    {
        if (_restoringSettings) return;
        if (_restoredPassword || _connection != null || _loading)
        {
            _restoredPassword = false;
            _restoringSettings = true;
            Password.Clear();
            _restoringSettings = false;
        }
        ScheduleSessionDiscovery();
    }

    private void RememberPassword_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_restoringSettings) return;
        _settings.ForRoute(_fieldRoute).ProtectedPassword = "";
        _settings.Save();
    }

    private void SetMenu(bool open, bool persist = true)
    {
        MenuPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MenuToggle.Content = open ? "收起菜单" : "连接菜单";
        PositionConnectionOverlay();
        StatusBadge.Visibility = open || _playback is not { Displayed: true, Session.CanControl: true }
            ? Visibility.Visible : Visibility.Collapsed;
        if (open && _playback is { } play)
            ReleaseKeyboard(play, releaseViewer: true);
        if (persist)
        {
            _settings.MenuOpen = open;
            SaveSettingsFields();
        }
    }

    private void MenuToggle_Click(object sender, RoutedEventArgs e)
        => SetMenu(MenuPanel.Visibility != Visibility.Visible);

    internal void ActivateExisting()
    {
        if (_closing) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
    }

    private void RestoreModeHelp()
    {
        ModeToggle.Content = _settings.GameMode ? "游戏模式 · 切换" : "桌面模式 · 切换";
        ModeHelp.Text = _settings.GameMode
            ? "使用相对位移，点击画面捕获。按 Ctrl + Alt + Shift + Z 释放。"
            : "鼠标可自由离开窗口，点击画面后键盘输入发送到远端。";
    }

    private void ModeToggle_Click(object sender, RoutedEventArgs e)
        => InputMode.SelectedIndex = _settings.GameMode ? 0 : 1;

    private void InputMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _settings.GameMode = InputMode.SelectedIndex == 1;
        _settings.Save();
        RestoreModeHelp();
        if (_playback is not { } play) return;
        ReleaseKeyboard(play, releaseViewer: true);
        SendToViewer(new { type = "mode", generation = play.Generation, game = _settings.GameMode });
    }

    private static string? RemoteKeyName(Key key)
    {
        if (key is >= Key.A and <= Key.Z || key is >= Key.F1 and <= Key.F24) return key.ToString();
        if (key is >= Key.D0 and <= Key.D9) return (key - Key.D0).ToString();
        if (key is >= Key.NumPad0 and <= Key.NumPad9) return "Numpad" + (key - Key.NumPad0);
        return key switch
        {
            Key.Escape => "Esc", Key.Space => "Space", Key.Return => "Enter", Key.Back => "Backspace",
            Key.Tab => "Tab", Key.Capital => "CapsLock", Key.NumLock => "NumLock", Key.Scroll => "ScrollLock",
            Key.Pause => "Pause", Key.PrintScreen => "PrintScreen", Key.Insert => "Insert", Key.Delete => "Delete",
            Key.Home => "Home", Key.End => "End", Key.Prior => "PageUp", Key.Next => "PageDown",
            Key.Up => "Up", Key.Down => "Down", Key.Left => "Left", Key.Right => "Right", Key.Apps => "Apps",
            Key.LeftCtrl or Key.RightCtrl => "Ctrl", Key.LeftShift or Key.RightShift => "Shift",
            Key.LeftAlt or Key.RightAlt => "Alt", Key.LWin or Key.RWin => "Win",
            Key.OemMinus => "-", Key.OemPlus => "=", Key.OemComma => ",", Key.OemPeriod => ".",
            Key.OemQuestion => "/", Key.OemPipe => "\\", Key.OemQuotes => "'", Key.OemSemicolon => ";",
            Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]", Key.OemTilde => "`",
            Key.Divide => "NumpadDivide", Key.Multiply => "NumpadMultiply", Key.Subtract => "NumpadSubtract",
            Key.Add => "NumpadAdd", Key.Decimal => "NumpadDecimal",
            _ => null
        };
    }

    private bool ForwardKey(int virtualKey, bool down)
    {
        if (!_inputCaptured || !IsActive || _playback is not { Displayed: true } play || !play.Session.CanControl)
            return false;
        Key key = KeyInterop.KeyFromVirtualKey(virtualKey);
        if (RemoteKeyName(key) is not { } name) return false;
        NoteActivity();
        if (down && key is Key.Z or Key.M && _heldKeys.ContainsValue("Ctrl") &&
            _heldKeys.ContainsValue("Alt") && _heldKeys.ContainsValue("Shift"))
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_playback, play) || !_inputCaptured) return;
                if (key == Key.M) InputMode.SelectedIndex = _settings.GameMode ? 0 : 1;
                else ReleaseKeyboard(play, releaseViewer: true);
            });
            return true;
        }
        bool queued = true;
        if (down)
        {
            if (_heldKeys.ContainsKey(key)) return true;
            bool duplicate = _heldKeys.ContainsValue(name);
            _heldKeys[key] = name;
            if (!duplicate) queued = QueueKey(play, "keydown", name);
        }
        else if (_heldKeys.Remove(key) && !_heldKeys.ContainsValue(name))
            queued = QueueKey(play, "keyup", name);
        if (!queued) _ = Dispatcher.BeginInvoke(() => _ = StopAsync("远端输入通道停止，已断开。"));
        return true;
    }

    private static bool QueueKey(Playback play, string action, string key)
        => play.Input.Writer.TryWrite(new(JsonSerializer.Serialize(new { action, key, x = -1, y = -1 })));

    private void ReleaseKeyboard(Playback play, bool releaseViewer)
    {
        bool wasCaptured = _inputCaptured;
        _inputCaptured = false;
        _keyboard.Dispose();
        _heldKeys.Clear();
        if (wasCaptured && !play.Input.Writer.TryWrite(new("""{"action":"releaseall","x":-1,"y":-1}""")))
            _ = StopAsync("远端输入通道停止，已断开。");
        if (releaseViewer) SendToViewer(new { type = "releaseCapture", generation = play.Generation });
    }

    private void RouteChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveSettingsFields();
        _settings.Route = _fieldRoute = Route;
        LoadSettingsFields(_fieldRoute);
        _settings.Save();
        ScheduleSessionDiscovery();
    }

    private void ScheduleSessionDiscovery()
    {
        if (_closing) return;
        _query?.Cancel();
        _loading = false;
        if (_playback != null) _ = StopAsync("连接信息已更改。");
        Devices.ItemsSource = null;
        Sessions.ItemsSource = null;
        string route = Route;
        string address = Address.Text.Trim();
        string username = Username.Text.Trim();
        string password = Password.Password;
        bool account = route == "account";
        if (RemoteConnections.ParseEndpoint(address, account) is not { } endpoint)
            Status.Text = account ? "请填写 SoulLink 服务器 HTTPS 地址。" : "请填写电脑地址。";
        else if (account && (username.Length == 0 || password.Length == 0))
            Status.Text = "请填写 SoulLink 账号和密码。";
        else if (!endpoint.IsLoopback && password.Length == 0)
            Status.Text = "请填写目标电脑的网页远控口令。";
        else
        {
            Status.Text = "即将自动获取电脑和会话…";
            _ = DiscoverSessionsAsync(BeginQuery(), route, address, username, password);
        }
        RefreshButtons();
    }

    private async Task DiscoverSessionsAsync(CancellationTokenSource query, string route, string address,
        string username, string password)
    {
        _loading = true;
        try
        {
            await Task.Delay(DiscoveryDelay, query.Token);
            if (_stopping is { } stopping) await stopping.Task.WaitAsync(query.Token);
            query.Token.ThrowIfCancellationRequested();
            SaveSettingsFields();
            Status.Text = "正在获取电脑和会话…";
            _connection?.Dispose();
            _connection = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(query.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var connection = await RemoteConnections.OpenAsync(route, address, username, password, timeout.Token);
            if (query.IsCancellationRequested)
            {
                connection.Dispose();
                return;
            }
            _connection = connection;
            var devices = await connection.DevicesAsync(timeout.Token);
            if (query.IsCancellationRequested || !ReferenceEquals(_connection, connection)) return;
            _loading = false;
            Devices.ItemsSource = devices.Where(device => device.Online).ToArray();
            if (Devices.Items.Count > 0)
                Devices.SelectedItem = Devices.Items.OfType<RemoteDevice>()
                    .FirstOrDefault(device => device.Id == _settings.ForRoute(_fieldRoute).Device) ?? Devices.Items[0];
            else Status.Text = "当前没有在线电脑。";
        }
        catch (RemoteLoginException error)
        {
            if (!query.IsCancellationRequested)
            {
                Status.Text = error.Message;
            }
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidOperationException or IOException or JsonException)
        {
            if (!query.IsCancellationRequested) Status.Text = "无法获取电脑列表，请核对地址和登录信息。";
        }
        catch (OperationCanceledException) when (!query.IsCancellationRequested) { Status.Text = "获取电脑超时。"; }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_query, query)) _loading = false;
            EndQuery(query);
            RefreshButtons();
        }
    }

    private async void Devices_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Devices.SelectedItem is not RemoteDevice device || _connection is not { } connection) return;
        var query = BeginQuery();
        try
        {
            await StopAsync("正在切换电脑…");
            Sessions.ItemsSource = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(query.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var sessions = await connection.SessionsAsync(device, timeout.Token);
            if (query.IsCancellationRequested || !ReferenceEquals(_connection, connection)) return;
            Sessions.ItemsSource = sessions.Where(session => session.Online && session.CanLive).ToArray();
            var profile = _settings.ForRoute(_fieldRoute);
            if (Sessions.Items.Count > 0)
                Sessions.SelectedItem = Sessions.Items.OfType<RemoteSession>()
                    .FirstOrDefault(session => session.DeviceId == profile.Device && session.Id == profile.Session) ?? Sessions.Items[0];
            Status.Text = Sessions.Items.Count > 0 ? "选择会话后点击连接。" : "当前没有可查看的会话。";
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidOperationException or IOException or JsonException)
        {
            if (!query.IsCancellationRequested) Status.Text = "无法获取该电脑的会话。";
        }
        catch (OperationCanceledException) when (!query.IsCancellationRequested) { Status.Text = "获取会话超时。"; }
        catch (OperationCanceledException) { }
        finally
        {
            EndQuery(query);
            RefreshButtons();
        }
    }

    private CancellationTokenSource BeginQuery()
    {
        _query?.Cancel();
        return _query = CancellationTokenSource.CreateLinkedTokenSource(_window.Token);
    }

    private void EndQuery(CancellationTokenSource query)
    {
        if (ReferenceEquals(_query, query)) _query = null;
        query.Dispose();
    }

    private async void Sessions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sessions.SelectedItem is not RemoteSession session)
        {
            RefreshButtons();
            return;
        }
        var profile = _settings.ForRoute(_fieldRoute);
        profile.Device = session.DeviceId;
        profile.Session = session.Id;
        _settings.Save();
        bool switching = _playback != null;
        if (switching) await StopAsync("已结束上一个会话。");
        RefreshButtons();
        if (switching && IsActive && WindowState != WindowState.Minimized && Sessions.SelectedItem is RemoteSession)
            StartPlayback();
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => StartPlayback();
    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await StopAsync("已断开。");

    private void StartPlayback()
    {
        if (_closing || _loading || _stopping != null || !_viewerReady || !IsActive || WindowState == WindowState.Minimized ||
            _playback != null || _connection is not { } connection || Sessions.SelectedItem is not RemoteSession session)
            return;
        var play = new Playback(++_generation, connection, session);
        _playback = play;
        Status.Text = $"正在连接 {session.Label}…";
        DisconnectedSurface.Visibility = Visibility.Collapsed;
        SetMenu(false, persist: false);
        SendToViewer(new { type = "start", generation = play.Generation, control = session.CanControl, game = _settings.GameMode });
        NoteActivity();
        play.Timer = new System.Threading.Timer(_ =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => CheckTimeout(play));
        }, null, IdleTimeout, Timeout.InfiniteTimeSpan);
        play.Movement = PumpInputAsync(play);
        play.Video = PumpVideoAsync(play);
        Viewer.Focus();
        RefreshButtons();
    }

    private void NoteActivity()
    {
        if (_playback is { Background: false } play && IsActive && WindowState != WindowState.Minimized)
            play.Deadline = Environment.TickCount64 + (long)IdleTimeout.TotalMilliseconds;
    }

    private void UpdateWindowTimeout()
    {
        if (_playback is not { } play) return;
        bool minimized = WindowState == WindowState.Minimized;
        bool background = minimized || !IsActive;
        if (background != play.Background)
        {
            play.Background = background;
            play.Deadline = Environment.TickCount64 + (long)IdleTimeout.TotalMilliseconds;
            play.Timer?.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
            if (background)
            {
                ReleaseKeyboard(play, releaseViewer: true);
                play.FrameReceipts.Writer.TryWrite(false);
            }
        }
        play.TimeoutMessage = minimized ? "窗口最小化 60 秒，已断开。"
            : background ? "窗口失去焦点 60 秒，已断开。" : "60 秒无键鼠操作，已断开。";
    }

    private void CheckTimeout(Playback play)
    {
        if (!ReferenceEquals(_playback, play)) return;
        long remaining = play.Deadline - Environment.TickCount64;
        if (remaining <= 0) _ = StopAsync(play.TimeoutMessage);
        else play.Timer?.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
    }

    private async Task PumpVideoAsync(Playback play)
    {
        string? problem = null;
        var life = play.Life.Token;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(life);
            handshake.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await play.Connection.StreamAsync(play.Session, handshake.Token);
            if (!response.IsSuccessStatusCode)
            {
                problem = $"无法打开远程画面（HTTP {(int)response.StatusCode}）。";
                return;
            }
            using var stream = await response.Content.ReadAsStreamAsync(life);
            handshake.CancelAfter(Timeout.InfiniteTimeSpan);
            var prefix = new byte[4];
            int pending = 0;
            bool needKey = false;
            while (!life.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                while (play.FrameReceipts.Reader.TryRead(out bool receipt))
                    if (receipt && pending > 0) pending--;
                if (pending == 2 && !play.Background)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    if (!await play.FrameReceipts.Reader.ReadAsync(timeout.Token)) continue;
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    pending--;
                }
                await stream.ReadExactlyAsync(prefix, timeout.Token);
                int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
                if (length is < 2 or > 8_388_608) throw new InvalidDataException("Unsupported video framing.");
                var bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, timeout.Token);
                if (!ReferenceEquals(_playback, play)) return;
                if (Environment.TickCount64 >= play.Deadline)
                {
                    _ = StopAsync(play.TimeoutMessage);
                    return;
                }
                if (pending == 2)
                {
                    needKey = true;
                    continue;
                }
                if (needKey && !ContainsH264KeyFrame(bytes)) continue;
                needKey = false;
                pending++;
                SendToViewer(new { type = "frame", generation = play.Generation, payload = Convert.ToBase64String(bytes) });
            }
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested) { }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            problem = "远程画面超时，已断开。";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException)
        {
            problem = "远程视频中断或格式不兼容。";
        }
        finally
        {
            if (problem != null && ReferenceEquals(_playback, play))
                _ = Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (ReferenceEquals(_playback, play)) await StopAsync(problem);
                }));
        }
    }

    private static bool ContainsH264KeyFrame(ReadOnlySpan<byte> packet)
    {
        for (int index = 3; index < packet.Length; index++)
            if ((packet[index] & 31) == 5 && packet[index - 1] == 1 && packet[index - 2] == 0 && packet[index - 3] == 0)
                return true;
        return false;
    }

    private async Task PumpInputAsync(Playback play)
    {
        try
        {
            var reader = play.Input.Reader;
            await foreach (InputCommand command in reader.ReadAllAsync(play.Life.Token).ConfigureAwait(false))
            {
                string body = command.Json;
                if (command.Kind == InputKind.RelativeMove)
                {
                    int dx = command.Dx, dy = command.Dy;
                    while (reader.TryPeek(out var next) && next.Kind == InputKind.RelativeMove && reader.TryRead(out next))
                    {
                        dx += next.Dx;
                        dy += next.Dy;
                    }
                    body = JsonSerializer.Serialize(new { action = "moverel", x = -1, y = -1, dx, dy });
                }
                else if (command.Kind == InputKind.AbsoluteMove)
                {
                    while (reader.TryPeek(out var next) && next.Kind == InputKind.AbsoluteMove && reader.TryRead(out next))
                        body = next.Json;
                }
                var cursor = await play.Connection.SendInputAsync(play.Session, body, play.Life.Token).ConfigureAwait(false);
                if (cursor != null && !Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (_settings.GameMode && ReferenceEquals(_playback, play))
                            SendToViewer(new { type = "cursor", generation = play.Generation, payload = cursor });
                    }, System.Windows.Threading.DispatcherPriority.Background, play.Life.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            play.Input.Writer.TryComplete();
        }
    }

    private Task StopAsync(string reason)
    {
        var play = _playback;
        if (play == null) return _stopping?.Task ?? Task.CompletedTask;
        _playback = null;
        _inputCaptured = false;
        _keyboard.Dispose();
        _heldKeys.Clear();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopping = completion;
        play.Timer?.Dispose();
        play.Life.Cancel();
        play.Input.Writer.TryComplete();
        SendToViewer(new { type = "stop", generation = play.Generation });
        Status.Text = reason;
        DisconnectedSurface.Visibility = Visibility.Visible;
        StatusBadge.Visibility = Visibility.Visible;
        RefreshButtons();
        _ = FinishStopAsync(play, completion);
        return completion.Task;
    }

    private async Task FinishStopAsync(Playback play, TaskCompletionSource completion)
    {
        try
        {
            try { await play.Movement.WaitAsync(TimeSpan.FromMilliseconds(350)); }
            catch (TimeoutException) { }
            if (play.Session.CanControl)
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await play.Connection.SendInputAsync(play.Session, """{"action":"releaseall"}""", release.Token);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { }
        finally
        {
            try { await play.Video; }
            finally
            {
                play.Life.Dispose();
                _stopping = null;
                completion.TrySetResult();
                RefreshButtons();
            }
        }
    }

    private void SendToViewer(object message)
    {
        if (Viewer.CoreWebView2 is { } core)
        {
            try { core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
            catch (InvalidOperationException) { }
        }
    }

    private async void ViewerMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != ViewerAddress || e.WebMessageAsJson.Length > 4096 || _closing) return;
        using var document = JsonDocument.Parse(e.WebMessageAsJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var type)) return;
        string? kind = type.GetString();
        if (kind == "ready")
        {
            _viewerReady = root.TryGetProperty("h264", out var support) && support.ValueKind == JsonValueKind.True;
            if (!_viewerReady) Status.Text = "当前 WebView2 无法解码 H.264。";
            RefreshButtons();
            return;
        }
        if (_playback is not { } play || !root.TryGetProperty("generation", out var value) ||
            !value.TryGetInt64(out long generation) || generation != play.Generation) return;
        if (kind == "received") play.FrameReceipts.Writer.TryWrite(true);
        if (kind == "captureChanged")
        {
            if (IsActive && play.Session.CanControl && root.TryGetProperty("payload", out var capturing)
                && capturing.ValueKind == JsonValueKind.True && MenuPanel.Visibility != Visibility.Visible)
            {
                _inputCaptured = _keyboard.Start(new WindowInteropHelper(this).Handle);
                if (!_inputCaptured)
                {
                    SendToViewer(new { type = "releaseCapture", generation = play.Generation });
                    Status.Text = "无法捕获键盘，请重新点击画面。";
                    StatusBadge.Visibility = Visibility.Visible;
                }
            }
            else ReleaseKeyboard(play, releaseViewer: MenuPanel.Visibility == Visibility.Visible);
        }
        if (kind == "firstFrame" && !play.Displayed)
        {
            play.Displayed = true;
            DisconnectedSurface.Visibility = Visibility.Collapsed;
            Status.Text = play.Session.CanControl ? $"{play.Session.Label} · 已连接" : $"{play.Session.Label} · 仅查看";
            StatusBadge.Visibility = play.Session.CanControl ? MenuPanel.Visibility : Visibility.Visible;
        }
        if (kind == "videoError")
        {
            await StopAsync("H.264 解码失败，已断开。");
            return;
        }
        if (!IsActive || WindowState == WindowState.Minimized) return;
        if (kind is "activity" or "input" or "captureChanged") NoteActivity();
        if (kind == "input" && play.Displayed && play.Session.CanControl && root.TryGetProperty("payload", out var payload)
            && payload.TryGetProperty("action", out var action)
            && action.GetString() is "move" or "moverel" or "down" or "up" or "wheel" or "releaseall")
        {
            string? actionName = action.GetString();
            bool moved = actionName is "move" or "moverel";
            InputCommand command;
            if (actionName == "moverel")
            {
                if (!payload.TryGetProperty("dx", out var x) || !x.TryGetInt32(out int dx) ||
                    !payload.TryGetProperty("dy", out var y) || !y.TryGetInt32(out int dy) ||
                    dx is < -32767 or > 32767 || dy is < -32767 or > 32767)
                    return;
                command = new("", InputKind.RelativeMove, dx, dy);
            }
            else command = new(payload.GetRawText(), moved ? InputKind.AbsoluteMove : InputKind.Ordered);
            if (!play.Input.Writer.TryWrite(command) && !moved)
                await StopAsync("远端输入通道停止，已断开。");
        }
    }

    private void RefreshButtons()
    {
        Connect.IsEnabled = !_closing && !_loading && _stopping == null && _viewerReady && _connection != null &&
            Sessions.SelectedItem is RemoteSession && _playback == null;
        Disconnect.IsEnabled = _playback != null;
        ModeToggle.Visibility = _playback?.Session.CanControl == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _keyboard.Dispose();
        _ = Dispatcher.InvokeAsync(CloseAfterCleanupAsync);
    }

    private async Task CloseAfterCleanupAsync()
    {
        Hide();
        SaveSettingsFields();
        _window.Cancel();
        try { await StopAsync("已断开。").WaitAsync(TimeSpan.FromMilliseconds(1400)); }
        catch (TimeoutException) { }
        _connection?.Dispose();
        Viewer.Dispose();
        _window.Dispose();
        _closed = true;
        Close();
    }
}
