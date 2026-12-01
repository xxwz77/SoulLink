using SoulLink.Services;
using SoulLink.Plugins;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Views
{
    public partial class PluginRepositoryPage : UserControl
    {
        private bool _active;
        private CancellationTokenSource? _operation;
        private (string Endpoint, string Username, bool SignedIn) _account;
        private string? _moduleId;
        private ISoulLinkDesktopPlugin? _module;

        public PluginRepositoryPage() => InitializeComponent();

        internal void OnPageActivated()
        {
            if (_active) return;
            _active = true;
            DesktopPlugins.Changed += RefreshSnapshot;
            RefreshSnapshot();
            _ = RunAsync();
        }

        internal void OnPageDeactivated()
        {
            if (!_active) return;
            _active = false;
            DesktopPlugins.Changed -= RefreshSnapshot;
            _operation?.Cancel();
            CloseModule();
        }

        internal void OnAccountChanged(string endpoint, string username)
        {
            var account = (endpoint, username, DesktopPlugins.IsSignedIn);
            if (_account == account) return;

            _account = account;
            CloseModule();
            LoginNotice.Visibility = _account.SignedIn ? Visibility.Collapsed : Visibility.Visible;
            CatalogStatus.Visibility = EmptyState.Visibility = Visibility.Collapsed;
            PluginList.ItemsSource = null;

            if (!_active) return;
            if (_operation is { } operation)
                operation.Cancel();
            else
                _ = RunAsync();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RunAsync();

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow { CanOpen: true } row }) return;
            CloseModule();
            _moduleId = row.Id;
            ModuleTitle.Text = row.Name;
            RepositoryCards.Visibility = Visibility.Collapsed;
            ModuleWorkspace.Visibility = Visibility.Visible;
            SetOperationStatus(null);
            RefreshOpenModule();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => CloseModule();

        private void CloseModule()
        {
            _moduleId = null;
            DetachModuleView();
            ModuleWorkspace.Visibility = Visibility.Collapsed;
            RepositoryCards.Visibility = Visibility.Visible;
        }

        private void DetachModuleView()
        {
            var view = ModuleContent.Content as FrameworkElement;
            var plugin = _module;
            _module = null;
            ModuleContent.Content = null;
            if (plugin == null || view == null) return;
            try { plugin.SetLobbyViewActive(view, false); }
            catch (Exception ex) { App.AppendErrorLog("PluginRepositoryPage.DeactivateModule", ex); }
        }

        private void RefreshOpenModule()
        {
            if (_moduleId is not { } id) return;
            var plugin = DesktopPlugins.GetActive(id);
            if (plugin != null && ReferenceEquals(plugin, _module)) return;
            DetachModuleView();
            if (plugin == null)
            {
                if (DesktopPlugins.IsReplacingModule(id) && DesktopPlugins.IsSignedIn)
                    ModuleContent.Content = "正在切换插件版本…";
                else
                    CloseModule();
                return;
            }
            try
            {
                FrameworkElement view = DesktopPlugins.CreateModuleView(plugin);
                _module = plugin;
                ModuleContent.Content = view;
                plugin.SetLobbyViewActive(view, true);
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("PluginRepositoryPage.OpenModule", ex);
                CloseModule();
                SetOperationStatus($"「{ModuleTitle.Text}」暂时无法打开。", error: true);
            }
        }

        private void LoginSettings_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow window)
                window.NavigateTo("settings");
        }

        private void Package_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PluginRow { CanDownloadOrUpdate: true } row })
                _ = RunAsync((row, row.PackageAction));
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PluginRow { CanToggle: true } row })
                _ = RunAsync((row, row.ToggleAction));
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || _operation != null || sender is not Button { DataContext: PluginRow { Installed: true } row })
                return;

            var dialog = new AppDialog("删除插件", $"确定删除「{row.Name}」？", confirmation: true, danger: true)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() == true)
                _ = RunAsync((row, DesktopPluginAction.Delete));
        }

        private async Task RunAsync((PluginRow Row, DesktopPluginAction Action)? request = null)
        {
            if (!_active || _operation != null) return;
            if (request is { Action: DesktopPluginAction.Download or DesktopPluginAction.Update or DesktopPluginAction.Enable }
                && !DesktopPlugins.IsSignedIn)
                return;

            using var operation = new CancellationTokenSource();
            _operation = operation;
            var cancellation = operation.Token;
            RefreshButton.IsEnabled = PluginList.IsEnabled = false;
            SetOperationStatus(request is { } pending
                ? $"正在{ActionText(pending.Action)}「{pending.Row.Name}」…"
                : "正在加载插件仓库…");

            string? result = null;
            bool actionFailed = false;
            try
            {
                if (request is { } change)
                {
                    string action = ActionText(change.Action);
                    try
                    {
                        await DesktopPlugins.ApplyAsync(change.Row.Id, change.Action, cancellation);
                        bool updatePending = change.Action == DesktopPluginAction.Update &&
                            DesktopPlugins.Snapshot().Any(plugin => plugin.Id == change.Row.Id && plugin.UpdatePending);
                        result = updatePending
                            ? $"「{change.Row.Name}」新版已下载"
                            : $"「{change.Row.Name}」已{action}";
                    }
                    catch (Exception ex) when (!cancellation.IsCancellationRequested)
                    {
                        result = $"{action}「{change.Row.Name}」失败。{ex.Message}";
                        actionFailed = true;
                    }
                }
                else
                {
                    await DesktopPlugins.ListAsync(cancellation);
                }

                cancellation.ThrowIfCancellationRequested();
                RefreshSnapshot();
                SetOperationStatus(result, actionFailed);
            }
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                // 重新打开页面时刷新，避免显示已经取消的操作结果。
            }
            catch (Exception ex)
            {
                string loadError = $"加载插件失败。{ex.Message}";
                SetOperationStatus(result == null ? loadError : result + Environment.NewLine + loadError, error: true);
            }
            finally
            {
                _operation = null;
                RefreshButton.IsEnabled = PluginList.IsEnabled = true;
                if (_active && cancellation.IsCancellationRequested)
                    _ = RunAsync();
            }
        }

        private void RefreshSnapshot()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshSnapshot);
                return;
            }
            if (!_active) return;

            RefreshOpenModule();
            var plugins = DesktopPlugins.Snapshot();
            bool signedIn = DesktopPlugins.IsSignedIn;
            LoginNotice.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            PluginList.ItemsSource = plugins.Select(plugin => new PluginRow(plugin, signedIn)).ToArray();
            string? catalogError = signedIn ? DesktopPlugins.CatalogError : null;
            CatalogStatus.Text = catalogError;
            CatalogStatus.Visibility = string.IsNullOrWhiteSpace(catalogError) ? Visibility.Collapsed : Visibility.Visible;
            EmptyState.Visibility = plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyStateText.Text = signedIn && string.IsNullOrWhiteSpace(catalogError)
                ? "仓库暂时没有插件。"
                : "本机暂无已下载的插件。";
        }

        private void SetOperationStatus(string? text, bool error = false)
        {
            OperationStatus.Text = text;
            OperationStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            OperationStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
        }

        private static string ActionText(DesktopPluginAction action) => action switch
        {
            DesktopPluginAction.Download => "下载",
            DesktopPluginAction.Update => "更新",
            DesktopPluginAction.Enable => "启用",
            DesktopPluginAction.Disable => "停用",
            DesktopPluginAction.Delete => "删除",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        private sealed class PluginRow(DesktopPluginInfo plugin, bool signedIn)
        {
            public string Id => plugin.Id;
            public string Name => plugin.Name;
            public string Description => Id switch
            {
                DesktopPlugins.MojanId => "启用后，可在联机大厅集中管理多个 Windows 会话的上线、发车和挂机占位，无需为每个账号单独启动莫酱客户端。",
                DesktopPlugins.RouteUpdateId => "从 SoulLink 中转服务器获取已发布的路线包，支持手动或定时更新多个会话的路线。",
                DesktopPlugins.RouteUploadId => "选择 ZIP 路线包并发布到 SoulLink 中转服务器。使用此模块需要管理员单独授权。",
                _ => "",
            };
            public string FeedbackNotice => "本版本问题请反馈给 SoulLink，勿向莫酱反馈";
            public bool HasDescription => Description.Length != 0;
            public Visibility FeedbackNoticeVisibility => Id == DesktopPlugins.MojanId ? Visibility.Visible : Visibility.Collapsed;
            public bool Installed => plugin.InstalledVersion != null;
            public bool Running => plugin.Running;
            public bool UpdatePending => plugin.UpdatePending;
            public string? StatusDetail => plugin.StatusDetail;
            public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);
            public string? Error => plugin.Error;
            public bool HasError => !string.IsNullOrWhiteSpace(Error);

            public bool HasDownloadOrUpdate => signedIn && plugin.Version != null &&
                (!Installed || (Version.TryParse(plugin.Version, out var latest) &&
                    Version.TryParse(plugin.InstalledVersion, out var installed) && latest > installed));
            public bool CanDownloadOrUpdate => HasDownloadOrUpdate && plugin.Compatible;
            public bool CanToggle => Installed && (plugin.Enabled || (signedIn && plugin.CanEnable));
            public bool CanOpen => Running && DesktopPlugins.OpensInRepository(Id);

            public DesktopPluginAction PackageAction => Installed ? DesktopPluginAction.Update : DesktopPluginAction.Download;
            public DesktopPluginAction ToggleAction => plugin.Enabled ? DesktopPluginAction.Disable : DesktopPluginAction.Enable;
            public string PackageActionText => ActionText(PackageAction);
            public string ToggleActionText => ActionText(ToggleAction);

            public string Versions
            {
                get
                {
                    var versions = new List<string>(3);
                    if (plugin.InstalledVersion is { } installed) versions.Add($"已下载 {installed}");
                    if (plugin.RunningVersion is { } running) versions.Add($"运行版本 {running}");
                    if (plugin.Version is { } latest && latest != plugin.InstalledVersion)
                        versions.Add($"仓库版本 {latest}");
                    return string.Join(" · ", versions);
                }
            }

            public string Status => UpdatePending ? "新版已下载，等待切换"
                : HasError ? "运行异常"
                : Running ? "运行中"
                : plugin.Enabled && !signedIn ? "登录后启用"
                : plugin.Enabled ? "已启用"
                : Installed ? "已停用"
                : "未下载";
        }
    }
}
