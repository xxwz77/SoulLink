using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 更新 BGI 页：选更新包 → 勾账号 → 解压覆盖。
    ///
    /// ★ 只处理选中账号的进程（按会话过滤），不碰其他用户。
    /// </summary>
    public partial class BgiUpdatePage : UserControl
    {
        private sealed class UserRowVm
        {
            public string UserName = "";
            public string BgiPath = "";
            public string SuggestedPath = "";
            public CheckBox? Check;
            public TextBlock? PathText;
            public Button? AfterUpdateButton;
        }

        private readonly List<UserRowVm> _rows = new List<UserRowVm>();
        private CancellationTokenSource? _cts;
        private CancellationTokenSource? _lookupCts;
        private CancellationTokenSource? _localScanCts;
        private string _manualSourceAddress = "";
        private int _addAccountRequest;
        private sealed record LocalPackage(string Path)
        {
            public string DisplayLabel => System.IO.Path.GetFileName(Path);
        }
        private bool _running;
        private readonly List<string> _logLines = new List<string>();

        public BgiUpdatePage()
        {
            InitializeComponent();
            CoordinatorAddressBox.Text = App.Config.Settings.BgiCoordinatorUrl;
            RefreshSavedManualSource();
            BackupUserCheck.IsChecked = App.Config.Settings.BgiBackupUserBeforeUpdate;
            LoadPackageCleanupOption();
            LocalPackageBox.SelectionChanged += (_, _) => UpdateButtonEnabled();
            UpdatePackageDirectoryLabel();
            UpdateSourceBox.SelectionChanged += (_, _) => RefreshUpdateSource();
            OnlinePackageBox.SelectionChanged += (_, _) => UpdateButtonEnabled();
            CoordinatorAddressBox.TextChanged += (_, _) => InvalidateOnlineVersion("地址已更改，按 Enter 或点击刷新");
            ManualSourceAddressBox.TextChanged += (_, _) =>
            {
                if (SelectedSource == BgiOnlineSources.Source.Manual)
                    InvalidateOnlineVersion("请保存地址后刷新");
            };
            CoordinatorAddressBox.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                await CheckOnlineSourceAsync();
            };
            Loaded += (_, __) =>
            {
                BgiDataCenter.AccountDataChanged += OnSharedDataChanged;
                MobileUpdateService.SettingsSaved += OnMobileUpdateSettingsSaved;
                RefreshSavedManualSource();
                Reload();
                if (!UsesOnline) _ = RefreshLocalPackagesAsync();
            };
            Unloaded += (_, __) =>
            {
                BgiDataCenter.AccountDataChanged -= OnSharedDataChanged;
                MobileUpdateService.SettingsSaved -= OnMobileUpdateSettingsSaved;
            };
        }

        internal void SetTrustEntriesActive(bool active) => UpdateTrustEntries.SetActive(active);

        private void OnMobileUpdateSettingsSaved(string kind)
        {
            if (kind != "bgi") return;
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoaded || _running) return;
                RefreshSavedManualSource();
                BackupUserCheck.IsChecked = App.Config.Settings.BgiBackupUserBeforeUpdate;
                LoadPackageCleanupOption();
                Reload();
            });
        }

        private void OnSharedDataChanged(string userName)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || _running) return;
                var row = _rows.Find(r => string.Equals(r.UserName, userName, StringComparison.OrdinalIgnoreCase));
                if (row == null)
                {
                    if (AccountScope.Allows(userName) && App.Config.Settings.BgiPaths?.ContainsKey(userName) == true && !HiddenUsers().Contains(userName))
                        Reload();
                    return;
                }

                string path = SavedUpdatePath(row.UserName);
                if (!string.Equals(row.BgiPath, path, StringComparison.OrdinalIgnoreCase)
                    || (row.Check?.IsEnabled == true) != (AccountScope.Allows(row.UserName) && File.Exists(path))
                    || (path.Length == 0 && !string.Equals(row.SuggestedPath, BgiPathResolver.GetPath(row.UserName),
                        StringComparison.OrdinalIgnoreCase)))
                    Reload();
            }, DispatcherPriority.Background);
        }

        // ══════════ 加载 ══════════

        public void Reload()
        {
            try
            {
                AccountOptions.Content = null;
                UserList.Children.Clear();
                _rows.Clear();

                var cfg = App.Config;
                var map = cfg.Settings.BgiPaths ?? new Dictionary<string, string>();

                // 用户来源：配置里的账号 + BgiPaths 里有的
                var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in AccountScope.Accounts(cfg))
                    if (AccountScope.UsesLocalDelivery(a) && !string.IsNullOrWhiteSpace(a.UserName)) users.Add(a.UserName.Trim());
                foreach (var k in map.Keys)
                    if (!string.IsNullOrWhiteSpace(k)) users.Add(k.Trim());
                if (cfg.Settings.BgiUpdateUserVisibility is { } visibility)
                    users.UnionWith(visibility.Where(entry => entry.Value && !string.IsNullOrWhiteSpace(entry.Key))
                        .Select(entry => entry.Key.Trim()));
                users.ExceptWith(HiddenUsers());
                users.RemoveWhere(user => !AccountScope.Allows(user, cfg));

                if (users.Count == 0)
                {
                    SubText.Text = "更新列表暂无账号，点「+ 添加」加入账号。";
                    return;
                }

                var savedPaths = users.ToDictionary(user => user, SavedUpdatePath, StringComparer.OrdinalIgnoreCase);
                // Discovery provides a suggestion. Refreshing the page must not restore cleared bindings.
                var resolved = BgiPathResolver.ResolveMany(users.Where(user => savedPaths[user].Length == 0), persist: false);

                foreach (var u in users.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var vm = new UserRowVm
                    {
                        UserName = u,
                        BgiPath = savedPaths[u],
                        SuggestedPath = resolved.GetValueOrDefault(u)?.Path ?? "",
                    };
                    _rows.Add(vm);
                    UserList.Children.Add(BuildRow(vm));
                }

                int valid = _rows.Count(r => r.Check?.IsEnabled == true);
                SubText.Text = "共 " + _rows.Count + " 个账号，其中 " + valid
                             + " 个已配置好路径 · 没路径的填好才能勾选";
            }
            catch (Exception ex)
            {
                SubText.Text = "加载失败：" + ex.Message;
            }
        }

        private static string SavedUpdatePath(string user)
        {
            var paths = App.Config.Settings.BgiPaths?.Where(entry =>
                string.Equals(entry.Key, user, StringComparison.OrdinalIgnoreCase)).ToArray();
            return paths is [{ Value: var path }] ? BgiPathResolver.Normalize(path) : "";
        }

        /// <summary>构建一行：复选框 + 账号名 + BGI 路径 + 改 / 移除。</summary>
        private Border BuildRow(UserRowVm vm)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            // 复选框
            // ★ 没有有效 BGI 路径的账号不能勾选（勾了也更新不了）
            bool accountAllowed = AccountScope.Allows(vm.UserName);
            bool hasValidPath = accountAllowed && File.Exists(vm.BgiPath);

            var chk = new CheckBox
            {
                Style = (Style)FindResource("GlassCheckBox"),
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = hasValidPath && App.Config.Settings.BgiUpdateDeselectedUsers
                    ?.Contains(vm.UserName, StringComparer.OrdinalIgnoreCase) != true,
                IsEnabled = hasValidPath,
                ToolTip = hasValidPath ? "勾选以更新" : accountAllowed ? "先设置 BGI 路径才能勾选" : "账号不在当前管理范围内"
            };
            if (!hasValidPath)
                chk.Opacity = 0.4;
            AutomationProperties.SetName(chk, "更新账号 " + vm.UserName);
            chk.Checked += (_, _) => SaveSelection(vm.UserName, true);
            chk.Unchecked += (_, _) => SaveSelection(vm.UserName, false);
            vm.Check = chk;
            chk.Content = vm.UserName + (hasValidPath ? "" : " · 未绑定");
            chk.FontSize = 13;
            row.Children.Add(chk);

            // 路径
            string displayPath = vm.BgiPath.Length == 0 ? vm.SuggestedPath : vm.BgiPath;
            var pathText = new TextBlock
            {
                Text = vm.BgiPath.Length > 0
                    ? vm.BgiPath
                    : vm.SuggestedPath.Length > 0 ? "待确认 · " + vm.SuggestedPath : "未设置路径 · 点「修改路径」填写",
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas"),
                Foreground = (vm.BgiPath.Length > 0 && File.Exists(vm.BgiPath))
                    ? UiBrush.Get("TextMuted")
                    : UiBrush.Get("AmberBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = displayPath.Length > 0 ? displayPath : null,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 10, 0)
            };
            vm.PathText = pathText;
            pathText.MaxWidth = 340;

            // 按钮组
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            btns.Children.Add(BuildAfterUpdateButton(vm, hasValidPath));

            var btnEdit = new Button
            {
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(10, 4, 10, 4),
                IsEnabled = accountAllowed,
                Content = new TextBlock { Text = "修改路径", FontSize = 12 }
            };
            btnEdit.Click += (_, __) => EditPath(vm);
            btns.Children.Add(btnEdit);

            var btnDel = new Button
            {
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(6, 0, 0, 0),
                Content = new TextBlock { Text = "移除", FontSize = 12 }
            };
            btnDel.Click += (_, __) => RemoveUser(vm);
            btns.Children.Add(btnDel);

            var options = new Button
            {
                Style = (Style)FindResource("DesktopLink"),
                Content = "⋯", Padding = new Thickness(5, 2, 5, 2),
                ToolTip = "更新后操作、设置路径或移除账号"
            };
            AutomationProperties.SetName(options, vm.UserName + " 的更新选项");
            var details = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
            details.Children.Add(new TextBlock { Text = vm.UserName, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center });
            details.Children.Add(pathText);
            details.Children.Add(btns);
            options.Click += (_, _) =>
            {
                AccountOptions.Content = ReferenceEquals(AccountOptions.Content, details) ? null : details;
            };
            row.Children.Add(options);
            var card = new Border { Child = row, Margin = new Thickness(0, 2, 12, 2) };
            return card;
        }

        // ══════════ 账号操作 ══════════

        private void EditPath(UserRowVm vm)
        {
            var dlg = new InputDialogWindow("BGI 路径",
                "填写或确认该账号的 BetterGI.exe 完整路径。清空可解除已保存的绑定。",
                vm.BgiPath.Length == 0 ? vm.SuggestedPath : vm.BgiPath);
            if (Window.GetWindow(this) is Window owner) dlg.Owner = owner;
            if (dlg.ShowDialog() != true) return;

            string p = (dlg.ResultText ?? "").Trim().Trim('"');
            if (!AccountScope.Allows(vm.UserName)) return;
            if (p.Length == 0)
            {
                if (App.Config.Settings.BgiPaths?.Keys.Any(user => string.Equals(user, vm.UserName,
                        StringComparison.OrdinalIgnoreCase)) != true) return;
                if (!ThemedMessage.Confirm(Window.GetWindow(this), "解除 BetterGI 路径绑定",
                        $"解除「{vm.UserName}」已保存的 BetterGI 路径绑定？此操作会清除该账号的更新后任务设置。"))
                    return;
                try
                {
                    BgiDataCenter.ClearPath(vm.UserName);
                    Reload();
                }
                catch (Exception ex) { ThemedMessage.Error(Window.GetWindow(this), "解绑失败", ex.Message); }
                return;
            }

            // 允许填目录，自动补 exe
            if (Directory.Exists(p)) p = Path.Combine(p, "BetterGI.exe");

            var config = App.Config;
            bool primary = AccountScope.IsPrimaryUser(vm.UserName, config);
            if (!primary && !File.Exists(p))
            {
                if (!ThemedMessage.Confirm(Window.GetWindow(this), "路径不存在",
                        "这个路径找不到文件：\n\n" + p + "\n\n仍然保存吗？"))
                    return;
            }

            try
            {
                if (primary)
                {
                    var account = PrimaryBgiBinding.Rows(config).FirstOrDefault(candidate => AccountScope.IsPrimaryUser(candidate, config));
                    if (account == null) return;
                    PrimaryBgiBinding.Bind(account, BgiInstallation.Resolve(p));
                }
                else
                {
                    BgiDataCenter.SetPath(vm.UserName, p);
                }

                // 路径改了 → 整页重载，让复选框状态跟着更新
                Reload();
            }
            catch (Exception ex)
            {
                ThemedMessage.Error(Window.GetWindow(this), "保存失败", ex.Message);
            }
        }

        private async void AddUser_Click(object sender, RoutedEventArgs e)
        {
            if (AddAccountPopup.IsOpen) return;

            int request = ++_addAccountRequest;
            AddAccountChoices.Children.Clear();
            BtnAddSelectedAccounts.IsEnabled = false;
            AddAccountStatus.Text = "正在读取本机账号…";
            AddAccountStatus.Visibility = Visibility.Visible;
            var config = App.Config;
            AddAccountChoicesFrom(PrimaryBgiBinding.Rows(config).Where(AccountScope.UsesLocalDelivery).Select(account => account.UserName)
                .Concat(config.Settings.BgiPaths?.Keys.AsEnumerable() ?? [])
                .Concat(config.Settings.BgiUpdateUserVisibility?.Keys.AsEnumerable() ?? []));
            AddAccountPopup.IsOpen = true;

            try
            {
                var local = await LocalUserService.ListAsync();
                if (request != _addAccountRequest || !AddAccountPopup.IsOpen) return;
                AddAccountChoicesFrom(local.Where(account => account.Enabled && !account.IsBuiltIn)
                    .Select(account => account.Name));
                AddAccountStatus.Text = "暂无可添加的账号";
            }
            catch (Exception)
            {
                if (request != _addAccountRequest || !AddAccountPopup.IsOpen) return;
                AddAccountStatus.Text = "无法读取本机账号，可手动输入";
            }
            AddAccountStatus.Visibility = AddAccountChoices.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddAccountChoicesFrom(IEnumerable<string> candidates)
        {
            var existing = new HashSet<string>(_rows.Select(row => row.UserName), StringComparer.OrdinalIgnoreCase);
            existing.UnionWith(AddAccountChoices.Children.OfType<CheckBox>().Select(box => (string)box.Tag));
            foreach (string name in candidates.Where(name => !string.IsNullOrWhiteSpace(name))
                         .Select(name => name.Trim()).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                if (!AccountScope.Allows(name) || !existing.Add(name)) continue;
                var check = new CheckBox
                {
                    Content = name,
                    Tag = name,
                    Style = (Style)FindResource("GlassCheckBox"),
                    Margin = new Thickness(3, 4, 3, 4)
                };
                check.Checked += (_, _) => UpdateAddSelection();
                check.Unchecked += (_, _) => UpdateAddSelection();
                AddAccountChoices.Children.Add(check);
            }
        }

        private void UpdateAddSelection() => BtnAddSelectedAccounts.IsEnabled =
            AddAccountChoices.Children.OfType<CheckBox>().Any(check => check.IsChecked == true);

        private void AddSelectedUsers_Click(object sender, RoutedEventArgs e)
        {
            var selected = AddAccountChoices.Children.OfType<CheckBox>()
                .Where(check => check.IsChecked == true).Select(check => (string)check.Tag).ToArray();
            AddAccountPopup.IsOpen = false;
            AddUsers(selected);
        }

        private void AddManualUser_Click(object sender, RoutedEventArgs e)
        {
            AddAccountPopup.IsOpen = false;
            var dlg = new InputDialogWindow("添加账号",
                "填 Windows 账号名（例如 A1、A2）", "");
            if (Window.GetWindow(this) is Window owner) dlg.Owner = owner;
            if (dlg.ShowDialog() != true) return;

            string u = (dlg.ResultText ?? "").Trim();
            if (u.Length == 0) return;

            if (_rows.Any(r => string.Equals(r.UserName, u, StringComparison.OrdinalIgnoreCase)))
            {
                ThemedMessage.Info(Window.GetWindow(this), "已存在", "账号 " + u + " 已经在列表里了。");
                return;
            }

            AddUsers([u]);
        }

        private void AddUsers(IEnumerable<string> names)
        {
            var existing = new HashSet<string>(_rows.Select(row => row.UserName), StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var name in names)
            {
                if (!AccountScope.Allows(name) || !existing.Add(name)) continue;
                SetUserVisibility(name, true);
                RememberSelection(name, false);
                changed = true;
            }
            if (!changed) return;
            ConfigStore.Save(App.Config);
            Reload();
        }

        private void RemoveUser(UserRowVm vm)
        {
            if (!ThemedMessage.Confirm(Window.GetWindow(this), "移除更新账号",
                    "将「" + vm.UserName + "」移出 BetterGI 更新列表？可通过「+ 添加」恢复。若还需解绑已保存的目录，可先点「改」清空。"))
                return;

            if (!AccountScope.Allows(vm.UserName)) return;
            SetUserVisibility(vm.UserName, false);
            RememberSelection(vm.UserName, false);
            ConfigStore.Save(App.Config);
            Reload();
        }

        private static HashSet<string> HiddenUsers() => new(
            App.Config.Settings.BgiUpdateUserVisibility?.Where(entry => !entry.Value).Select(entry => entry.Key.Trim()) ?? [],
            StringComparer.OrdinalIgnoreCase);

        private static void SetUserVisibility(string userName, bool visible)
        {
            var settings = App.Config.Settings;
            var visibility = settings.BgiUpdateUserVisibility ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in visibility.Keys.Where(key => string.Equals(key.Trim(), userName,
                         StringComparison.OrdinalIgnoreCase)).ToArray())
                visibility.Remove(key);
            visibility[userName] = visible;
        }

        private static bool RememberSelection(string userName, bool selected)
        {
            var settings = App.Config.Settings;
            var deselected = settings.BgiUpdateDeselectedUsers ??= new();
            if (selected)
                return deselected.RemoveAll(user => string.Equals(user, userName, StringComparison.OrdinalIgnoreCase)) > 0;
            if (deselected.Contains(userName, StringComparer.OrdinalIgnoreCase)) return false;
            deselected.Add(userName);
            return true;
        }

        private static void SaveSelection(string userName, bool selected)
        {
            if (RememberSelection(userName, selected)) ConfigStore.Save(App.Config);
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAllSelections(true);
        private void SelectNone_Click(object sender, RoutedEventArgs e) => SetAllSelections(false);

        private void SetAllSelections(bool selected)
        {
            bool changed = false;
            foreach (var row in _rows)
            {
                if (row.Check == null || selected && !row.Check.IsEnabled) continue;
                changed |= RememberSelection(row.UserName, selected);
                row.Check.IsChecked = selected;
            }
            if (changed) ConfigStore.Save(App.Config);
        }

        // ══════════ 选包 ══════════

        private BgiOnlineSources.Source SelectedSource =>
            UpdateSourceBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<BgiOnlineSources.Source>(tag, out var source) ? source : BgiOnlineSources.Source.Local;

        private bool UsesOnline => SelectedSource != BgiOnlineSources.Source.Local;

        private void RefreshUpdateSource()
        {
            LocalSourcePanel.Visibility = UsesOnline ? Visibility.Collapsed : Visibility.Visible;
            OnlineSourcePanel.Visibility = UsesOnline ? Visibility.Visible : Visibility.Collapsed;
            LoadPackageCleanupOption();
            CoordinatorPanel.Visibility = SelectedSource == BgiOnlineSources.Source.Coordinator
                ? Visibility.Visible : Visibility.Collapsed;
            ManualSourcePanel.Visibility = SelectedSource == BgiOnlineSources.Source.Manual
                ? Visibility.Visible : Visibility.Collapsed;
            SubText.Text = UsesOnline ? "查询所选来源的云端版本，下载并校验安装包"
                                     : "把本地更新包解压覆盖到各账号的 BGI 目录";
            InvalidateOnlineVersion("");
            if (UsesOnline)
            {
                _localScanCts?.Cancel();
                _ = CheckOnlineSourceAsync();
            }
            else _ = RefreshLocalPackagesAsync();
        }

        private void InvalidateOnlineVersion(string status)
        {
            _lookupCts?.Cancel();
            _lookupCts = null;
            OnlinePackageBox.ItemsSource = null;
            OnlinePackageBox.Visibility = Visibility.Collapsed;
            OnlineVersionText.Text = status;
            UpdateButtonEnabled();
        }

        private async void CheckOnlineSource_Click(object sender, RoutedEventArgs e) => await CheckOnlineSourceAsync();

        private void RefreshSavedManualSource()
        {
            string address = App.Config.Settings.BgiManualSourceUrl ?? "";
            if (_manualSourceAddress == address) return;
            _manualSourceAddress = address;
            ManualSourceAddressBox.Text = address;
            if (SelectedSource == BgiOnlineSources.Source.Manual)
                InvalidateOnlineVersion(address.Length == 0 ? "请保存手动更新源地址" : "地址已更改，可刷新检查");
        }

        private async void SaveManualSource_Click(object sender, RoutedEventArgs e) => await SaveManualSourceAsync();

        private async void ManualSourceAddress_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await SaveManualSourceAsync();
        }

        private async Task SaveManualSourceAsync()
        {
            if (_running || SelectedSource != BgiOnlineSources.Source.Manual) return;
            if (!BgiOnlineSources.TryNormalizeManualSource(ManualSourceAddressBox.Text, requirePublic: false, out var address))
            {
                InvalidateOnlineVersion("请输入有效的 HTTP 或 HTTPS 安装包、清单或协调服务器地址");
                return;
            }

            var settings = App.Config.Settings;
            if (settings.BgiManualSourceUrl != address)
            {
                settings.BgiManualSourceUrl = address;
                ConfigStore.Save(App.Config);
            }
            _manualSourceAddress = address;
            ManualSourceAddressBox.Text = address;
            await CheckOnlineSourceAsync();
        }

        private async Task CheckOnlineSourceAsync()
        {
            var source = SelectedSource;
            if (_running || source == BgiOnlineSources.Source.Local) return;
            InvalidateOnlineVersion("正在查询云端版本…");
            string address = source == BgiOnlineSources.Source.Manual
                ? App.Config.Settings.BgiManualSourceUrl ?? "" : CoordinatorAddressBox.Text.Trim();
            if (source == BgiOnlineSources.Source.Manual &&
                (address.Length == 0 || ManualSourceAddressBox.Text.Trim() != address))
            {
                OnlineVersionText.Text = "请先保存手动更新源地址";
                return;
            }
            if (source == BgiOnlineSources.Source.Coordinator && address.Length == 0)
            {
                OnlineVersionText.Text = "请填写 BGI 协调服务器地址";
                return;
            }

            using var lookup = new CancellationTokenSource();
            _lookupCts = lookup;
            try
            {
                var versions = await BgiOnlineSources.GetCatalogAsync(source, address, lookup.Token);
                if (_lookupCts != lookup) return;
                if (versions.Count == 0)
                {
                    OnlineVersionText.Text = "此来源暂无可下载的云端版本";
                    return;
                }
                OnlineVersionText.Text = source == BgiOnlineSources.Source.Manual
                    ? "可下载 · " + versions[0].Name : "最新云端版本 " + versions[0].Version;
                OnlinePackageBox.ItemsSource = versions;
                OnlinePackageBox.SelectedIndex = 0;
                OnlinePackageBox.Visibility = Visibility.Visible;
                if (source == BgiOnlineSources.Source.Coordinator && App.Config.Settings.BgiCoordinatorUrl != address)
                {
                    App.Config.Settings.BgiCoordinatorUrl = address;
                    ConfigStore.Save(App.Config);
                }
            }
            catch (OperationCanceledException)
            {
                if (_lookupCts == lookup) OnlineVersionText.Text = "查询云端版本超时，可刷新重试";
            }
            catch (HttpRequestException ex)
            {
                if (_lookupCts != lookup) return;
                OnlineVersionText.Text = ex.StatusCode switch
                {
                    System.Net.HttpStatusCode.Forbidden when ex.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) => "GitHub 查询次数暂时达到上限，请稍后刷新",
                    System.Net.HttpStatusCode.Forbidden => "此更新源拒绝访问（403）",
                    System.Net.HttpStatusCode.NotFound => "此更新源没有提供版本清单或安装包（404）",
                    { } status => $"查询云端版本失败（HTTP {(int)status}）",
                    _ => "无法连接此更新源，可刷新重试"
                };
            }
            catch (Exception ex)
            {
                if (_lookupCts == lookup) OnlineVersionText.Text = "查询失败 · " + ex.Message;
            }
            finally
            {
                if (_lookupCts == lookup)
                {
                    _lookupCts = null;
                    UpdateButtonEnabled();
                }
            }
        }

        private string PackageDirectory => string.IsNullOrWhiteSpace(App.Config.Settings.BgiPackageDirectory)
            ? BgiLocalPackages.DefaultDirectory : App.Config.Settings.BgiPackageDirectory;

        private void UpdatePackageDirectoryLabel()
        {
            PackageDirectoryLabel.Text = "安装包目录 " + PackageDirectory;
            PackageDirectoryLabel.ToolTip = PackageDirectory;
        }

        private void LoadPackageCleanupOption()
        {
            var settings = App.Config.Settings;
            bool online = UsesOnline;
            DeletePackageCheck.IsChecked = online
                ? settings.BgiDeleteDownloadedPackageAfterSuccess : settings.BgiDeleteLocalPackageAfterSuccess;
            DeletePackageCheck.ToolTip = online
                ? "全部选中账号更新成功后，删除本次下载的安装包"
                : "全部选中账号更新成功后，删除本次选中的本地安装包";
        }

        private void DeletePackage_Click(object sender, RoutedEventArgs e)
        {
            bool delete = DeletePackageCheck.IsChecked == true;
            if (UsesOnline) App.Config.Settings.BgiDeleteDownloadedPackageAfterSuccess = delete;
            else App.Config.Settings.BgiDeleteLocalPackageAfterSuccess = delete;
            ConfigStore.Save(App.Config);
        }

        private void BackupUser_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Settings.BgiBackupUserBeforeUpdate = BackupUserCheck.IsChecked == true;
            ConfigStore.Save(App.Config);
        }

        private void BrowsePackageDirectory_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;
            var dlg = new OpenFolderDialog { Title = "选择 BGI 安装包目录", InitialDirectory = PackageDirectory };
            if (dlg.ShowDialog() != true) return;
            App.Config.Settings.BgiPackageDirectory = dlg.FolderName;
            ConfigStore.Save(App.Config);
            UpdatePackageDirectoryLabel();
            if (!UsesOnline) _ = RefreshLocalPackagesAsync(preferNewestInDirectory: true);
        }

        private void UpdateButtonEnabled() => BtnUpdate.IsEnabled = !_running && (UsesOnline
            ? OnlinePackageBox.SelectedItem is BgiOnlineSources.Package
            : _localScanCts == null && LocalPackageBox.SelectedItem is LocalPackage);

        private async void RefreshLocalPackages_Click(object sender, RoutedEventArgs e)
            => await RefreshLocalPackagesAsync(preferNewestInDirectory: true);

        private async Task RefreshLocalPackagesAsync(string? preferred = null, bool preferNewestInDirectory = false)
        {
            if (UsesOnline) return;
            string? previous = (LocalPackageBox.SelectedItem as LocalPackage)?.Path;
            _localScanCts?.Cancel();
            using var scan = new CancellationTokenSource();
            _localScanCts = scan;
            string directory = PackageDirectory;
            var pinned = App.Config.Settings.BgiPickedPackagePaths?.ToArray() ?? [];
            LocalPackageStatus.Text = "正在查找本地安装包…";
            UpdateButtonEnabled();
            try
            {
                var paths = await Task.Run(() => BgiLocalPackages.Scan(directory, pinned, scan.Token), scan.Token);
                if (_localScanCts != scan || UsesOnline) return;
                var packages = paths.Select(path => new LocalPackage(path)).ToArray();
                LocalPackageBox.ItemsSource = packages;
                var retained = packages.FirstOrDefault(p =>
                    string.Equals(p.Path, preferred ?? previous, StringComparison.OrdinalIgnoreCase));
                var newest = Directory.Exists(directory)
                    ? packages.FirstOrDefault(p => BgiLocalPackages.IsDirectoryPackage(directory, p.Path)) : null;
                LocalPackageBox.SelectedItem = preferNewestInDirectory && preferred == null
                    ? newest ?? retained ?? packages.FirstOrDefault()
                    : retained ?? newest ?? packages.FirstOrDefault();
                LocalPackageStatus.Text = packages.Length == 0 ? "这里还没有 BGI 安装包，可以选择磁盘上的压缩包。" : "";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (_localScanCts == scan && !UsesOnline)
                {
                    LocalPackageBox.ItemsSource = null;
                    LocalPackageStatus.Text = "无法读取安装包目录，可以更改目录或选择文件。";
                }
            }
            finally
            {
                if (_localScanCts == scan) _localScanCts = null;
                UpdateButtonEnabled();
            }
        }

        private async void PickZip_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;
            var dlg = new OpenFileDialog
            {
                Title = "选择 BGI 安装包",
                InitialDirectory = PackageDirectory,
                Filter = "支持的压缩包 (*.zip;*.7z;*.rar;*.tar;*.gz)|*.zip;*.7z;*.rar;*.tar;*.gz",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() != true) return;
            var picked = App.Config.Settings.BgiPickedPackagePaths ??= new List<string>();
            if (!picked.Contains(dlg.FileName, StringComparer.OrdinalIgnoreCase))
            {
                picked.Insert(0, dlg.FileName);
                ConfigStore.Save(App.Config);
            }
            await RefreshLocalPackagesAsync(dlg.FileName);
        }

        // ══════════ 开始更新 ══════════

        private async void StartUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;

            bool usesOnline = UsesOnline;
            var release = OnlinePackageBox.SelectedItem as BgiOnlineSources.Package;
            if (usesOnline && release == null) return;
            string zip = (LocalPackageBox.SelectedItem as LocalPackage)?.Path ?? "";
            if (!usesOnline && (zip.Length == 0 || !File.Exists(zip)))
            {
                ThemedMessage.Info(Window.GetWindow(this), "缺少更新包", "请先选择一个更新包（zip / 7z / rar）。");
                return;
            }

            var targets = _rows
                .Where(r => r.Check?.IsChecked == true)
                .Select(r => (r.UserName, r.BgiPath))
                .ToList();

            if (targets.Count == 0)
            {
                ThemedMessage.Info(Window.GetWindow(this), "没选账号", "请至少勾选一个要更新的账号。");
                return;
            }

            // 检查路径
            var bad = targets.Where(t => string.IsNullOrWhiteSpace(t.BgiPath) || !File.Exists(t.BgiPath)).ToList();
            if (bad.Count > 0)
            {
                string names = string.Join("、", bad.Select(b => b.UserName));
                if (!ThemedMessage.Confirm(Window.GetWindow(this), "路径有问题",
                        "这些账号没有有效的 BGI 路径：\n\n" + names
                        + "\n\n跳过它们继续更新其他账号吗？"))
                    return;
                targets = targets.Except(bad).ToList();
                if (targets.Count == 0) return;
            }

            using var cancellation = new CancellationTokenSource();
            _cts = cancellation;
            _logLines.Clear();
            if (LogText != null) LogText.Text = "";
            SetRunning(true);
            SetProgress(0, "准备更新");
            SetStatus("准备更新");
            string attempt = Guid.NewGuid().ToString("N");
            void RecordAttempt(string message) => ApplicationLog.Write("BGI", $"更新 {attempt} · {message}");
            RecordAttempt((usesOnline ? BgiOnlineSources.Label(SelectedSource) : Path.GetFileName(zip)) +
                " · 目标 " + string.Join("、", targets.Select(t => t.UserName)));
            AppendLog("═══ 开始更新 ═══");
            AppendLog(usesOnline ? "更新源：" + BgiOnlineSources.Label(SelectedSource) : "更新包：" + Path.GetFileName(zip));
            AppendLog("目标账号：" + string.Join("、", targets.Select(t => t.UserName)));
            AppendLog("");

            bool backupUser = BackupUserCheck.IsChecked == true;

            // ★ 改为批量更新：解压一次，并行复制
            //   （原来每个账号各自解压同一个包，CPU 满载、风扇狂转）
            var list = targets.Select(t => new BgiUpdater.Target
            {
                UserName = t.UserName,
                BgiExePath = t.BgiPath,
                AfterUpdate = App.Config.Settings.GetBgiUpdateAction(t.UserName, t.BgiPath),
                RequireAccess = () => Dispatcher.Invoke(() =>
                {
                    if (!AccountScope.Allows(t.UserName))
                        throw new InvalidOperationException("此 Windows 账号不在当前实例的管理范围内。");
                    if (!string.Equals(SavedUpdatePath(t.UserName), t.BgiPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("所选账号的 BetterGI 路径绑定已变更，请刷新后重试。");
                })
            }).ToList();
            bool startsTask = list.Any(t => t.AfterUpdate.StartsTask);

            bool finished = false;
            var progress = new BgiUpdater.BatchProgress(new Progress<BgiUpdater.Progress>(p =>
            {
                if (_cts != cancellation || finished || cancellation.IsCancellationRequested) return;
                SetProgress(p.Percent, $"总进度约 {p.Percent}% · {p.Text}");
                SetStatus(p.Text);
            }), usesOnline);

            DirectoryInfo? downloadDirectory = null;
            BgiLocalPackages.PackageFile? packageToDelete = null;
            string packageDirectory = PackageDirectory;
            bool deletePackage = DeletePackageCheck.IsChecked == true;
            try
            {
                if (usesOnline && release != null)
                {
                    string accounts = string.Join("、", targets.Select(target => target.UserName));
                    var notices = new List<string>();
                    if (SelectedSource == BgiOnlineSources.Source.Manual) notices.Add("请确认手动更新源由可信发布者提供。");
                    notices.Add("安装包验证通过后，会先关闭所选账号的茶包助手，再关闭 BetterGI。");
                    if (startsTask) notices.Add("更新成功后，会按各账号的更新后操作执行。");
                    string stopNotice = string.Join("\n", notices);
                    if (!ThemedMessage.Confirm(Window.GetWindow(this), "确认应用云端版本",
                            $"下载并应用 {release.Version} 到 {accounts} 的 BetterGI 目录？\n\n{stopNotice}"))
                    {
                        SetProgress(0, "已取消");
                        SetStatus("已取消");
                        RecordAttempt("已取消");
                        return;
                    }

                    downloadDirectory = Directory.CreateTempSubdirectory("SoulLinkBgi-");
                    AppendLog("下载：" + release.Name);
                    progress.Report(0);
                    zip = await BgiOnlineSources.DownloadAsync(release, downloadDirectory.FullName, progress, cancellation.Token);
                    var savedDownload = await BgiLocalPackages.SaveDownloadedAsync(zip, packageDirectory,
                        release.Name, cancellation.Token);
                    zip = savedDownload.Path;
                    if (deletePackage) packageToDelete = savedDownload;
                    AppendLog("安装包已保存：" + zip);
                }
                else if (deletePackage)
                {
                    packageToDelete = await Task.Run(() => BgiLocalPackages.TrackForCleanup(zip), cancellation.Token);
                }

                IProgress<string> log = new Progress<string>(text =>
                {
                    if (_cts == cancellation) AppendLog(text);
                });
                var results = await BgiUpdater.UpdateBatchAsync(list, zip, backupUser,
                    log.Report, requireBetterGiExe: usesOnline, closeProcesses: true, progress, cancellation.Token, attempt);

                int ok = results.Count(r => r.Ok);
                int fail = results.Count - ok;
                int restarted = results.Count(r => r.TaskRestartRequested);
                string taskSummary = startsTask ? "，已请求启动 " + restarted + " 个任务" : "";
                if (packageToDelete != null && ok == list.Count && fail == 0 &&
                    !cancellation.IsCancellationRequested)
                {
                    try
                    {
                        bool removed = await Task.Run(packageToDelete.DeleteIfUnchanged);
                        AppendLog(removed ? "已删除本次使用的安装包。" : "未能确认安装包原文件，或文件无法删除。");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        AppendLog("无法清理本次安装包：" + ex.Message);
                    }
                }

                finished = true;
                var result = progress.Result(ok, list.Count, cancellation.IsCancellationRequested);
                SetProgress(result.Percent, result.Percent == 100 ? "100% · 更新完成" : result.Text);
                string summary = cancellation.IsCancellationRequested
                    ? $"已停止，成功 {ok} 个，未完成 {fail} 个"
                    : $"成功 {ok} 个，失败 {fail} 个" + taskSummary;
                SetStatus(summary);
                AppendLog("═══ " + summary + " ═══");
                RecordAttempt("结束 · " + summary);
                if (cancellation.IsCancellationRequested) return;
                if (fail == 0 && ok > 0)
                    ThemedMessage.Info(Window.GetWindow(this), "更新完成",
                        ok + " 个账号更新成功" + (startsTask ? taskSummary + "。\n\n详情看右侧日志。" : "。可以重新启动 BGI 了。"));
                else if (fail > 0)
                {
                    string failures = string.Join("\n", results.Where(result => !result.Ok)
                        .Select(result => $"「{result.UserName}」{result.Message}"));
                    ThemedMessage.Info(Window.GetWindow(this), "更新结束",
                        $"成功 {ok} 个，失败 {fail} 个{taskSummary}。\n\n{failures}");
                }
            }
            catch (OperationCanceledException)
            {
                string message = cancellation.IsCancellationRequested ? "已停止" : "连接更新源或下载超时";
                finished = true;
                SetProgress(progress.Percent, message);
                SetStatus(message);
                AppendLog(message);
                RecordAttempt(message);
            }
            catch (Exception ex)
            {
                finished = true;
                SetProgress(progress.Percent, "更新失败");
                SetStatus("更新失败");
                AppendLog("✕ 失败：" + ex.Message);
                RecordAttempt($"失败 · {ex.GetType().Name} · {ex.Message}");
                ThemedMessage.Error(Window.GetWindow(this), "BGI 更新失败", ex.Message);
            }
            finally
            {
                if (downloadDirectory != null)
                {
                    try { downloadDirectory.Delete(recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                _cts = null;
                SetRunning(false);
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            try { _cts?.Cancel(); } catch { }
            AppendLog("⏹ 已请求停止…");
            SetStatus("正在停止…");
        }

        /// <summary>打开备份目录。</summary>
        private void OpenBackup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = BgiUpdater.BackupRoot;
                Directory.CreateDirectory(dir);

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ThemedMessage.Error(Window.GetWindow(this), "打开失败", ex.Message);
            }
        }

        // ══════════ 状态 ══════════

        private void SetRunning(bool running)
        {
            _running = running;
            if (!running) RefreshSavedManualSource();
            UpdateButtonEnabled();
            BtnCancel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            UpdateSourceBox.IsEnabled = !running;
            LocalSourcePanel.IsEnabled = !running;
            OnlineSourcePanel.IsEnabled = !running;
            BtnBrowsePackageDirectory.IsEnabled = !running;
            BackupUserCheck.IsEnabled = !running;
            DeletePackageCheck.IsEnabled = !running;
            AccountOptions.IsEnabled = UserList.IsEnabled = !running;
        }

        private void SetStatus(string text)
        {
            try { StatusText.Text = text; } catch { }
        }

        private void SetProgress(int percent, string text)
        {
            ProgressText.Text = text;
            ProgressPercent.Text = $"{Math.Clamp(percent, 0, 100)}%";
            ProgressScale.ScaleX = Math.Clamp(percent, 0, 100) / 100.0;
        }

        /// <summary>
        /// 追加一行日志。
        /// ★ 只保留最近 500 行，避免日志越积越多把界面拖慢
        ///   （2244 个文件的解压日志会很长）。
        /// </summary>
        private void AppendLog(string line)
        {
            try
            {
                if (LogText == null) return;

                _logLines.Add(line);
                if (_logLines.Count > 500)
                    _logLines.RemoveRange(0, _logLines.Count - 500);

                LogText.Text = string.Join("\n", _logLines);

                // 滚动到底（用 Dispatcher 避免回调里重入）
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { LogScroll?.ScrollToEnd(); } catch { }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch { }
        }
    }
}
