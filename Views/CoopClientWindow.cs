using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

internal sealed class CoopClientWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBox _lobby = new() { MaxLength = 250 };
    private readonly TextBox _relay = new() { MaxLength = 250 };
    private readonly TextBox _username = new() { MaxLength = 128 };
    private readonly PasswordBox _password = new() { MaxLength = 256 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(10, 5, 10, 8) };
    private readonly DockPanel _layout = new() { Margin = new(14), UseLayoutRounding = true };
    private readonly StackPanel _login = new();
    private readonly StackPanel _toolbar = new();
    private readonly Border _toolbarCard = new();
    private readonly Border _emptyCard = new() { IsHitTestVisible = false };
    private ResourceDictionary? _moonWorkspace;
    private readonly ScrollViewer _loginScroll = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        PanningMode = PanningMode.VerticalOnly,
        IsTabStop = false
    };
    private readonly Grid _loginHost = new();
    private readonly StandaloneMoonStage _stage;
    private readonly Grid _frame = StandaloneMoonStage.GoldFrame();
    private readonly Border _loginCard = new();
    private readonly Grid _workspace = new();
    private readonly ContentControl _room = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly TextBlock _moduleStatus = new()
    {
        Text = "联机狗粮模块尚未就绪。可更新狗粮模块，或导入本地已签名的模块包。",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12),
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false
    };
    private readonly TextBox _betterGiPath = new()
    {
        IsReadOnly = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly Button _chooseBetterGi;
    private CoopClientWindowSettings _windowSettings;
    private bool _showOnLoginFailure;
    private bool _sessionEnding;
    private IDisposable? _permissionTick;
    private ISoulLinkDesktopPlugin? _plugin;
    private FrameworkElement? _view;
    private bool _authorized;
    private bool _busy;
    private bool _commandRunning;
    private bool _sidecarChecked;
    private bool _closingForExit;
    private readonly DockPanel _saveProblem = new() { Visibility = Visibility.Collapsed, Margin = new(0, 0, 0, 8) };
    private bool _savingBeforeClose;
    private bool _explicitExit;
    private bool _exitReady;

    internal const string BuildVersion = "1.12.0";

    internal CoopClientWindow(CoopClientWindowSettings settings, bool showOnLoginFailure)
    {
        _windowSettings = settings;
        _showOnLoginFailure = showOnLoginFailure;
        Title = $"SoulLink 联机狗粮 · 独立客户端 {BuildVersion}";
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(1160, Math.Max(1, workArea.Width - 24));
        Height = Math.Min(800, Math.Max(1, workArea.Height - 36));
        MinWidth = Math.Min(690, Width);
        MinHeight = Math.Min(510, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "WindowBackground");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        Content = _layout;

        _chooseBetterGi = Action("选择 BetterGI.exe", BindBetterGiAsync);
        BuildToolbar();
        DockPanel.SetDock(_toolbar, Dock.Top);
        _layout.Children.Add(_toolbar);
        _stage = new StandaloneMoonStage(this, false, BuildVersion, MoonArt.Get);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        var appearance = BuildAppearance();
        DockPanel.SetDock(appearance, Dock.Top);
        _layout.Children.Add(appearance);
        var discard = new Button { Content = "放弃未保存的更改并退出", Margin = new(6, 0, 0, 0) };
        var edit = new Button { Content = "返回编辑", Margin = new(6, 0, 0, 0) };
        edit.Click += (_, _) => _saveProblem.Visibility = Visibility.Collapsed;
        discard.Click += (_, _) =>
        {
            if (_saveProblem.IsVisible && !_savingBeforeClose && !_closingForExit && !_sessionEnding)
                StartConfirmedExit();
        };
        DockPanel.SetDock(discard, Dock.Right);
        DockPanel.SetDock(edit, Dock.Right);
        _saveProblem.Children.Add(discard);
        _saveProblem.Children.Add(edit);
        _saveProblem.Children.Add(new TextBlock
        {
            Text = "排程尚未确认保存，请检查时间、配置组和登录状态。",
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        });
        DockPanel.SetDock(_saveProblem, Dock.Top);
        _layout.Children.Add(_saveProblem);

        BuildLogin();
        _workspace.Children.Add(_room);
        _moduleStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var empty = new StackPanel();
        empty.Children.Add(Artwork("sleep", 90, new Thickness(0, 6, 0, 0)));
        empty.Children.Add(_moduleStatus);
        _emptyCard.Child = empty;
        _emptyCard.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = _moduleStatus });
        _workspace.Children.Add(_emptyCard);
        var body = new Grid();
        _loginHost.Children.Add(_stage);
        _loginHost.Children.Add(_loginScroll);
        _loginHost.SizeChanged += (_, _) => ArrangeLogin();
        body.Children.Add(_loginHost);
        ApplyAppearance();
        body.Children.Add(_workspace);
        _layout.Children.Add(body);
        ShowLogin();
        Loaded += OnLoaded;
        DesktopPlugins.Changed += RefreshModuleView;
    }

    private void BuildToolbar()
    {
        _betterGiPath.SetResourceReference(StyleProperty, "GlassTextBox");
        var pathLabel = LabelFor("BetterGI 路径", _betterGiPath);
        var pathHint = new TextBlock
        {
            Text = "尚未绑定 BetterGI.exe",
            Margin = new Thickness(9, 0, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        pathHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var path = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        path.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        path.ColumnDefinitions.Add(new ColumnDefinition());
        path.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathLabel.Margin = new Thickness(0, 0, 8, 0);
        pathLabel.VerticalAlignment = VerticalAlignment.Center;
        var pathTitle = new StackPanel { Orientation = Orientation.Horizontal };
        pathTitle.Children.Add(Artwork("book", 22, new Thickness(0, 0, 6, 0)));
        pathTitle.Children.Add(pathLabel);
        path.Children.Add(pathTitle);
        Grid.SetColumn(_betterGiPath, 1);
        path.Children.Add(_betterGiPath);
        Grid.SetColumn(pathHint, 1);
        path.Children.Add(pathHint);
        _chooseBetterGi.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_chooseBetterGi, 2);
        path.Children.Add(_chooseBetterGi);
        var tools = new StackPanel();
        tools.Children.Add(path);
        _betterGiPath.ToolTip = pathHint.Text;
        _betterGiPath.TextChanged += (_, _) =>
        {
            bool hasPath = _betterGiPath.Text.Length > 0;
            pathHint.Visibility = hasPath ? Visibility.Collapsed : Visibility.Visible;
            _betterGiPath.ToolTip = hasPath ? _betterGiPath.Text : pathHint.Text;
        };

        var actions = new WrapPanel();
        actions.Children.Add(Action("更新狗粮模块", UpdateModuleAsync));
        actions.Children.Add(Action("导入本地狗粮模块", ImportModuleAsync));
        ComboBox Choice(string caption, string[] choices, int index, string hint, string icon)
        {
            var box = new ComboBox
            {
                ItemsSource = choices, SelectedIndex = index, MinWidth = 145,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = hint
            };
            var label = LabelFor(caption, box);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Padding = new Thickness(0, 0, 6, 0);
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 12, 4) };
            pair.Children.Add(Artwork(icon, 19, new Thickness(0, 0, 4, 0)));
            pair.Children.Add(label);
            pair.Children.Add(box);
            actions.Children.Add(pair);
            return box;
        }
        var startup = Choice("启动时", ["正常显示", "最小化到任务栏", "隐藏到系统托盘"], (int)_windowSettings.Startup,
            "下次启动时生效。需要重新登录时会显示登录窗口。", "win");
        var closing = Choice("关闭窗口时", ["退出客户端", "隐藏到系统托盘"], _windowSettings.CloseToTray ? 1 : 0,
            "隐藏后继续运行。双击托盘图标恢复，右键选择「退出」可下线并关闭客户端。", "crescent");
        void SaveChoice(object sender, SelectionChangedEventArgs args)
        {
            if (startup.SelectedIndex < 0 || closing.SelectedIndex < 0) return;
            var next = new CoopClientWindowSettings((CoopClientStartup)startup.SelectedIndex, closing.SelectedIndex == 1);
            if (next == _windowSettings) return;
            try
            {
                next.Save();
                _windowSettings = next;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppendError(error);
                startup.SelectedIndex = (int)_windowSettings.Startup;
                closing.SelectedIndex = _windowSettings.CloseToTray ? 1 : 0;
                _status.Text = "无法保存窗口设置，已恢复原选项。请检查配置目录的写入权限。";
            }
        }
        startup.SelectionChanged += SaveChoice;
        closing.SelectionChanged += SaveChoice;
        actions.Children.Add(Action("退出登录", LogoutAsync));
        tools.Children.Add(actions);
        _toolbarCard.Child = tools;
        _toolbar.Children.Add(_toolbarCard);
    }

    private void BuildLogin()
    {
        var heading = new TextBlock { Text = "登录 SoulLink", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 14) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        var seal = new Image { Height = 36, Width = 36, Margin = new Thickness(0, 0, 10, 14), IsHitTestVisible = false };
        seal.SetResourceReference(Image.SourceProperty, "MoonArt.book");
        seal.SetResourceReference(VisibilityProperty, "MoonVisible");
        title.Children.Add(seal);
        title.Children.Add(heading);
        _login.Children.Add(title);
        _lobby.SetResourceReference(StyleProperty, "GlassTextBox");
        _relay.SetResourceReference(StyleProperty, "GlassTextBox");
        _username.SetResourceReference(StyleProperty, "GlassTextBox");
        _password.SetResourceReference(StyleProperty, "GlassPasswordBox");
        _login.Children.Add(Field("联机服务器地址", _lobby));
        _login.Children.Add(Field("SoulLink 中转服务器 HTTPS 地址", _relay));
        _login.Children.Add(Field("SoulLink 账号", _username));
        _login.Children.Add(Field("密码", _password));
        _login.Children.Add(Action("登录", LoginAsync, primary: true));
        _lobby.Text = ServerEndpoints.Base;
        _relay.Text = RemoteLink.State.Endpoint;
        if (string.IsNullOrWhiteSpace(_lobby.Text) || string.IsNullOrWhiteSpace(_relay.Text))
            _status.Text = "无需安装 SoulLink 主程序。首次登录请向管理员获取联机地址和中转地址。";
        _username.Text = RemoteLink.State.Username;
        var layers = new Grid();
        layers.Children.Add(_frame);
        layers.Children.Add(_login);
        _loginCard.Child = layers;
        _loginCard.MaxWidth = 440;
        _loginCard.Margin = new Thickness(4, 3, 4, 8);
        _loginCard.BorderThickness = new Thickness(1);
        _loginCard.SetResourceReference(Border.BackgroundProperty, "DialogSurface");
        _loginScroll.Content = _loginCard;
    }

    private DockPanel BuildAppearance()
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var mark = new Image { Width = 32, Height = 36, Margin = new Thickness(3, 0, 10, 0), IsHitTestVisible = false };
        mark.SetResourceReference(Image.SourceProperty, "MoonArt.knot");
        mark.SetResourceReference(VisibilityProperty, "MoonVisible");
        var identity = new StackPanel { Orientation = Orientation.Horizontal };
        identity.Children.Add(mark);
        var brand = new TextBlock
        {
            Text = "SoulLink  ·  联机狗粮", FontWeight = FontWeights.SemiBold, FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0)
        };
        brand.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        brand.SetResourceReference(VisibilityProperty, "MoonVisible");
        identity.Children.Add(brand);
        var artwork = new MoonPageArt { Scene = 2, Portrait = "girl2", Height = 38, Width = 0 };
        row.SizeChanged += (_, e) => artwork.Width = e.NewSize.Width >= 980 ? 420 : 0;
        var ribbon = new Border { Child = artwork, IsHitTestVisible = false };
        ribbon.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = _toolbar });
        row.Children.Add(new Grid { Children = { ribbon, identity } });
        var settings = App.Config.Settings;
        var lite = new CheckBox
        {
            Content = "轻量模式", IsChecked = settings.DesktopLightweight,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 4, 0)
        };
        lite.SetResourceReference(ForegroundProperty, "TextPrimary");
        DockPanel.SetDock(lite, Dock.Right);
        row.Children.Add(lite);
        var choices = new ComboBox { Width = 154, VerticalAlignment = VerticalAlignment.Center, MaxDropDownHeight = 340 };
        AutomationProperties.SetName(choices, "外观主题");
        choices.Items.Add(new ComboBoxItem { Content = "跟随系统" });
        choices.SelectedIndex = 0;
        var palettes = new[] { DesktopPalette.Default(false), DesktopPalette.Default(true) }
            .Concat(DesktopPalette.Featured).Concat(DesktopPalette.Editions)
            .Concat(DesktopPalette.Light).Concat(DesktopPalette.DarkThemes).Concat(DesktopPalette.Portraits);
        foreach (var palette in palettes)
        {
            var label = palette.IsDefault ? (palette.Dark ? "默认深色" : "默认浅色") : palette.Name;
            var item = new ComboBoxItem { Content = label, Tag = palette };
            choices.Items.Add(item);
            if (settings.ThemeMode != 0 && palette.Id == ThemeManager.Palette.Id) choices.SelectedItem = item;
        }
        DockPanel.SetDock(choices, Dock.Right);
        row.Children.Add(choices);
        _status.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(_status);

        void SaveAppearance()
        {
            ConfigStore.Save(App.Config);
            ThemeManager.Apply();
            ApplyAppearance();
        }
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is ComboBoxItem { Tag: DesktopPalette palette })
            {
                if (palette.Dark) settings.DarkThemeId = palette.Id;
                else settings.LightThemeId = palette.Id;
                settings.ThemeMode = palette.Dark ? 2 : 1;
            }
            else settings.ThemeMode = 0;
            SaveAppearance();
        };
        lite.Click += (_, _) =>
        {
            settings.DesktopLightweight = lite.IsChecked == true;
            SaveAppearance();
            ThemeManager.RefreshEffects();
        };
        return row;
    }

    private static Image Artwork(string name, double size, Thickness margin)
    {
        var image = new Image
        {
            Width = size, Height = size, Margin = margin, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        image.SetResourceReference(Image.SourceProperty, "MoonArt." + name);
        image.SetResourceReference(VisibilityProperty, "MoonVisible");
        return image;
    }

    private void StyleWorkspace(bool moon)
    {
        // Scope this to the module host. Replacing a theme must never rebuild a live
        // module view or reset its selected account, current page or unsaved edits.
        if (moon)
        {
            _moonWorkspace ??= new ResourceDictionary
            {
                Source = new Uri("/SoulLink;component/Views/CoopClientMoon.xaml", UriKind.Relative)
            };
            _room.Resources["GlassListBox"] = _moonWorkspace["RoomList"];
            _room.Resources["NavItem"] = _moonWorkspace["RoomMember"];
            _room.Resources[typeof(TabItem)] = _moonWorkspace["RoomTab"];
            _room.Resources[typeof(Expander)] = _room.Resources["DesktopExpander"] = _moonWorkspace["RoomExpander"];
            _room.Resources["ThemeBadge"] = MoonArt.Get("compass");
            _room.Resources["ThemeBadgeVisibility"] = Visibility.Visible;
            SetResourceReference(BackgroundProperty, "V8PagePattern");
            _toolbarCard.SetResourceReference(StyleProperty, "DesktopCard");
            _emptyCard.SetResourceReference(StyleProperty, "DesktopCard");
        }
        else
        {
            foreach (object key in new object[] { "GlassListBox", "NavItem", typeof(TabItem), typeof(Expander), "DesktopExpander", "ThemeBadge", "ThemeBadgeVisibility" })
                _room.Resources.Remove(key);
            SetResourceReference(BackgroundProperty, "WindowBackground");
            _toolbarCard.ClearValue(StyleProperty);
            _emptyCard.ClearValue(StyleProperty);
        }
        _toolbarCard.Padding = moon ? new Thickness(14, 8, 14, 4) : new Thickness();
        _toolbarCard.Margin = moon ? new Thickness(0, 0, 0, 6) : new Thickness();
        _emptyCard.VerticalAlignment = moon ? VerticalAlignment.Center : VerticalAlignment.Top;
        _emptyCard.MaxWidth = moon ? 480 : double.PositiveInfinity;
        _moduleStatus.TextAlignment = moon ? TextAlignment.Center : TextAlignment.Left;
    }

    private void ApplyAppearance()
    {
        bool moon = ThemeManager.Palette.IsMoon;
        StyleWorkspace(moon);
        _stage.SetAppearance(moon, ThemeManager.IsDark, ThemeManager.AnimationsDisabled);
        _frame.Visibility = moon ? Visibility.Visible : Visibility.Collapsed;
        _loginCard.CornerRadius = new CornerRadius(moon ? 23 : 12);
        _loginCard.VerticalAlignment = moon ? VerticalAlignment.Center : VerticalAlignment.Top;
        _loginCard.SetResourceReference(Border.BorderBrushProperty, moon ? "MoonGold" : "StrokeSoft");
        ArrangeLogin();
    }

    private void ArrangeLogin()
    {
        var width = _loginHost.ActualWidth;
        bool moon = ThemeManager.Palette.IsMoon;
        double reserved = moon ? Math.Clamp(width * .45, 355, 500) : width;
        bool compact = moon && _loginHost.ActualHeight < 465;
        _login.Margin = compact ? new Thickness(25, 15, 25, 17) : new Thickness(moon ? 32 : 18);
        foreach (var panel in _login.Children.OfType<StackPanel>().Where(p => p.Orientation == Orientation.Vertical))
            panel.Margin = new Thickness(0, 0, 0, compact ? 6 : 10);
        _loginScroll.Margin = moon
            ? new Thickness(Math.Max(0, width - reserved), compact ? 3 : 12, Math.Min(36, width * .03), compact ? 3 : 12)
            : new Thickness();
        _stage.SetSlot(0, 0, reserved);
    }

    private static Label LabelFor(string text, Control field)
    {
        var label = new Label { Content = text, Target = field, Padding = new Thickness(0, 0, 0, 4) };
        label.SetResourceReference(ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(field, label);
        return label;
    }

    private static FrameworkElement Field(string text, Control field)
    {
        var panel = new StackPanel { Margin = new(0, 0, 0, 10) };
        panel.Children.Add(LabelFor(text, field));
        panel.Children.Add(field);
        return panel;
    }

    private Button Action(string label, Func<CancellationToken, Task> action, bool primary = false)
    {
        var button = new Button { Content = label, IsDefault = primary, Margin = primary ? new Thickness() : new(0, 0, 8, 4) };
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "GhostButton");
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
        if (_loginHost.Visibility == Visibility.Visible)
        {
            if (_showOnLoginFailure) OpenWindow();
            if (IsVisible && WindowState != WindowState.Minimized) PreferredLoginField().Focus();
        }
    }

    private Control PreferredLoginField()
    {
        if (string.IsNullOrWhiteSpace(_lobby.Text)) return _lobby;
        if (string.IsNullOrWhiteSpace(_relay.Text)) return _relay;
        if (string.IsNullOrWhiteSpace(_username.Text)) return _username;
        return _password;
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        var focus = _login.IsKeyboardFocusWithin || _toolbar.IsKeyboardFocusWithin
            ? Keyboard.FocusedElement as UIElement : null;
        _busy = true;
        _login.IsEnabled = _toolbar.IsEnabled = false;
        try { await operation(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppendError(error);
            if (!_lifetime.IsCancellationRequested)
                _status.Text = error is ArgumentException or InvalidOperationException
                    ? error.Message : "操作未完成，请检查网络连接或本机配置。";
        }
        finally
        {
            _busy = false;
            _login.IsEnabled = _toolbar.IsEnabled = true;
            if (focus != null && IsActive && !IsKeyboardFocusWithin && !_lifetime.IsCancellationRequested &&
                !(focus is { IsVisible: true, IsEnabled: true } && focus.Focus()))
                (_loginScroll.IsVisible ? PreferredLoginField() : _chooseBetterGi).Focus();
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
        if (RemoteLink.CoopOwnerSession is not { } session)
        {
            ShowLogin();
            _status.Text = "请登录 SoulLink 账号。";
            return;
        }
        HttpStatusCode result;
        try { result = await RemoteLink.CheckCoopAccessAsync(CoopPresenceAccess.RoomId, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (System.Net.Http.HttpRequestException or OperationCanceledException))
        {
            ShowLogin();
            _status.Text = "暂时无法核验联机权限，客户端会自动重试。";
            return;
        }
        if (!ReferenceEquals(session, RemoteLink.CoopOwnerSession)) result = HttpStatusCode.Unauthorized;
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
        ct.ThrowIfCancellationRequested();
        _authorized = true;
        App.SetCoopClientAuthorizedSession(session);
        _loginHost.Visibility = Visibility.Collapsed;
        _toolbar.Visibility = Visibility.Visible;
        _workspace.Visibility = Visibility.Visible;
        _status.Text = $"已登录 {RemoteLink.State.Username}";
        if (App.Config.Accounts.SingleOrDefault() is { } account)
            _betterGiPath.Text = BgiPathResolver.GetBoundPath(account.UserName);
        string? sidecarError = await TryImportSidecarAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!App.CoopClientAuthorized || !ReferenceEquals(session, RemoteLink.CoopOwnerSession)) return;
        // Start is idempotent. Import and validate the bundled version before normal
        // account reconciliation can start a module left by an older standalone EXE.
        DesktopPlugins.Start();
        try
        {
            if (DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId) == null)
                await PrepareModuleAsync(ct, update: false);
        }
        catch (Exception error) when (sidecarError != null && !ct.IsCancellationRequested)
        {
            AppendError(error);
        }
        RefreshModuleView();
        if (!App.CoopClientAuthorized || !ReferenceEquals(session, RemoteLink.CoopOwnerSession)) return;
        var running = DesktopPlugins.GetModuleInfo(DesktopPlugins.CoopDogfoodId);
        if (running?.RunningVersion is { } version)
            _status.Text = $"已登录 {RemoteLink.State.Username} · 联机狗粮 {version}" +
                (running.UpdatePending ? " · 新版将在空闲后切换" : "");
        if (sidecarError != null) _status.Text += $" · {sidecarError}";
    }

    private async Task<string?> TryImportSidecarAsync(CancellationToken ct)
    {
        if (_sidecarChecked) return null;
        string path = Path.Combine(AppIdentity.ExeDir, DesktopPlugins.CoopClientSidecarName);
        try
        {
            // Use the same signed import and hot-switch path as a manually supplied package.
            // An existing installation can otherwise keep a module from the previous client.
            using var bundled = typeof(CoopClientWindow).Assembly.GetManifestResourceStream(DesktopPlugins.CoopClientSidecarName);
            if (bundled != null)
            {
                string temporary = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.soullink-module");
                var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous);
                try
                {
                    await using (file) await bundled.CopyToAsync(file, ct);
                    var result = await DesktopPlugins.ImportCoopClientPackageAsync(temporary, ignoreOlder: true, ct);
                    if (!result.Plugin.UpdatePending && result.Plugin.RunningVersion is { } running &&
                        Version.Parse(running) < Version.Parse(result.Version))
                        return $"内置模块 {result.Version} 未启用，已保留 {running}，稍后重试。";
                }
                finally { File.Delete(temporary); }
            }
            // The bundled package succeeded. A legacy file beside the EXE is optional.
            // Never retry a broken external file on every permission refresh.
            _sidecarChecked = true;
            if (File.Exists(path))
                await DesktopPlugins.ImportCoopClientPackageAsync(path, ignoreOlder: true, ct);
            return null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return _sidecarChecked ? $"同目录离线模块未导入。{error.Message}"
                : $"内置联机狗粮模块未导入，稍后重试。{error.Message}";
        }
    }

    private async Task PrepareModuleAsync(CancellationToken ct, bool update)
    {
        var id = DesktopPlugins.CoopDogfoodId;
        if (!update && DesktopPlugins.HasInstalledCoopClientModule)
        {
            await DesktopPlugins.ApplyAsync(id, DesktopPluginAction.Enable, ct);
            return;
        }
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
        if (!_authorized || !App.CoopClientAuthorized) return;
        await PrepareModuleAsync(ct, update: true);
        RefreshModuleView();
    }

    private async Task ImportModuleAsync(CancellationToken ct)
    {
        if (!_authorized || !App.CoopClientAuthorized) return;
        var dialog = new OpenFileDialog
        {
            Title = "导入官方签名的联机狗粮模块",
            Filter = "SoulLink 模块包 (*.soullink-module)|*.soullink-module",
            CheckFileExists = true,
            InitialDirectory = AppIdentity.ExeDir,
        };
        if (dialog.ShowDialog(this) != true) return;
        var result = await DesktopPlugins.ImportCoopClientPackageAsync(dialog.FileName, ignoreOlder: false, ct);
        RefreshModuleView();
        _status.Text = result.Plugin.UpdatePending
            ? $"联机狗粮模块 {result.Version} 已通过验证，将在当前任务结束后切换。"
            : result.Plugin.RunningVersion == result.Version
                ? $"已启用联机狗粮模块 {result.Version}。"
                : result.Plugin.Error ?? "模块已导入，请查看当前运行状态。";
    }

    private Task BindBetterGiAsync(CancellationToken ct)
    {
        if (!_authorized || !App.CoopClientAuthorized || App.Config.Accounts.SingleOrDefault() is not { } account)
            throw new InvalidOperationException("无法确认当前 Windows 会话。");
        var dialog = new OpenFileDialog { Title = "选择当前会话的 BetterGI.exe", Filter = "BetterGI|BetterGI.exe" };
        if (File.Exists(_betterGiPath.Text)) dialog.InitialDirectory = Path.GetDirectoryName(_betterGiPath.Text);
        if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        string executable = BgiInstallation.Resolve(dialog.FileName);
        if (BgiPathResolver.HasSharedBoundDirectory(account.UserName, executable))
            throw new InvalidOperationException("请选择该会话独立使用的 BetterGI.exe。");
        BgiPathResolver.Pin(account.UserName, executable);
        ConfigStore.Save(App.Config);
        _betterGiPath.Text = executable;
        App.NotifySettingsChanged();
        DetachModuleView();
        RefreshModuleView();
        _status.Text = $"已绑定 {account.UserName} 的 BetterGI，实际位置为 {executable}。";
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
        App.SetCoopClientAuthorizedSession(null);
        DetachModuleView();
        _toolbar.Visibility = Visibility.Collapsed;
        _workspace.Visibility = Visibility.Collapsed;
        _loginHost.Visibility = Visibility.Visible;
    }

    internal async Task<IpcResponse> ExecuteCommandAsync(InvokeRequest request)
    {
        if (_closingForExit || _savingBeforeClose) return new IpcResponse { ExitCode = 1, Message = "客户端正在退出。" };
        if (request.Show)
        {
            OpenWindow();
            return new IpcResponse { Ok = true };
        }

        if (request.Action is not ("--online" or "--offline"))
            return new IpcResponse { ExitCode = 2, Message = "只支持 --online 和 --offline。" };
        if (!_authorized || !App.CoopClientAuthorized || _plugin == null || RemoteLink.CoopOwnerSession is not { } ownerSession)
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
        bool Allowed() => ReferenceEquals(ownerSession, RemoteLink.CoopOwnerSession) && App.CoopClientAuthorized &&
            access.IsAuthorized(seat) && access.HasUniqueSessionBinding(seat) &&
            access.ReadRoleSettings(seat)?.LocalAccountId == account.Id && App.Config.Accounts.SingleOrDefault()?.Id == account.Id;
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
        if (_closingForExit || _sessionEnding) return;
        _showOnLoginFailure = false;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void RefreshModuleView()
    {
        if (!_authorized || !App.CoopClientAuthorized || _lifetime.IsCancellationRequested) return;
        var module = DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId);
        if (ReferenceEquals(_plugin, module)) return;
        DetachModuleView();
        if (module == null) return;
        _view = DesktopPlugins.CreateModuleView(module);
        _plugin = module;
        _room.Content = _view;
        _moduleStatus.Visibility = Visibility.Collapsed;
        module.SetLobbyViewActive(_view, true);
    }

    private void DetachModuleView()
    {
        if (_view != null) _plugin?.SetLobbyViewActive(_view, false);
        _saveProblem.Visibility = Visibility.Collapsed;
        _room.Content = null;
        _moduleStatus.Visibility = Visibility.Visible;
        _plugin = null;
        _view = null;
    }

    private static void AppendError(Exception error) =>
        ApplicationLog.Write("app", "feature=coop_client error=" + error.GetType().Name);

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _exitReady || _sessionEnding || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        CloseAfterSaving(!_windowSettings.CloseToTray);
    }

    internal void BeginSessionEnd()
    {
        _sessionEnding = true;
        CoopPresenceAccess.BeginStandaloneExit();
    }

    internal void RequestExit() => CloseAfterSaving(true);

    // Earlier signed modules did not provide this optional entry point. Only
    // invoke it on the currently authorized instance attached to this window.
    private async Task<bool> SaveScheduleBeforeCloseAsync()
    {
        var module = _plugin;
        if (module == null) return true;
        var method = module.GetType().GetMethod("FlushPendingScheduleAsync",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, Type.EmptyTypes);
        if (method == null) return true;
        object? owner = RemoteLink.CoopOwnerSession;
        bool Current() => owner != null && ReferenceEquals(owner, RemoteLink.CoopOwnerSession)
            && _authorized && App.CoopClientAuthorized && ReferenceEquals(_plugin, module)
            && ReferenceEquals(module, DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId))
            && !_lifetime.IsCancellationRequested && !_sessionEnding && !Dispatcher.HasShutdownStarted;
        if (!Current() || method.ReturnType != typeof(Task<bool>)) return false;
        if (method.Invoke(module, null) is not Task<bool> save) return false;
        return await save && Current();
    }

    private async void CloseAfterSaving(bool exit)
    {
        if (_closingForExit || _sessionEnding || _exitReady || Dispatcher.HasShutdownStarted) return;
        _explicitExit |= exit;
        if (_savingBeforeClose) return;
        _saveProblem.Visibility = Visibility.Collapsed;
        _savingBeforeClose = true;
        bool enabled = _layout.IsEnabled;
        bool saved = false;
        try
        {
            _layout.IsEnabled = false;
            saved = await SaveScheduleBeforeCloseAsync();
        }
        catch (Exception error) { AppendError(error); }
        finally
        {
            exit = _explicitExit;
            _explicitExit = false;
            _savingBeforeClose = false;
            if (!saved || !exit) _layout.IsEnabled = enabled;
        }
        if (_sessionEnding || Dispatcher.HasShutdownStarted) return;
        if (!saved)
        {
            _saveProblem.Visibility = Visibility.Visible;
            if (!IsVisible) _ = Dispatcher.InvokeAsync(OpenWindow);
            return;
        }
        if (!exit)
        {
            _showOnLoginFailure = false;
            Hide();
            return;
        }
        StartConfirmedExit();
    }

    private void StartConfirmedExit()
    {
        _saveProblem.Visibility = Visibility.Collapsed;
        _closingForExit = true;
        CoopPresenceAccess.BeginStandaloneExit();
        _ = Dispatcher.InvokeAsync(CompleteExit);
    }

    private async void CompleteExit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            _layout.IsEnabled = false;
            _status.Text = "正在下线本客户端的联机角色并退出…";
            _permissionTick?.Dispose();
            DesktopPlugins.Changed -= RefreshModuleView;
            // Stop scheduling and stop accepting UI/IPC actions. Keep the relay
            // account and its authorization until the signed offline requests finish.
            var cancelUi = _lifetime.CancelAsync();
            ScheduleRunnerHost.Shutdown();
            try { DetachModuleView(); }
            catch (Exception error) { AppendError(error); }
            var result = await CoopPresenceAccess.ReleaseStandaloneSeatsAsync(deadline.Token).WaitAsync(deadline.Token);
            await cancelUi.WaitAsync(deadline.Token);
            ApplicationLog.Write("app",
                $"feature=coop_client phase=exit_offline settled={result.Settled} unconfirmed={result.Unconfirmed}");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ApplicationLog.Write("app", "feature=coop_client phase=exit_offline result=timed_out");
        }
        catch (Exception error)
        {
            ApplicationLog.Write("app", $"feature=coop_client phase=exit_offline error={error.GetType().Name}");
        }
        finally
        {
            App.SetCoopClientAuthorizedSession(null);
            _exitReady = true;
            Close();
        }
    }
}
