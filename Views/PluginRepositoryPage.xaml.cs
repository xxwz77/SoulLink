using SoulLink.Services;
using SoulLink.Plugins;
using SoulLink.Controls;
using SoulLink.ModuleSdk;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SoulLink.Views
{
    public partial class PluginRepositoryPage : UserControl
    {
        private bool _active;
        private CancellationTokenSource? _operation;
        private CancellationTokenSource? _developerKitOperation;
        private (string Endpoint, string Username, bool SignedIn) _account;
        private const string CategoryRegion = ModuleLayoutSettings.RepositoryCategories;
        private bool ShowingClients => _category == ModuleLayoutSettings.ClientCategory && Query.Length == 0;
        private string Query => RepositoryQuery.Text.Trim();
        private PluginRow[] _categoryRows = [];
        private string _category = "soullink";
        private readonly Button[] _categoryTabs;
        private string? _moduleId;
        private string? _detailsId;
        private ISoulLinkDesktopPlugin? _module;
        private (string Id, string ButtonName)? _returnFocus;

        public PluginRepositoryPage()
        {
            InitializeComponent();
            RefreshAutoUpdateButton();
            MobileClientCards.ItemsSource = _mobileClients;
            _categoryTabs = [SoulLinkTab, ClientTab, OfficialTab, BgiTab, ExecutorTab, CommunicationsTab];
            foreach (var tab in _categoryTabs)
            {
                tab.ToolTip = "拖动调整顺序，或按 Ctrl 加方向键移动";
                ModuleOrderDrag.Attach(tab, CategoryRegion, (string)tab.Tag,
                    () => CategoryTabs.Children.Cast<Button>().Select(item => (string)item.Tag).ToArray(), RefreshCategories);
            }
        }

        internal void OnPageActivated()
        {
            if (_active) return;
            ResetFilters();
            _active = true;
            RefreshAutoUpdateButton();
            RefreshDeveloperKit();
            _category = OrderedCategoryIds()[0];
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
            _developerKitOperation?.Cancel();
            StopClientVersions();
            _remoteClientOperation?.Cancel();
            _coopClientOperation?.Cancel();
            foreach (var client in _mobileClients) client.Operation?.Cancel();
            CloseModule();
            _returnFocus = null;
        }

        internal void OnAccountChanged(string endpoint, string username)
        {
            var account = (endpoint, username, DesktopPlugins.IsSignedIn);
            if (_account == account) return;

            _developerKitOperation?.Cancel();
            _account = account;
            CloseModule();
            _returnFocus = null;
            LoginNotice.Visibility = _account.SignedIn ? Visibility.Collapsed : Visibility.Visible;
            CatalogStatus.Visibility = EmptyState.Visibility = Visibility.Collapsed;
            PluginList.ItemsSource = null;
            _categoryRows = [];

            if (!_active) return;
            if (_operation is { } operation)
                operation.Cancel();
            else
                _ = RunAsync();
        }

        private void Category_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string category }) SelectCategory(category);
        }

        internal void SelectCategory(string category)
        {
            ResetFilters();
            _category = category;
            CloseModule();
            _returnFocus = null;
            RefreshSnapshot();
        }

        private void ResetFilters()
        {
            RepositoryQuery.TextChanged -= RepositoryQuery_Changed;
            RepositoryQuery.Clear();
            RepositoryQuery.TextChanged += RepositoryQuery_Changed;
            FilterAll.IsChecked = true;
            RepositoryCards.ScrollToTop();
        }

        private void RepositoryQuery_Changed(object sender, TextChangedEventArgs e)
        {
            if (!_active) return;
            FilterAll.IsChecked = true;
            Filter_Click(sender, e);
        }

        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            if (ModuleWorkspace.IsVisible) CloseModule();
            RepositoryCards.ScrollToTop();
            RefreshSnapshot();
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            RepositoryQuery.Clear();
            RepositoryQuery.Focus();
        }

        private void ResetCategoryOrder_Click(object sender, RoutedEventArgs e)
        {
            ModuleLayoutSettings.Reset(CategoryRegion);
            RefreshCategories();
        }

        private void RefreshCategories()
        {
            var focused = _categoryTabs.FirstOrDefault(tab => tab.IsKeyboardFocusWithin);
            if (ResetCategoryOrderButton.IsKeyboardFocusWithin && !ModuleLayoutSettings.HasOrder(CategoryRegion))
                focused = _categoryTabs.First(tab => (string)tab.Tag == _category);

            var order = OrderedCategoryIds();
            for (int i = 0; i < order.Length; i++)
            {
                var tab = _categoryTabs.First(item => (string)item.Tag == order[i]);
                bool selected = Query.Length == 0 && order[i] == _category;
                tab.SetResourceReference(ForegroundProperty, selected ? "DesktopAccent" : "TextSecondary");
                if (selected) tab.SetResourceReference(BackgroundProperty, "DesktopSelection");
                else tab.ClearValue(BackgroundProperty);
                tab.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                if (CategoryTabs.Children[i] == tab) continue;
                CategoryTabs.Children.Remove(tab);
                CategoryTabs.Children.Insert(i, tab);
            }
            ResetCategoryOrderButton.IsEnabled = ModuleLayoutSettings.HasOrder(CategoryRegion);
            if (focused != null && !focused.IsKeyboardFocusWithin) focused.Focus();
        }

        private string[] OrderedCategoryIds() => ModuleLayoutSettings.Order(CategoryRegion, _categoryTabs.Select(tab => (string)tab.Tag));

        private static string CategoryFor(DesktopPluginInfo info) => DesktopModuleEntries.RepositoryCategory(info) switch
        {
            "executor" => "executor",
            "soullink" or "official-data" or "bgi" or "communications" => info.Category!,
            _ => info.Id switch
            {
                DesktopPlugins.PrimarySessionRemoteId or BgiTrust.ModuleId or MessageSubscriptions.ModuleId or
                    ExperimentalModule.Id or RdpFileDropModule.Id or "time-calibration" or "rdp-explorer" => "soullink",
                MiyousheModules.DomesticId or MiyousheModules.OverseasId => "official-data",
                "qq-bot" => "communications",
                _ => "bgi",
            },
        };

        private static int CategoryOrder(string id) => id == MiyousheModules.DomesticId ? 0 : 1;

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_clientVersions != null)
            {
                StopClientVersions();
                LoadClientVersions();
            }
            _ = RunAsync();
        }

        private void AutoUpdate_Click(object sender, RoutedEventArgs e) =>
            SaveAutoUpdateSettings(AutoUpdateButton.IsChecked == true);

        private void ModuleUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox { DataContext: PluginRow { CanAutoUpdate: true } row } box)
                SetUpdates(new[] { row }, box.IsChecked == true);
        }

        private void SelectAllAutoUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (!ShowingClients && Query.Length == 0)
                SetUpdates(_categoryRows.Where(r => r.CanAutoUpdate), CategoryUpdates.IsChecked == true);
        }

        private void SetUpdates(IEnumerable<PluginRow> rows, bool on)
        {
            var settings = App.Config.Settings;
            var selected = (settings.AutoUpdateDesktopModuleIds ??
                DesktopPlugins.Snapshot().Where(p => p.InstalledVersion != null && !p.ManualOnly).Select(p => p.Id).ToList())
                .ToHashSet(StringComparer.Ordinal);
            foreach (var row in rows)
                if (on) selected.Add(row.Id); else selected.Remove(row.Id);
            settings.AutoUpdateDesktopModuleIds = selected.OrderBy(id => id, StringComparer.Ordinal).ToList();
            SaveAutoUpdateSettings(on || settings.AutoUpdateDesktopModules && selected.Count > 0);
        }

        private void SaveAutoUpdateSettings(bool enabled)
        {
            App.Config.Settings.AutoUpdateDesktopModules = enabled;
            ConfigStore.Save(App.Config);
            RefreshSnapshot();
            RefreshAutoUpdateButton();
            DesktopPlugins.AutoUpdateSettingChanged();
        }

        private void RefreshAutoUpdateButton()
        {
            AutoUpdateButton.IsChecked = App.Config.Settings.AutoUpdateDesktopModules;
            var rows = _categoryRows.Where(r => r.CanAutoUpdate).ToArray();
            CategoryUpdates.IsEnabled = rows.Length > 0;
            int count = rows.Count(r => r.UpdateSelected);
            CategoryUpdates.IsChecked = count == 0 ? false : count == rows.Length ? true : null;
        }

        private void RefreshDeveloperKit()
        {
            string? installed = CommunityDeveloperKit.InstalledDirectory();
            bool busy = _developerKitOperation != null;
            DeveloperKitAction.Text = busy ? "正在检查并下载…" : installed == null ? "点击下载开发资料" : "点击打开文件夹";
            DeveloperKitLocation.Text = installed == null
                ? $"下载位置　{CommunityDeveloperKit.Root}"
                : $"文件位置　{installed}";
            DeveloperKitCard.IsEnabled = !busy;
            UpdateDeveloperKit.IsEnabled = installed != null && !busy;
            DeveloperKitCard.ToolTip = installed == null ? "点击下载开发教程、接口说明和示例" : "点击打开文件夹，右键检查更新";
            System.Windows.Automation.AutomationProperties.SetName(DeveloperKitCard, $"第三方模块开发，{DeveloperKitAction.Text}");
        }

        private async void OpenDeveloperKit_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || _developerKitOperation != null) return;
            if (CommunityDeveloperKit.InstalledDirectory() is not { } installed)
            {
                await DownloadDeveloperKitAsync();
                return;
            }
            try
            {
                using var folder = Process.Start(new ProcessStartInfo(installed) { UseShellExecute = true });
                DeveloperKitStatus.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ShowDeveloperKitStatus($"无法打开文件夹。{ex.Message}", error: true);
            }
        }

        private async void UpdateDeveloperKit_Click(object sender, RoutedEventArgs e) => await DownloadDeveloperKitAsync();

        private async Task DownloadDeveloperKitAsync()
        {
            if (!_active || _developerKitOperation != null) return;
            if (!DesktopPlugins.IsSignedIn)
            {
                ShowDeveloperKitStatus("登录 SoulLink 账号后即可下载开发资料。", error: true);
                return;
            }
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(RemoteLink.DesktopPluginAccountLifetime);
            _developerKitOperation = operation;
            DeveloperKitStatus.Visibility = Visibility.Collapsed;
            RefreshDeveloperKit();
            try
            {
                await CommunityDeveloperKit.DownloadAsync(operation.Token);
                if (!operation.IsCancellationRequested)
                    ShowDeveloperKitStatus("最新版开发资料已就绪。", error: false);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!operation.IsCancellationRequested)
                    ShowDeveloperKitStatus($"开发资料下载失败，可重试。{ex.Message}", error: true);
            }
            finally
            {
                _developerKitOperation = null;
                if (_active) RefreshDeveloperKit();
            }
        }

        private void ShowDeveloperKitStatus(string text, bool error)
        {
            DeveloperKitStatus.Text = text;
            DeveloperKitStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
            DeveloperKitStatus.Visibility = Visibility.Visible;
        }

        private void Import_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || _operation != null) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入经审核的社区模块或官方手动发布包",
                Filter = $"SoulLink 模块包 (*{CommunityModulePackage.OfflineExtension})|*{CommunityModulePackage.OfflineExtension}",
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                _ = RunAsync(importPath: dialog.FileName);
        }

        private void ModuleCard_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow row } button) return;
            _returnFocus = (row.Id, button.Name);
            if (row.OpensSettings && TryOpenDestination(row)) return;
            ShowDetails(row);
        }

        private bool TryOpenDestination(PluginRow row) => row.CanNavigate && (Window.GetWindow(this) is MainWindow window
            ? window.TryNavigateToModule(row.Id, row.Name) : OpenModule(row.Id, row.Name));

        private void ModuleDetails_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow row } button) return;
            _returnFocus = (row.Id, button.Name);
            ShowDetails(row);
        }

        private void OpenChangelog_Click(object sender, RoutedEventArgs e)
        {
            if (!_active) return;
            if (ReferenceEquals(sender, WorkspaceChangelog))
            {
                if ((_detailsId ?? _moduleId) is { } id)
                    ModuleChangelogWindow.ShowFor(this, id, ModuleTitle.Text);
            }
            else if (sender is Button { DataContext: PluginRow row })
                ModuleChangelogWindow.ShowFor(this, row.Id, row.Name);
        }

        private void OpenDestination_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow row } || TryOpenDestination(row)) return;
            ShowDetails(row);
            SetOperationStatus("模块入口暂不可用，请检查模块当前状态。", error: true);
        }

        private void ShowDetails(PluginRow row)
        {
            CloseModule();
            _detailsId = row.Id;
            ModuleTitle.Text = row.Name;
            AutomationProperties.SetName(WorkspaceChangelog, row.ChangelogActionName);
            RepositoryCards.Visibility = ModuleContent.Visibility = Visibility.Collapsed;
            ModuleDetails.DataContext = row;
            ModuleDetails.Visibility = ModuleWorkspace.Visibility = Visibility.Visible;
            ModuleDetails.ScrollToTop();
            SetOperationStatus(null);
            BackToRepository.Focus();
        }

        private void Pin_Click(object sender, RoutedEventArgs e)
        {
            if (!_active || sender is not Button { DataContext: PluginRow { CanPin: true } row }) return;
            bool pinned = !row.Pinned;
            ModuleLayoutSettings.SetPinned(row.Id, pinned);
            row.RefreshPinState(pinned);
        }

        internal bool OpenModule(string id, string name)
        {
            if (!_active || DesktopPlugins.GetActive(id) is not { } plugin) return false;
            CloseModule();
            _moduleId = id;
            ModuleTitle.Text = name;
            AutomationProperties.SetName(WorkspaceChangelog, $"{name}更新日志");
            if (plugin is IFlowNotificationChannel)
            {
                ModuleTitle.SetResourceReference(TextBlock.BackgroundProperty, "ModuleSettingsHeaderSurface");
                ModuleTitle.HorizontalAlignment = HorizontalAlignment.Left;
            }
            RepositoryCards.Visibility = Visibility.Collapsed;
            ModuleWorkspace.Visibility = Visibility.Visible;
            SetOperationStatus(null);
            RefreshOpenModule();
            if (_module != null) BackToRepository.Focus();
            return _module != null;
        }

        private void Close_Click(object sender, RoutedEventArgs e) => CloseModule(restoreFocus: true);

        internal void ShowModuleCard(string? id)
        {
            if (!_active) return;
            CloseModule();
            _returnFocus = null;
            ResetFilters();
            var module = DesktopPlugins.Snapshot().FirstOrDefault(item => item.Id == id);
            if (module != null) _category = CategoryFor(module);
            RefreshSnapshot();
            RestoreListFocus(module == null ? null : (module.Id, "CardOpenButton"));
        }

        private void CloseModule(bool restoreFocus = false)
        {
            var focus = _returnFocus;
            if (focus == null && (_detailsId ?? _moduleId) is { } id) focus = (id, "CardOpenButton");
            _detailsId = null;
            ModuleTitle.ClearValue(TextBlock.BackgroundProperty);
            ModuleTitle.ClearValue(HorizontalAlignmentProperty);
            ModuleDetails.DataContext = null;
            ModuleDetails.Visibility = Visibility.Collapsed;
            ModuleContent.Visibility = Visibility.Visible;
            _moduleId = null;
            DetachModuleView();
            WorkspaceChangelog.Visibility = Visibility.Visible;
            ModuleWorkspace.Visibility = Visibility.Collapsed;
            RepositoryCards.Visibility = Visibility.Visible;
            if (!restoreFocus) return;
            _returnFocus = null;
            RestoreListFocus(focus);
        }

        private void RestoreListFocus((string Id, string ButtonName)? target)
        {
            var focused = Keyboard.FocusedElement;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_active || RepositoryCards.Visibility != Visibility.Visible ||
                    (Keyboard.FocusedElement is FrameworkElement { IsVisible: true } current &&
                     !ReferenceEquals(current, focused))) return;
                if (target is { } key && PluginList.ItemsSource is PluginRow[] rows &&
                    rows.FirstOrDefault(row => row.Id == key.Id) is { } row &&
                    PluginList.ItemContainerGenerator.ContainerFromItem(row) is ContentPresenter container)
                {
                    var button = container.ContentTemplate?.FindName(key.ButtonName, container) as Button;
                    if (button is not { IsVisible: true, IsEnabled: true })
                        button = container.ContentTemplate?.FindName("CardOpenButton", container) as Button;
                    if (button?.Focus() == true)
                    {
                        button.BringIntoView();
                        return;
                    }
                }
                _categoryTabs.First(tab => (string)tab.Tag == _category).Focus();
            }, DispatcherPriority.Loaded);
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
                if (DesktopPlugins.IsReplacingModule(id))
                    ModuleContent.Content = "正在切换模块版本…";
                else
                    CloseModule(restoreFocus: ModuleWorkspace.IsKeyboardFocusWithin);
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
                CloseModule(restoreFocus: ModuleWorkspace.IsKeyboardFocusWithin);
                SetOperationStatus($"「{ModuleTitle.Text}」暂时无法打开。", error: true);
            }
        }

        private void LoginSettings_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow window)
            {
                window.NavigateTo("settings");
                window.SettingsView.ShowSettingsSection(window.SettingsView.NetworkTab);
            }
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

        private async Task RunAsync((PluginRow Row, DesktopPluginAction Action)? request = null, string? importPath = null)
        {
            if (!_active || _operation != null) return;

            using var operation = new CancellationTokenSource();
            _operation = operation;
            var cancellation = operation.Token;
            RefreshButton.IsEnabled = ImportButton.IsEnabled = false;
            PluginList.IsEnabled = request == null && importPath == null;
            SetOperationStatus(importPath != null ? "正在验证并导入模块包…" : request is { } pending
                ? $"正在{ActionText(pending.Action)}「{pending.Row.Name}」…"
                : "正在加载模块仓库…");

            string? result = null;
            bool actionFailed = false;
            try
            {
                if (importPath != null)
                {
                    try
                    {
                        var imported = await DesktopPlugins.ImportAsync(importPath, cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        CloseModule();
                        _category = CategoryFor(imported.Plugin);
                        ResetFilters();
                        actionFailed = imported.Plugin.Error != null;
                        result = PackageResult(imported.Plugin, imported.Version, "导入");
                    }
                    catch (Exception ex) when (!cancellation.IsCancellationRequested)
                    {
                        result = $"导入模块失败。{ex.Message}";
                        actionFailed = true;
                    }
                }
                else if (request is { } change)
                {
                    string action = ActionText(change.Action);
                    try
                    {
                        await DesktopPlugins.ApplyAsync(change.Row.Id, change.Action, cancellation);
                        var updated = change.Action is DesktopPluginAction.Download or DesktopPluginAction.Update
                            ? DesktopPlugins.Snapshot().FirstOrDefault(plugin => plugin.Id == change.Row.Id)
                            : null;
                        actionFailed = updated?.Error != null;
                        result = updated is { InstalledVersion: { } installed }
                            ? PackageResult(updated, installed, action)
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
                string loadError = $"加载模块失败。{ex.Message}";
                SetOperationStatus(result == null ? loadError : result + Environment.NewLine + loadError, error: true);
            }
            finally
            {
                _operation = null;
                RefreshButton.IsEnabled = ImportButton.IsEnabled = PluginList.IsEnabled = true;
                if (_active && cancellation.IsCancellationRequested)
                    _ = RunAsync();
            }
        }

        private static string PackageResult(DesktopPluginInfo plugin, string version, string action)
        {
            if (plugin.Error is { } error)
                return plugin.InstalledVersion == version && !plugin.Enabled
                    ? $"「{plugin.Name}」{version} 已安装，启用失败。{error}"
                    : $"「{plugin.Name}」{error}";
            if (plugin.UpdatePending) return $"「{plugin.Name}」{version} 已{action}，等待切换。";
            if (plugin.RunningVersion == version) return $"「{plugin.Name}」{version} 已{action}并运行。";
            return $"「{plugin.Name}」{version} 已{action}。";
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
            RefreshCategories();
            string query = Query;
            bool searching = query.Length > 0;
            bool Matches(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            bool showAll = FilterAll.IsChecked == true;
            var modules = ShowingClients ? Visibility.Collapsed : Visibility.Visible;
            ModuleActions.Visibility = AutoUpdateButton.Visibility = modules;
            ModuleNotices.Visibility = FilterBar.Visibility = PluginList.Visibility = modules;
            ClientNotice.Visibility = ShowingClients ? Visibility.Visible : Visibility.Collapsed;
            SearchHint.Visibility = ClearSearch.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            bool kit = searching ? Matches("SoulLink 第三方模块开发 教程 接口说明 项目模板 示例模块") : _category == "soullink";
            DeveloperKitCard.Visibility = kit && showAll ? Visibility.Visible : Visibility.Collapsed;

            bool clients = ShowingClients || searching;
            bool coop = clients && Matches("SoulLink 联机狗粮独立客户端 EXE 和说明");
            bool remote = clients && Matches("SoulLink 独立远控客户端 EXE");
            var mobile = _mobileClients.Where(c => clients && (Matches(c.Name) || Matches(c.Action))).ToArray();
            int clientCount = mobile.Length + (coop ? 1 : 0) + (remote ? 1 : 0);
            CoopClientCard.Visibility = showAll && coop ? Visibility.Visible : Visibility.Collapsed;
            RemoteClientCard.Visibility = showAll && remote ? Visibility.Visible : Visibility.Collapsed;
            MobileClientCards.Visibility = showAll && mobile.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (MobileClientCards.ItemsSource is not MobileClient[] previousMobile || !previousMobile.SequenceEqual(mobile))
                MobileClientCards.ItemsSource = mobile;
            if (showAll && clientCount > 0) LoadClientVersions();
            else StopClientVersions();
            if (ShowingClients)
            {
                EmptyState.Visibility = CategoryUpdates.Visibility = Visibility.Collapsed;
                PluginList.ItemsSource = null;
                _categoryRows = [];
                return;
            }

            var repositoryOrder = DesktopPlugins.ModuleEntrances().Where(entry => entry.Slot == ModuleUiSlots.Repository)
                .ToDictionary(entry => entry.Id, entry => entry.Order, StringComparer.Ordinal);
            var plugins = DesktopPlugins.Snapshot()
                // 已下架的旧集成仍允许本机用户停用、回退或卸载。
                .Where(plugin => plugin.Id != DesktopPlugins.MojanId || plugin.Version != null ||
                    plugin.InstalledVersion != null || plugin.Running || plugin.UpdatePending)
                .Where(plugin => plugin.Id != DesktopPlugins.RouteUploadId && (searching
                    ? Matches(plugin.Name) || Matches(plugin.Author) || Matches(plugin.Description) || Matches(plugin.Id)
                    : CategoryFor(plugin) == _category))
                .OrderBy(plugin => CategoryOrder(plugin.Id))
                .ThenBy(plugin => repositoryOrder.GetValueOrDefault(plugin.Id))
                .ThenBy(plugin => repositoryOrder.ContainsKey(plugin.Id) ? plugin.Id : "", StringComparer.Ordinal)
                .ToArray();
            bool signedIn = DesktopPlugins.IsSignedIn;
            LoginNotice.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            var previous = PluginList.ItemsSource as PluginRow[];
            var byId = previous?.ToDictionary(row => row.Id, StringComparer.Ordinal);
            var pinnedIds = ModuleLayoutSettings.PinnedIds().ToHashSet(StringComparer.Ordinal);
            _categoryRows = plugins.Select(plugin =>
            {
                bool pinned = pinnedIds.Contains(plugin.Id);
                if (byId?.GetValueOrDefault(plugin.Id) is { } row && row.Matches(plugin, signedIn))
                {
                    row.RefreshPinState(pinned);
                    row.RefreshAutoUpdateState();
                    return row;
                }
                return new PluginRow(plugin, signedIn, pinned);
            }).ToArray();
            var installed = _categoryRows.Where(row => row.Installed).ToArray();
            var updates = installed.Where(row => row.CanDownloadOrUpdate).ToArray();
            var rows = FilterUpdates.IsChecked == true ? updates : FilterInstalled.IsChecked == true ? installed : _categoryRows;
            FilterAll.Content = $"全部 {_categoryRows.Length + clientCount + (kit ? 1 : 0)}";
            FilterInstalled.Content = $"已安装 {installed.Length}";
            FilterUpdates.Content = $"可更新 {updates.Length}";
            CategoryUpdates.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            RefreshAutoUpdateButton();
            if (previous == null || !previous.SequenceEqual(rows))
            {
                var focused = PluginList.IsKeyboardFocusWithin &&
                              Keyboard.FocusedElement is Button { DataContext: PluginRow row } button
                    ? (row.Id, button.Name) : ((string, string)?)null;
                PluginList.ItemsSource = rows;
                if (focused != null) RestoreListFocus(focused);
            }
            if (_detailsId != null)
            {
                if (rows.FirstOrDefault(row => row.Id == _detailsId) is { } current)
                    ModuleDetails.DataContext = current;
                else
                    CloseModule(restoreFocus: ModuleWorkspace.IsKeyboardFocusWithin);
            }
            string? catalogError = signedIn ? DesktopPlugins.CatalogError : null;
            CatalogStatus.Text = catalogError;
            CatalogStatus.Visibility = string.IsNullOrWhiteSpace(catalogError) ? Visibility.Collapsed : Visibility.Visible;
            EmptyState.Visibility = rows.Length == 0 && !(showAll && (kit || clientCount > 0))
                ? Visibility.Visible : Visibility.Collapsed;
            EmptyStateText.Text = searching || !showAll ? "没有符合条件的项目。请更改搜索内容或筛选条件。"
                : signedIn && string.IsNullOrWhiteSpace(catalogError)
                ? "仓库暂时没有模块。"
                : "本机暂无已安装的模块。";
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

        private sealed class PluginRow(DesktopPluginInfo plugin, bool signedIn, bool pinned) : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler? PropertyChanged;
            public string Id => plugin.Id;
            public string Name => plugin.Name;
            public string Glyph => CategoryFor(plugin) switch
            {
                "communications" => "\uE8BD",
                "official-data" => "\uE9D2",
                "executor" => "\uE768",
                "bgi" => "\uE7FC",
                _ => "\uE74C"
            };
            private DesktopModuleEntryInfo? _entry;
            // Placement for an inactive community module requires opening its signed bundle.
            // Only the details view binds to Entry.
            public DesktopModuleEntryInfo Entry => _entry ??= DesktopModuleEntries.Describe(plugin);
            public bool CanNavigate { get; } = DesktopModuleEntries.CanNavigate(plugin);
            public bool OpensSettings => DesktopModuleEntries.OpensSettingsDirectly(plugin) && CanNavigate;
            public string CardHint => OpensSettings ? "点击打开设置" : "点击查看详情";
            public string CardAccessibleName => Name + "，" + Versions + (AutoUpdatesEnabled ? "，自动更新" : "") + "，" + CardHint;
            public string DestinationText => DesktopModuleEntries.OpensSettingsDirectly(plugin) ? "打开设置" : "前往功能";
            public string AuthorLabel => string.IsNullOrEmpty(plugin.Author) ? "历史版本未提供作者署名" : "作者 · " + plugin.Author;
            public string AuthorActionName => Name + "，" + AuthorLabel + "，查看签名详情";
            public string ChangelogActionName => Name + "更新日志";
            public string? Fingerprint => plugin.AuthorFingerprint;
            public bool HasFingerprint => !string.IsNullOrEmpty(Fingerprint);
            public string FingerprintLabel => !plugin.IsCommunity && Fingerprint == DesktopPlugins.OfficialSigningFingerprint
                ? "官方发布公钥指纹（SHA-256）" : "作者公钥指纹（SHA-256）";
            public string Description => Id == ExperimentalModule.Id && !plugin.IsCommunity
                ? "接收测试版推送并下载测试版。正式版下载和标有「实验性」的功能不受此开关影响。"
                : plugin.Description ?? (Id switch
            {
                DesktopPlugins.MojanId => "在联机大厅管理多个 Windows 会话，可查看队友、安排发车和挂机占位。",
                DesktopPlugins.RouteUpdateId => "为所选会话下载已发布的 BGI 路线包，可手动更新或按计划更新。",
                DesktopPlugins.BgiJsRepositoryId => "订阅、自动更新和回退 BetterGI 脚本。启用后在「更新」中使用。",
                DesktopPlugins.RouteUploadId => "将本地 ZIP 路线包发布到路线仓库，供其他会话下载更新。发布需要管理员授权。",
                MiyousheModules.DomesticId => "绑定国服角色，设置米游社自动签到，查看签到结果和原神旅行札记的历史摩拉、原石收益。",
                MiyousheModules.OverseasId => "通过 HoYoLAB 绑定国际服角色，管理签到，查看旅行札记的历史摩拉、原石收益。",
                DesktopPlugins.PrimarySessionRemoteId => "从手机或网页查看和操作运行 SoulLink 的 Windows 主桌面。停用模块或退出账号即停止主桌面远控。",
                BgiTrust.ModuleId => "选择自己的会话，为好友授予仅观看或完整访问权限，并管理收到的授信。",
                "message-subscriptions" => "按账号订阅签到、任务和收益，在 Android 通知栏接收提醒。启用对应联机模块后可订阅发车通知。",
                RdpFileDropModule.Id => "将本机文件和文件夹拖入同一台 Windows 上的 RDP 会话。",
                "qq-bot" => "绑定 QQ 机器人，在 QQ 中接收订阅通知、查看已授权会话并调用快捷动作。",
                "time-calibration" => "选择阿里云、国家授时中心或微软，按每日时刻或间隔校准本机时间，可查看偏差和校准结果。",
                _ => "",
            });
            public string FeedbackNotice => "本版本问题请反馈给 SoulLink，勿向莫酱反馈";
            public bool HasDescription => Description.Length != 0;
            public Visibility FeedbackNoticeVisibility => Id == DesktopPlugins.MojanId ? Visibility.Visible : Visibility.Collapsed;
            public bool Installed => plugin.InstalledVersion != null;
            public bool CanAutoUpdate => Installed && !plugin.ManualOnly;
            public string AutoUpdateLabel => Name + (Installed ? " 自动更新" : " 安装后可自动更新");
            public bool UpdateSelected => CanAutoUpdate && (App.Config.Settings.AutoUpdateDesktopModuleIds?.Contains(Id, StringComparer.Ordinal) ?? true);
            public bool AutoUpdatesEnabled => CanAutoUpdate && DesktopPlugins.IsAutoUpdateSelected(Id);
            public bool Running => plugin.Running;
            public bool UpdatePending => plugin.UpdatePending;
            public string? StatusDetail => plugin.StatusDetail;
            public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);
            public string? Error => plugin.Error;
            public bool HasError => !string.IsNullOrWhiteSpace(Error);

            public bool HasDownloadOrUpdate => !plugin.ManualOnly && signedIn && plugin.Version != null &&
                (!Installed || (Version.TryParse(plugin.Version, out var latest) &&
                    Version.TryParse(plugin.InstalledVersion, out var installed) && latest > installed));
            public bool CanDownloadOrUpdate => HasDownloadOrUpdate && plugin.Compatible;
            public bool CanToggle => Installed && (plugin.Enabled || ((signedIn || plugin.AllowsOffline) && plugin.CanEnable));
            public bool CanRollback => (signedIn || plugin.AllowsOffline) && plugin.RollbackVersion != null;
            public string RollbackText => $"回退到 {plugin.RollbackVersion}";
            public bool Pinned { get; private set; } = pinned;
            public bool CanPin => Pinned || Running;
            public string PinText => Pinned ? "取消固定" : "固定到首页";

            public bool Matches(DesktopPluginInfo current, bool currentSignedIn)
                => plugin == current && signedIn == currentSignedIn && CanNavigate == DesktopModuleEntries.CanNavigate(current);

            public void RefreshAutoUpdateState()
            {
                PropertyChanged?.Invoke(this, new(nameof(UpdateSelected)));
                PropertyChanged?.Invoke(this, new(nameof(AutoUpdatesEnabled)));
                PropertyChanged?.Invoke(this, new(nameof(CardAccessibleName)));
            }

            public void RefreshPinState(bool pinned)
            {
                if (pinned == Pinned) return;
                Pinned = pinned;
                _entry = null;
                PropertyChanged?.Invoke(this, new(nameof(PinText)));
                PropertyChanged?.Invoke(this, new(nameof(CanPin)));
                PropertyChanged?.Invoke(this, new(nameof(Entry)));
            }

            public DesktopPluginAction PackageAction => Installed ? DesktopPluginAction.Update : DesktopPluginAction.Download;
            public DesktopPluginAction ToggleAction => plugin.Enabled ? DesktopPluginAction.Disable : DesktopPluginAction.Enable;
            public string PackageActionText => ActionText(PackageAction);
            public string ToggleActionText => ActionText(ToggleAction);

            public string Versions
            {
                get
                {
                    static string PackageSize(long? bytes) => bytes is > 0
                        ? $"包大小 {DataMigration.FormatSize(bytes.Value)}" : "包大小未知";

                    var versions = new List<string>(3);
                    if (plugin.ManualOnly) versions.Add("仅从文件更新");
                    if (plugin.InstalledVersion is { } installed)
                        versions.Add($"已安装 {installed}（{PackageSize(plugin.InstalledPackageSize)}）");
                    if (plugin.RunningVersion is { } running) versions.Add($"运行版本 {running}");
                    if (plugin.Version is { } latest && latest != plugin.InstalledVersion)
                        versions.Add($"仓库版本 {latest}（{PackageSize(plugin.AvailablePackageSize)}）");
                    if (versions.Count == 0) return "包大小未知";
                    return string.Join(" · ", versions);
                }
            }

            public string Status => UpdatePending ? "新版已就绪，等待切换"
                : HasError ? "运行异常"
                : Running ? "运行中"
                : plugin.Enabled && !signedIn && !plugin.AllowsOffline ? "登录后启用"
                : plugin.Enabled ? "已启用"
                : Installed ? "已停用"
                : "未下载";
        }
    }
}
