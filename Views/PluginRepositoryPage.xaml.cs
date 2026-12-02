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
        private int _category;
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

        private void Category_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int category)) return;
            _category = category;
            CloseModule();
            RefreshSnapshot();
        }

        private static int CategoryFor(DesktopPluginInfo info) => info.Category switch
        {
            "soullink" => 0, "official-data" => 1, "bgi" => 2, "communications" => 3,
            _ => LegacyCategory(info.Id)
        };

        private static int LegacyCategory(string id) => id switch
        {
            DesktopPlugins.PrimarySessionRemoteId or BgiTrust.ModuleId or MessageSubscriptions.ModuleId or ExperimentalModule.Id or "time-calibration" => 0,
            MiyousheModules.DomesticId or MiyousheModules.OverseasId => 1,
            "qq-bot" => 3,
            _ => 2
        };

        private static int CategoryOrder(string id) => id == MiyousheModules.DomesticId ? 0 : 1;

        private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RunAsync();

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow { CanOpen: true } row }) return;
            if (row.Id is MessageSubscriptions.ModuleId or MessageSubscriptions.QqId)
            {
                (Window.GetWindow(this) as MainWindow)?.NavigateToMessages(row.Id);
                return;
            }
            if (row.Id is MiyousheModules.DomesticId or MiyousheModules.OverseasId)
            {
                (Window.GetWindow(this) as MainWindow)?.NavigateToMiyoushe(
                    row.Id == MiyousheModules.DomesticId ? "cn" : "os");
                return;
            }
            OpenModule(row.Id, row.Name);
        }

        internal void OpenModule(string id, string name)
        {
            if (!_active || DesktopPlugins.GetActive(id) == null) return;
            CloseModule();
            _moduleId = id;
            ModuleTitle.Text = name;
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
                    ModuleContent.Content = "正在切换模块版本…";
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

        private void Rollback_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PluginRow { CanRollback: true } row })
                _ = RunAsync((row, DesktopPluginAction.Rollback));
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || _operation != null || sender is not Button { DataContext: PluginRow { Installed: true } row })
                return;

            var dialog = new AppDialog("删除模块", $"确定删除「{row.Name}」？", confirmation: true, danger: true)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() == true)
                _ = RunAsync((row, DesktopPluginAction.Delete));
        }

        private async Task RunAsync((PluginRow Row, DesktopPluginAction Action)? request = null)
        {
            if (!_active || _operation != null) return;
            if (request is { Action: DesktopPluginAction.Download or DesktopPluginAction.Update or DesktopPluginAction.Enable or DesktopPluginAction.Rollback }
                && !DesktopPlugins.IsSignedIn)
                return;

            using var operation = new CancellationTokenSource();
            _operation = operation;
            var cancellation = operation.Token;
            RefreshButton.IsEnabled = PluginList.IsEnabled = false;
            SetOperationStatus(request is { } pending
                ? $"正在{ActionText(pending.Action)}「{pending.Row.Name}」…"
                : "正在加载模块仓库…");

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
                        var updated = change.Action == DesktopPluginAction.Update
                            ? DesktopPlugins.Snapshot().FirstOrDefault(plugin => plugin.Id == change.Row.Id)
                            : null;
                        if (updated?.Error is { } updateError)
                        {
                            result = updateError;
                            actionFailed = true;
                        }
                        else
                        {
                            result = updated?.UpdatePending == true
                                ? $"「{change.Row.Name}」新版已下载"
                                : $"「{change.Row.Name}」已{action}";
                        }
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
                string loadError = $"加载模块失败。{ex.Message}";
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
            var categories = new[] { SoulLinkTab, OfficialTab, BgiTab, CommunicationsTab };
            for (int i = 0; i < categories.Length; i++)
                categories[i].SetResourceReference(ForegroundProperty, i == _category ? "DesktopAccent" : "TextPrimary");
            var plugins = DesktopPlugins.Snapshot().Where(plugin => CategoryFor(plugin) == _category)
                .OrderBy(plugin => CategoryOrder(plugin.Id)).ToArray();
            bool signedIn = DesktopPlugins.IsSignedIn;
            LoginNotice.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            PluginList.ItemsSource = plugins.Select(plugin => new PluginRow(plugin, signedIn)).ToArray();
            string? catalogError = signedIn ? DesktopPlugins.CatalogError : null;
            CatalogStatus.Text = catalogError;
            CatalogStatus.Visibility = string.IsNullOrWhiteSpace(catalogError) ? Visibility.Collapsed : Visibility.Visible;
            EmptyState.Visibility = plugins.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyStateText.Text = signedIn && string.IsNullOrWhiteSpace(catalogError)
                ? "仓库暂时没有模块。"
                : "本机暂无已下载的模块。";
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
            DesktopPluginAction.Rollback => "回退",
            DesktopPluginAction.Enable => "启用",
            DesktopPluginAction.Disable => "停用",
            DesktopPluginAction.Delete => "删除",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        private sealed class PluginRow(DesktopPluginInfo plugin, bool signedIn)
        {
            public string Id => plugin.Id;
            public string Name => plugin.Name;
            public string Description => plugin.Description ?? (Id switch
            {
                DesktopPlugins.MojanId => "在联机大厅管理多个 Windows 会话，可查看队友、安排发车和挂机占位。",
                DesktopPlugins.RouteUpdateId => "为所选会话下载已发布的 BGI 路线包，可手动更新或按计划更新。",
                DesktopPlugins.RouteUploadId => "将本地 ZIP 路线包发布到路线仓库，供其他会话下载更新。发布需要管理员授权。",
                MiyousheModules.DomesticId => "绑定国服角色，设置米游社自动签到，查看签到结果和原神旅行札记的历史摩拉、原石收益。",
                MiyousheModules.OverseasId => "通过 HoYoLAB 绑定国际服角色，管理签到，查看旅行札记的历史摩拉、原石收益。",
                DesktopPlugins.PrimarySessionRemoteId => "从手机或网页查看和操作运行 SoulLink 的 Windows 主桌面。停用模块或退出账号即停止主桌面远控。",
                "bgi-trusted-update" => "在 BGI 更新页授权好友为指定设备或会话更新 BetterGI，可分别添加或撤销授权。",
                "message-subscriptions" => "按账号订阅签到、任务和收益，在 Android 通知栏接收提醒。启用对应联机模块后可订阅发车通知。",
                ExperimentalModule.Id => "启用 RDP 主会话光标保护、文件拖放及 BGI 更新后恢复原任务的选项，同时接收 SoulLink 补丁测试版和正式版更新。",
                "qq-bot" => "绑定 QQ 机器人，在 QQ 中接收订阅通知、查看已授权会话并调用快捷动作。",
                "time-calibration" => "选择阿里云、国家授时中心或微软，按每日时刻或间隔校准本机时间，可查看偏差和校准结果。",
                _ => "",
            });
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
            public bool CanRollback => signedIn && plugin.RollbackVersion != null;
            public string RollbackText => $"回退到 {plugin.RollbackVersion}";
            public bool CanOpen => Running && Id != BgiTrust.ModuleId && DesktopPlugins.OpensInRepository(Id);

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
