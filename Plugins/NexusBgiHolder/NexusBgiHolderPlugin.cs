using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Services;
using SoulLink.Services;

namespace SoulLink.Plugins.NexusBgiHolder;

public sealed class NexusBgiHolderPlugin : IDesktopSidebarModule, IDesktopLocalSessionModule, IDesktopModuleUpdateGuard
{
    public string Id => "nexus-bgi-holder";
    private IDesktopLocalSessions? _host;
    private HostLaunchAgent? _agent;
    private Mutex? _ownership;
    private CancellationTokenSource? _lifetime;
    private volatile SettingsView? _visibleView;
    private TaskCompletionSource? _editing;
    private bool _suspended;
    private Dispatcher? _dispatcher;
    private volatile string _status = "未启用接令。";

    public void BindLocalSessions(IDesktopLocalSessions host) => _host = host ?? throw new ArgumentNullException(nameof(host));

    public void Start()
    {
        if (_lifetime != null) return;
        if (_host == null) throw new InvalidOperationException("当前 SoulLink 不支持此插件需要的本机会话接口。");
        _suspended = false;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _lifetime = new CancellationTokenSource();
        try { TryStartReceiver(); }
        catch
        {
            _lifetime.Dispose();
            _lifetime = null;
            throw;
        }
    }

    private void TryStartReceiver()
    {
        if (_agent != null || _lifetime == null || _host == null) return;
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
        // Use the same ownership gate as the independent launcher, without touching its files.
        var receiver = new Mutex(false, $@"Global\NexusBGI_HostLauncher_{sid}", out bool created);
        if (!created)
        {
            receiver.Dispose();
            SetStatus("已有启动器在接令。停用独立启动器后，在这里点「启动接令」。");
            return;
        }
        HostLaunchAgent? agent = null;
        try
        {
            agent = new HostLaunchAgent(Path.Combine(_host.ModuleDataDirectory, "receiver.json"),
                new HttpClientHandler { AllowAutoRedirect = false }, null, ConnectAsync);
            if (agent.LoadError is { } error) throw new InvalidDataException(error);
            agent.StatusChanged += OnDeviceStatus;
            agent.ActionCompleted += OnActionResult;
            agent.Start();
            _agent = agent;
            _ownership = receiver;
        }
        catch
        {
            agent?.Dispose();
            receiver.Dispose();
            throw;
        }
        SetStatus(agent.Settings.Pairings.Count == 0 ? "未配对，尚未连接任何房间。" : "接令已启用。");
    }

    private async Task<HostedLaunchResult> ConnectAsync(HostedLaunchTarget target, Func<bool> authorized, CancellationToken ct)
    {
        DesktopLocalSessionResult result;
        try { result = await _host!.ConnectAsync(target.Id, target.Revision, authorized, ct).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            ApplicationLog.Write(Id, $"operation=connect result=failed reason={error.GetType().Name}", target.Id);
            throw;
        }
        var outcome = result.Outcome switch
        {
            DesktopLocalSessionOutcome.Connected => HostedLaunchOutcome.Connected,
            DesktopLocalSessionOutcome.NotStarted => HostedLaunchOutcome.NotStarted,
            _ => HostedLaunchOutcome.Unknown,
        };
        ApplicationLog.Write(Id, $"operation=connect result={outcome}", target.Id);
        return new(outcome, result.Message);
    }

    public async Task StopAsync()
    {
        var lifetime = _lifetime;
        var agent = _agent;
        var ownership = _ownership;
        _suspended = true;
        _lifetime = null;
        _agent = null;
        _ownership = null;
        _visibleView = null;
        if (agent != null)
        {
            agent.StatusChanged -= OnDeviceStatus;
            agent.ActionCompleted -= OnActionResult;
        }
        try
        {
            if (lifetime != null) await lifetime.CancelAsync();
            await Task.WhenAll(agent?.StopHostedAsync() ?? Task.CompletedTask, _editing?.Task ?? Task.CompletedTask);
        }
        finally
        {
            ownership?.Dispose();
            lifetime?.Dispose();
        }
    }

    // The host calls these on the UI dispatcher. The receiver also locks its
    // own reservation gate so a poll cannot start work after we report idle.
    public bool TrySuspendForUpdate()
    {
        if (_editing != null || _agent?.TrySuspendHosted() == false) return false;
        _suspended = true;
        return true;
    }

    public void ResumeAfterFailedUpdate()
    {
        _suspended = false;
        _agent?.ResumeHosted();
    }

    public FrameworkElement CreateLobbyView() => new SettingsView(this);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is not SettingsView settings) return;
        if (active)
        {
            _visibleView = settings;
            settings.Activate();
        }
        else if (ReferenceEquals(_visibleView, settings)) _visibleView = null;
    }

    private void OnDeviceStatus(string deviceId, string message) => Report(message);
    private void OnActionResult(string actionId, string message) => Report(message);
    private void Report(string message)
    {
        // No periodic UI timer and no dispatcher work for a hidden page.
        _status = message;
        var view = _visibleView;
        if (view == null || _dispatcher is not { HasShutdownStarted: false } dispatcher) return;
        _ = dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(_visibleView, view)) view.ShowReceiverStatus();
        }, DispatcherPriority.Background);
    }
    private void SetStatus(string message)
    {
        _status = message;
        _visibleView?.SetStatus(message);
    }

    private sealed class SettingsView : ScrollViewer
    {
        private readonly NexusBgiHolderPlugin _plugin;
        private readonly StackPanel _panel = new() { Margin = new Thickness(16) };
        private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBox _server = new(), _device = new(), _uid = new(), _label = new();
        private readonly PasswordBox _code = new() { MaxLength = 32 };
        private readonly ComboBox _pairs = new(), _targets = new() { DisplayMemberPath = nameof(DesktopLocalSessionTarget.Label) }, _actions = new();
        private readonly CheckBox _sessionClose = new() { Content = "允许房间下线流程请求子助手自行注销（仍须子助手本机授权）" };
        private bool _initialized;

        internal SettingsView(NexusBgiHolderPlugin plugin)
        {
            _plugin = plugin;
            Focusable = false;
            Content = _panel;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _panel.Children.Add(new TextBlock { Text = "茶包小号启动器", FontSize = 17, FontWeight = FontWeights.SemiBold });
            _panel.Children.Add(new TextBlock
            {
                Text = "启用后可在本机替代独立启动器。选择一个房间和子账号；登录后由该用户的现有启动设置拉起助手。本页关闭不影响接令。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 8),
            });
            _panel.Children.Add(_message);
            Buttons(("启动接令", () => { _plugin.TryStartReceiver(); Refresh(); return Task.CompletedTask; }),
                ("暂停 / 恢复", () => { var a = RequireAgent(); a.Paused = !a.Paused; Refresh(); return Task.CompletedTask; }));
            Field("协调服务地址", _server);
            Field("本机设备名称", _device);
            Field("房间配对码", _code);
            Buttons(("配对", PairAsync));
            Field("已配对房间", _pairs);
            _pairs.SelectionChanged += (_, _) => ShowReceiverStatus();
            Buttons(("取消此设备配对", UnpairAsync), ("恢复此房间接令", () =>
            {
                if (_pairs.SelectedItem is LocalHostPair { Paused: true } pair && Confirm($"恢复房间「{pair.RoomCode}」的接令？"))
                {
                    RequireAgent().SetRoomPaused(pair.DeviceId, false);
                    Refresh();
                }
                return Task.CompletedTask;
            }));
            Field("SoulLink 本机账号", _targets);
            Buttons(("刷新本机账号", RefreshTargetsAsync));
            Field("游戏 UID", _uid);
            Field("动作名称", _label);
            _panel.Children.Add(_sessionClose);
            Field("已登记动作（选择已有动作可编辑）", _actions);
            _actions.SelectionChanged += (_, _) => LoadAction();
            Buttons(("保存动作", SaveActionAsync), ("新增动作", () => { _actions.SelectedItem = null; return Task.CompletedTask; }),
                ("删除动作", RemoveActionAsync), ("已核实退出，清除启动记录", ClearRunAsync));
        }

        internal void SetStatus(string text) => _message.Text = text;
        internal void ShowReceiverStatus()
        {
            SetStatus(_plugin._agent?.Paused == true ? "接令已暂停。" :
                _pairs.SelectedItem is LocalHostPair { Paused: true } ? "此房间已暂停。可重试解除配对或恢复接令。" : _plugin._status);
        }

        internal void Activate()
        {
            if (!_initialized)
            {
                _server.Text = _plugin._agent?.Settings.Server ?? "";
                _device.Text = string.IsNullOrWhiteSpace(_plugin._agent?.Settings.Name) ? Environment.MachineName : _plugin._agent!.Settings.Name;
                _initialized = true;
            }
            Refresh();
            _ = RunAsync(RefreshTargetsAsync);
        }

        private void Refresh()
        {
            var selectedDevice = (_pairs.SelectedItem as LocalHostPair)?.DeviceId;
            var selectedAction = (_actions.SelectedItem as LocalHostAction)?.Id;
            var state = _plugin._agent?.Settings;
            _pairs.ItemsSource = state?.Pairings;
            _pairs.SelectedItem = state?.Pairings.FirstOrDefault(p => p.DeviceId == selectedDevice) ?? state?.Pairings.FirstOrDefault();
            _actions.ItemsSource = state?.Actions;
            _actions.SelectedItem = state?.Actions.FirstOrDefault(a => a.Id == selectedAction);
            ShowReceiverStatus();
        }

        private HostLaunchAgent RequireAgent() => _plugin._agent ?? throw new InvalidOperationException("接令尚未启动。");
        private CancellationToken Token => _plugin._lifetime?.Token ?? new CancellationToken(true);

        private async Task RefreshTargetsAsync()
        {
            var selected = _targets.SelectedItem as DesktopLocalSessionTarget;
            var targets = await _plugin._host!.GetTargetsAsync(Token);
            _targets.ItemsSource = targets;
            _targets.SelectedItem = targets.FirstOrDefault(t => t == selected);
        }

        private async Task PairAsync()
        {
            string code = _code.Password;
            _code.Clear();
            await RequireAgent().PairAsync(_server.Text, code, _device.Text, Token);
            _plugin._status = "已配对。请在房间绑定之前登记一个本机动作。";
            Refresh();
        }

        private async Task UnpairAsync()
        {
            if (_pairs.SelectedItem is not LocalHostPair pair) return;
            // The shared receiver removes device IDs on unpair. An orphaned
            // hosted action would fail its one-device check on the next start.
            if (RequireAgent().Settings.Actions.Any(a => a.AllowedDeviceIds?.Contains(pair.DeviceId) == true))
                throw new InvalidOperationException("请先核对启动记录并删除此房间的动作，再解除配对。");
            if (!Confirm("解除选定房间的设备配对？这不会关闭子桌面。")) return;
            try { await RequireAgent().UnpairAsync(pair.DeviceId, Token); }
            finally { Refresh(); }
        }

        private void LoadAction()
        {
            if (_actions.SelectedItem is not LocalHostAction action || action.HostedTarget == null) return;
            _label.Text = action.Name;
            _uid.Text = action.Uid ?? "";
            _sessionClose.IsChecked = action.CloseKind == "session";
            if (_pairs.ItemsSource is IReadOnlyList<LocalHostPair> pairs)
                _pairs.SelectedItem = pairs.FirstOrDefault(p => action.AllowedDeviceIds?.Contains(p.DeviceId) == true);
            if (_targets.ItemsSource is DesktopLocalSessionTarget[] targets)
                _targets.SelectedItem = targets.FirstOrDefault(t => t.Id == action.HostedTarget.Id && t.Revision == action.HostedTarget.Revision);
        }

        private async Task SaveActionAsync()
        {
            if (_pairs.SelectedItem is not LocalHostPair pair || _targets.SelectedItem is not DesktopLocalSessionTarget target)
                throw new InvalidOperationException("请选择已配对的房间和一个 SoulLink 本机账号。");
            string name = _label.Text.Trim();
            string uid = _uid.Text.Trim();
            var current = _actions.SelectedItem as LocalHostAction;
            if (current != null && current.AllowedDeviceIds?.Contains(pair.DeviceId) != true)
                throw new InvalidOperationException("已有动作不能转到另一个房间，请登记新动作。");
            if (pair.RoomCode == null) throw new InvalidOperationException("请等待房间确认配对。");
            bool close = _sessionClose.IsChecked == true;
            string extra = close ? "同时允许请求子助手自行注销，仍需其本机授权。" : "";
            if (!Confirm($"允许房间「{pair.RoomCode}」请求启动「{target.Label}」（游戏 UID {uid}）？{extra}")) return;
            if (!(await _plugin._host!.GetTargetsAsync(Token)).Contains(target))
                throw new InvalidOperationException("账号配置已变化，请刷新并核对。");
            Token.ThrowIfCancellationRequested();
            RequireAgent().SaveAction(new(current?.Id ?? Guid.NewGuid().ToString("N"), name, "", "", false,
                close ? "session" : null, uid, [pair.DeviceId], HostedTarget: new(target.Id, target.Revision)));
            ApplicationLog.Write(_plugin.Id, "operation=save-action result=ok", target.Id);
            Refresh();
            SetStatus("已保存本机动作。回助手房间绑定该动作即可使用。");
        }

        private Task RemoveActionAsync()
        {
            if (_actions.SelectedItem is LocalHostAction action && Confirm("删除选定的本机动作？不会关闭已登录的用户。"))
            {
                RequireAgent().RemoveIdleAction(action.Id);
                Refresh();
            }
            return Task.CompletedTask;
        }

        private Task ClearRunAsync()
        {
            if (_actions.SelectedItem is not LocalHostAction action) return Task.CompletedTask;
            var agent = RequireAgent();
            if (agent.Settings.Runs.TryGetValue(action.Id, out var run) &&
                Confirm("请先确认该小号已退出且没有正在连接的桌面。已核实后才清除这条防重记录，允许重新启动。"))
                agent.ConfirmIdleExit(action.Id, run);
            Refresh();
            return Task.CompletedTask;
        }

        private bool Confirm(string message)
        {
            var owner = Window.GetWindow(this);
            return owner != null && MessageBox.Show(owner, message, "茶包小号启动器", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private void Field(string label, Control input)
        {
            var caption = new Label { Content = label, Target = input, Margin = new Thickness(0, 3, 0, 0) };
            AutomationProperties.SetName(input, label);
            _panel.Children.Add(caption);
            _panel.Children.Add(input);
        }

        private void Buttons(params (string Label, Func<Task> Handler)[] actions)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
            foreach (var action in actions)
            {
                var button = new Button { Content = action.Label, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 3, 8, 3) };
                button.SetResourceReference(StyleProperty, "DesktopButton");
                button.Click += async (_, _) => await RunAsync(action.Handler);
                row.Children.Add(button);
            }
            _panel.Children.Add(row);
        }

        private async Task RunAsync(Func<Task> action)
        {
            if (_plugin._editing != null || _plugin._suspended || !ReferenceEquals(_plugin._visibleView, this)) return;
            var editing = _plugin._editing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var task = action();
                if (!task.IsCompleted) _panel.IsEnabled = false;
                await task;
            }
            catch (OperationCanceledException) { SetStatus("操作已取消。"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException or FormatException or System.Text.Json.JsonException)
            {
                ApplicationLog.Write(_plugin.Id, $"operation={action.Method.Name} result=failed reason={error.GetType().Name}");
                SetStatus(error is HttpRequestException or FormatException or System.Text.Json.JsonException
                    ? "无法确认协调服务响应，请核对地址和网络，不要重复提交。" : error.Message);
            }
            finally
            {
                _plugin._editing = null;
                editing.TrySetResult();
                _panel.IsEnabled = true;
            }
        }
    }
}
