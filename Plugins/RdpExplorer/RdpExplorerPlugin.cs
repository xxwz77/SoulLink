using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Plugins;
using SoulLink.Relay;
using SoulLink.Services;

namespace SoulLink.Plugin.RdpExplorer;

public sealed class RdpExplorerPlugin : IDesktopSidebarModule
{
    public string Id => SessionExplorerService.ModuleId;
    private CancellationTokenSource? _lifetime;
    private readonly Dictionary<int, MenuLease> _leases = [];
    private readonly Dictionary<int, TransferRequest> _incoming = [];
    private RdpExplorerView? _view;
    private Window? _selectionDialog;
    private bool _confirmingLocal;

    private sealed record TransferRequest(Guid Id, SessionExplorerService.MenuSession Source, string Path, DateTimeOffset Expires)
    {
        public string Caption => Source.Caption + " · " + System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));
    }

    private sealed class MenuLease : IDisposable
    {
        internal MenuLease(SessionExplorerService.MenuSession? session, CancellationToken lifespan)
        {
            Session = session;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifespan);
            Token = Lifetime.Token;
        }
        internal SessionExplorerService.MenuSession? Session { get; }
        private CancellationTokenSource Lifetime { get; }
        internal CancellationToken Token { get; }
        internal Task Work { get; set; } = Task.CompletedTask;
        internal bool Ready { get; set; }
        internal void Cancel()
        {
            try { Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
        internal void HandleRelay(RelayClient _, bool connected) { if (!connected) Cancel(); }
        public void Dispose()
        {
            if (Session != null) Session.Relay.StateChanged -= HandleRelay;
            Cancel();
            Lifetime.Dispose();
        }
    }

    public void Start() => _lifetime ??= new CancellationTokenSource();

    public async Task StopAsync()
    {
        if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(StopAsync).Task.Unwrap().ConfigureAwait(false);
            return;
        }
        if (_lifetime is not { } lifetime) return;
        _lifetime = null;
        var leases = _leases.Values.ToArray();
        _leases.Clear();
        _incoming.Clear();
        _view = null;
        if (_selectionDialog is { IsVisible: true } dialog && dialog.Dispatcher.CheckAccess()) dialog.Close();
        await lifetime.CancelAsync().ConfigureAwait(false);
        using (lifetime)
            await Task.WhenAll(leases.Select(lease => lease.Work)).ConfigureAwait(false);
    }

    public FrameworkElement CreateLobbyView()
    {
        _view = new RdpExplorerView(this);
        return _view;
    }

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is RdpExplorerView panel && active)
        {
            _view = panel;
            Refresh();
        }
        else if (ReferenceEquals(_view, view))
            _view = null;
    }

    private void Refresh()
    {
        foreach (var item in _incoming.Values.Where(item => item.Expires <= DateTimeOffset.UtcNow).ToArray())
            _incoming.Remove(item.Source.SessionId);
        _view?.Refresh(SessionExplorerService.MenuSessions(), _incoming.Values.ToArray());
    }

    private string LeaseCaption(int id) => !_leases.TryGetValue(id, out var lease)
        ? "添加右键菜单" : lease.Ready ? "移除右键菜单" : "停止添加";

    private void ToggleMenu(SessionExplorerService.MenuSession? remote)
    {
        if (_lifetime is not { IsCancellationRequested: false } life) return;
        int id = remote?.SessionId ?? 0;
        if (_leases.TryGetValue(id, out var existing))
        {
            existing.Cancel();
            _incoming.Remove(id);
            _view?.SetStatus("正在移除右键菜单…");
            Refresh();
            return;
        }
        var lease = new MenuLease(remote, life.Token);
        _leases.Add(id, lease);
        if (remote != null) remote.Relay.StateChanged += lease.HandleRelay;
        _view?.SetStatus("正在添加右键菜单…");
        Refresh();
        lease.Work = ObserveAsync();

        async Task ObserveAsync()
        {
            var dispatcher = Application.Current.Dispatcher;
            try
            {
                await SessionExplorerService.KeepMenuAsync(remote, result =>
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        if (_leases.GetValueOrDefault(id) != lease) return;
                        lease.Ready = result.Ok;
                        if (!result.Ok && !lease.Token.IsCancellationRequested)
                            ApplicationLog.Write("RDP", $"资源管理器右键菜单未就绪 · {(remote == null ? "本机" : "会话")}");
                        _view?.SetStatus(result.Message);
                        Refresh();
                    }), path => _ = dispatcher.InvokeAsync(() => Receive(lease, path)), lease.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lease.Token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (!lease.Token.IsCancellationRequested)
                    ApplicationLog.Write("RDP", $"资源管理器菜单通道失败 · {(remote == null ? "本机" : "会话")} · {ex.GetType().Name}");
                if (!dispatcher.HasShutdownStarted)
                    _ = dispatcher.InvokeAsync(() => _view?.SetStatus("无法添加资源管理器右键菜单。"));
            }
            finally
            {
                lease.Dispose();
                if (!dispatcher.HasShutdownStarted)
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        if (_leases.GetValueOrDefault(id) != lease) return;
                        _leases.Remove(id);
                        _incoming.Remove(id);
                        Refresh();
                    });
            }
        }
    }

    private void Receive(MenuLease lease, string path)
    {
        if (_lifetime is not { IsCancellationRequested: false } || lease.Token.IsCancellationRequested ||
            _leases.GetValueOrDefault(lease.Session?.SessionId ?? 0) != lease || !lease.Ready) return;
        if (!SessionExplorer.TryNormalizePath(path, out path))
        {
            _view?.SetStatus(SessionExplorer.InvalidPath);
            return;
        }
        if (lease.Session is { } source)
        {
            // An RDP user's choice never activates a window in the owner's session.
            bool first = !_incoming.ContainsKey(source.SessionId);
            _incoming[source.SessionId] = new(Guid.NewGuid(), source, path, DateTimeOffset.UtcNow.AddMinutes(2));
            if (first) LogBus.Info("RDP 资源管理器有地址等待确认", source.Caption);
            _view?.SetStatus("有会话提交了一个地址，等待你确认。");
            Refresh();
            return;
        }
        _ = ChooseAndSendAsync(path, lease.Token);
    }

    private async Task ChooseAndSendAsync(string path, CancellationToken ct)
    {
        if (_confirmingLocal) return;
        var sessions = SessionExplorerService.MenuSessions();
        if (sessions.Length == 0)
        {
            ShowLocalMessage("没有已认证且在同一台 Windows 上的 RDP 会话。");
            return;
        }
        _confirmingLocal = true;
        try
        {
            var picker = new ComboBox { ItemsSource = sessions, DisplayMemberPath = "Caption", Margin = new Thickness(0, 8, 0, 12) };
            var dialog = new Window
            {
                Title = "选择接收地址的 RDP 会话",
                Owner = Application.Current.MainWindow is { IsVisible: true } parent ? parent : null,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, Width = 410, SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize
            };
            _selectionDialog = dialog;
            dialog.SetResourceReference(Control.BackgroundProperty, "WindowBackground");
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(Text(path));
            panel.Children.Add(picker);
            var commands = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var send = Button("发送地址");
            send.IsEnabled = false;
            picker.SelectionChanged += (_, _) => send.IsEnabled = picker.SelectedItem != null;
            send.Click += (_, _) => dialog.DialogResult = true;
            commands.Children.Add(send);
            var cancel = Button("取消");
            cancel.IsCancel = true;
            commands.Children.Add(cancel);
            panel.Children.Add(commands);
            dialog.Content = panel;
            using var close = ct.Register(() => _ = dialog.Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Close(); }));
            if (dialog.ShowDialog() != true || picker.SelectedItem is not SessionExplorerService.MenuSession target) return;
            var result = await SessionExplorerService.OpenInSessionAsync(target.Account, target.SessionId, path, ct);
            ct.ThrowIfCancellationRequested();
            if (!result.Ok) ApplicationLog.Write("RDP", "资源管理器投送失败 · 本机到会话");
            ShowLocalMessage(result.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ApplicationLog.Write("RDP", $"资源管理器投送失败 · 本机到会话 · {error.GetType().Name}");
            ShowLocalMessage("投送失败，请检查接收会话是否仍然可用。");
        }
        finally { _selectionDialog = null; _confirmingLocal = false; }
    }

    private static void ShowLocalMessage(string message)
    {
        if (Application.Current.MainWindow is { IsVisible: true } owner)
            MessageBox.Show(owner, message, "RDP 资源管理器", MessageBoxButton.OK);
        else
            MessageBox.Show(message, "RDP 资源管理器", MessageBoxButton.OK);
    }

    private async Task ResolveIncomingAsync(TransferRequest request, bool accept)
    {
        if (_incoming.GetValueOrDefault(request.Source.SessionId)?.Id != request.Id ||
            _leases.GetValueOrDefault(request.Source.SessionId) is not { Ready: true } lease ||
            lease.Token.IsCancellationRequested || _lifetime is not { IsCancellationRequested: false }) return;
        _incoming.Remove(request.Source.SessionId);
        Refresh();
        if (!accept || request.Expires <= DateTimeOffset.UtcNow) return;
        var ct = lease.Token;
        try
        {
            var result = await SessionExplorerService.OpenOnThisDesktopAsync(request.Source.Account,
                request.Source.SessionId, request.Path, ct);
            ct.ThrowIfCancellationRequested();
            if (!result.Ok) ApplicationLog.Write("RDP", "资源管理器投送失败 · 会话到本机");
            _view?.SetStatus(result.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ApplicationLog.Write("RDP", $"资源管理器投送失败 · 会话到本机 · {error.GetType().Name}");
            _view?.SetStatus("投送失败，请检查来源会话是否仍然可用。");
        }
    }

    private static TextBlock Text(string value)
    {
        var item = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        item.SetResourceReference(TextBlock.StyleProperty, "Caption");
        return item;
    }

    private static Button Button(string label)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4), Padding = new Thickness(10, 5, 10, 5) };
        button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        return button;
    }

    private sealed class RdpExplorerView : ScrollViewer
    {
        private readonly RdpExplorerPlugin _owner;
        private readonly ComboBox _sessions = new() { DisplayMemberPath = "Caption", MinWidth = 190 };
        private readonly Button _local = Button("添加本机右键菜单");
        private readonly Button _remote = Button("添加会话右键菜单");
        private readonly ListBox _requests = new() { DisplayMemberPath = "Caption", MaxHeight = 190 };
        private readonly TextBlock _path = Text("");
        private readonly TextBlock _status = Text("");
        private readonly Button _approve = Button("在本机打开或定位");
        private readonly Button _decline = Button("拒绝");

        internal RdpExplorerView(RdpExplorerPlugin owner)
        {
            _owner = owner;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            var body = new StackPanel { Margin = new Thickness(20) };
            var title = Text("RDP 资源管理器");
            title.SetResourceReference(TextBlock.StyleProperty, "Title");
            body.Children.Add(title);
            body.Children.Add(Text("为当前用户或选定 RDP 会话添加菜单。在 Windows 11 中通过资源管理器的「显示更多选项」使用。"));
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 6) };
            actions.Children.Add(_local);
            var refresh = Button("刷新会话");
            refresh.Click += (_, _) => _owner.Refresh();
            actions.Children.Add(refresh);
            body.Children.Add(actions);
            var remotes = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            _sessions.Margin = new Thickness(0, 0, 8, 4);
            remotes.Children.Add(_sessions);
            remotes.Children.Add(_remote);
            body.Children.Add(remotes);
            body.Children.Add(Text("等待本机确认的地址"));
            body.Children.Add(_requests);
            _path.Margin = new Thickness(0, 5, 0, 8);
            body.Children.Add(_path);
            var decisions = new WrapPanel();
            decisions.Children.Add(_approve);
            decisions.Children.Add(_decline);
            body.Children.Add(decisions);
            body.Children.Add(_status);
            Content = body;

            _local.Click += (_, _) => _owner.ToggleMenu(null);
            _remote.Click += (_, _) => { if (_sessions.SelectedItem is SessionExplorerService.MenuSession session) _owner.ToggleMenu(session); };
            _sessions.SelectionChanged += (_, _) => UpdateControls();
            _requests.SelectionChanged += (_, _) => UpdateControls();
            _approve.Click += async (_, _) =>
            {
                if (_requests.SelectedItem is TransferRequest item) await _owner.ResolveIncomingAsync(item, accept: true);
            };
            _decline.Click += async (_, _) =>
            {
                if (_requests.SelectedItem is TransferRequest item) await _owner.ResolveIncomingAsync(item, accept: false);
            };
            Loaded += (_, _) => _owner.Refresh();
            UpdateControls();
        }

        internal void SetStatus(string text) => _status.Text = text;

        internal void Refresh(SessionExplorerService.MenuSession[] sessions, TransferRequest[] requests)
        {
            var session = _sessions.SelectedItem as SessionExplorerService.MenuSession;
            var request = _requests.SelectedItem as TransferRequest;
            _sessions.ItemsSource = sessions;
            _sessions.SelectedItem = session == null ? null : sessions.FirstOrDefault(item =>
                item.SessionId == session.SessionId && item.Account.Id == session.Account.Id);
            _requests.ItemsSource = requests;
            _requests.SelectedItem = requests.FirstOrDefault(item => item.Id == request?.Id);
            UpdateControls();
        }

        private void UpdateControls()
        {
            _local.Content = _owner.LeaseCaption(0) + "（本机）";
            var session = _sessions.SelectedItem as SessionExplorerService.MenuSession;
            _remote.IsEnabled = session != null;
            _remote.Content = session == null ? "添加会话右键菜单" : _owner.LeaseCaption(session.SessionId) + "（会话）";
            var request = _requests.SelectedItem as TransferRequest;
            _path.Text = request?.Path ?? "";
            _approve.IsEnabled = _decline.IsEnabled = request != null;
        }
    }
}
