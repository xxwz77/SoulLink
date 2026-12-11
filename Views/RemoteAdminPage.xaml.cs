using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 账号与会话页：本机 Windows 账户 + RDP Wrapper（TermWrap）。
    ///
    /// 对应原来 bat 脚本的功能：
    ///   1 新增远程桌面用户 → 这里（新建用户，可自动入组、自动生成连接配置）
    ///   2 远程桌面端口开关 → 保留在用户与账号区（见端口开关）
    ///   3 家庭版加组策略   → 未实现（当前系统是专业版，本身就有组策略）
    ///   4 打开组策略编辑器 → 系统工具
    ///   5 sfc 系统修复     → 系统工具
    ///   6 显隐用户         → 这里（每行的显示/隐藏按钮）
    ///   7 删除用户         → 这里（危险操作，二次确认）
    /// 另加：密码永不过期、RDP Wrapper 管理
    /// </summary>
    public partial class RemoteAdminPage : UserControl
    {
        private List<LocalUserInfo> _users = new();
        private bool _busy;

        public RemoteAdminPage()
        {
            InitializeComponent();
            // ★ 3.1.11：按钮被挡住时用户点了，就把原因写到提示行（并让提示行闪一下）。
            //   以前是 IsEnabled=false，点击被 WPF 直接吞掉，用户只看到"点了没反应"。
            BtnCreateUser.BlockedFeedback = ShowNewUserHint;
            NewHostText.Text = "连接地址：" + AccountProvisioner.NextLoopbackHost(App.Config.Accounts);
            ValidateNewUser();
        }

        /// <summary>把「为什么点不动」显示到提示行，并让这一行短暂高亮，避免用户漏看。</summary>
        private void ShowNewUserHint(string hint)
        {
            try
            {
                NewValidText.Text = hint;
                NewValidText.Foreground = UiBrush.Get("RoseBrush");
                if (ThemeManager.AnimationsDisabled) return;
                var fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(650))
                {
                    AutoReverse = true,
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase()
                };
                NewValidText.BeginAnimation(OpacityProperty, fade);
            }
            catch { }
        }


        // ── 日志 ─────────────────────────────────────────────────────────

        private void Log(string msg, bool isError = false, string? component = null)
        {
            try
            {
                var line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
                LogText.Text += (LogText.Text.Length == 0 ? "" : Environment.NewLine) + line;
                LogScroll.ScrollToEnd();
                if (component != null)
                    ApplicationLog.Write(component, msg);
                else if (isError)
                    LogBus.Error("账号与会话", msg);
            }
            catch { }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => LogText.Text = "";

        // ── 加载 ─────────────────────────────────────────────────────────

        public async Task ReloadAsync()
        {
            if (_busy) return;
            _busy = true;
            try
            {
                SubTitle.Text = "当前系统：" + DescribeWindowsVersion();

                if (!LocalUserService.IsElevated())
                    Log("警告：当前不是管理员权限，多数操作会失败", true);

                _users = await LocalUserService.ListAsync();
                RenderUsers();

                WrapDirBox.Text = string.IsNullOrWhiteSpace(WrapDirBox.Text)
                    ? RdpWrapService.ConfiguredWrapDir() ?? RdpWrapService.DefaultWrapDir
                    : WrapDirBox.Text;
                RefreshWrapStatus();
            }
            catch (Exception ex)
            {
                Log("加载失败：" + ex.Message, true);
            }
            finally { _busy = false; }
        }

        private static string DescribeWindowsVersion()
        {
            int build = Environment.OSVersion.Version.Build;
            string buildNumber = build.ToString();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                if (key == null) return $"Windows · 内部版本 {buildNumber}";

                string? productName = (key.GetValue("ProductName") as string)?.Trim();
                string? release = (key.GetValue("DisplayVersion") as string)?.Trim();
                bool isClient = string.Equals(key.GetValue("InstallationType") as string, "Client", StringComparison.OrdinalIgnoreCase);

                // Windows 11 still reports some client editions as Windows 10 in ProductName.
                if (isClient && build >= 22000)
                {
                    if (string.IsNullOrEmpty(productName)) productName = "Windows 11";
                    else if (productName.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
                        productName = "Windows 11" + productName["Windows 10".Length..];
                }
                if (string.IsNullOrWhiteSpace(release) && build < 19042)
                    release = (key.GetValue("ReleaseId") as string)?.Trim();
                if (key.GetValue("UBR") is int revision && revision >= 0)
                    buildNumber += "." + revision;

                string name = string.IsNullOrEmpty(productName) ? "Windows" : productName;
                string releaseLabel = string.IsNullOrEmpty(release) ? "" : " " + release;
                return $"{name}{releaseLabel} · 内部版本 {buildNumber}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return $"Windows · 内部版本 {buildNumber}";
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            try { await ReloadAsync(); Log("已刷新"); }
            catch (Exception ex) { Log("刷新失败：" + ex.Message, true); }
        }

        // ── 用户列表 ─────────────────────────────────────────────────────

        private void RenderUsers()
        {
            UserList.Children.Clear();
            // 内置账户恢复展示，但仅供查看，不提供任何修改操作。

            if (_users.Count == 0)
            {
                NoUserHint.Visibility = Visibility.Visible;
                NoUserHint.Text = "没有读到本地用户。";
                UserSummary.Text = "";
                return;
            }

            NoUserHint.Visibility = Visibility.Collapsed;
            int hiddenCount = _users.Count(u => u.Hidden);
            int remoteCount = _users.Count(u => u.IsRemoteUser);
            UserSummary.Text = "共 " + _users.Count + " 个账户 · "
                + remoteCount + " 个可远程登录 · "
                + hiddenCount + " 个已隐藏";

            foreach (var u in _users) UserList.Children.Add(BuildRow(u));
        }

        private static bool IsKnownBuiltInName(string name)
        {
            string bare = name.Contains('\\') ? name.Substring(name.LastIndexOf('\\') + 1) : name;
            string[] names = { "Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount", "defaultuser0", "All Users", "Default" };
            return names.Any(n => string.Equals(n,bare,StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsReadOnly(LocalUserInfo u) => u.IsBuiltIn || IsKnownBuiltInName(u.Name);

        private UIElement BuildRow(LocalUserInfo u)
        {
            var grid = new Grid { Height = 30, Background = Brushes.Transparent };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 用户名
            var name = new TextBlock
            {
                Text = u.Name,
                FontSize = 11.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = UiBrush.Get("TextPrimary")
            };
            Grid.SetColumn(name, 0);
            grid.Children.Add(name);

            // 远程桌面 勾
            var rem = MakeMark(u.IsRemoteUser, "可远程登录", "未加入 Remote Desktop Users");
            Grid.SetColumn(rem, 1);
            grid.Children.Add(rem);

            // 管理员 勾
            var adm = MakeMark(u.IsAdmin, "管理员", "普通用户");
            Grid.SetColumn(adm, 2);
            grid.Children.Add(adm);

            // 密码永不过期
            var pwd = new TextBlock
            {
                Text = u.PasswordNeverExpires ? "永不过期" : "会过期",
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiBrush.Get(u.PasswordNeverExpires ? "TextSecondary" : "TextMuted")
            };
            Grid.SetColumn(pwd, 3);
            grid.Children.Add(pwd);

            // 状态
            var status = new TextBlock
            {
                Text = (u.Enabled ? "启用" : "已禁用") + (u.Hidden ? " · 已隐藏" : "")
                        + (IsReadOnly(u) ? " · 内置" : ""),
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiBrush.Get(u.Hidden || !u.Enabled ? "TextMuted" : "TextSecondary")
            };
            Grid.SetColumn(status, 4);
            grid.Children.Add(status);

            // 操作
            var ops = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            if (IsReadOnly(u))
                ops.Children.Add(new TextBlock { Text="仅供查看", FontSize=9.5, Foreground=UiBrush.Get("TextMuted"), VerticalAlignment=VerticalAlignment.Center });
            else
            {
                if (!string.Equals(u.Name,SessionService.CurrentUser,StringComparison.OrdinalIgnoreCase))
                    ops.Children.Add(MiniButton(u.Hidden ? "显示" : "隐藏",
                        u.Hidden ? "让该账户重新出现在登录界面" : "从登录界面隐藏该账户",
                        () => ToggleHiddenAsync(u)));
                ops.Children.Add(MiniButton("修改密码", "修改 Windows 密码，并同步保存的连接密码", () => ChangePasswordAsync(u)));
                ops.Children.Add(MiniButton(u.PasswordNeverExpires ? "恢复过期" : "永不过期", "设置密码是否永不过期", () => ToggleExpireAsync(u)));
                // ★ 文案区分：这里删的是 Windows 账户（不可恢复）。
        //   「RDP 配置」页的「移除此配置」只删连接配置，两回事。
        ops.Children.Add(MiniButton("删除账户", "删除该 Windows 账户（不可恢复，同时移除其连接配置）", () => DeleteUserAsync(u), danger: true));
            }
            Grid.SetColumn(ops, 5);
            grid.Children.Add(ops);

            var wrap = new Border { Child = grid, BorderBrush = UiBrush.Get("TextPrimary", 0x10),
                                    BorderThickness = new Thickness(0, 0, 0, 1) };
            return wrap;
        }

        private UIElement MakeMark(bool on, string yes, string no)
        {
            return new TextBlock
            {
                Text = on ? "\u2714" : "\u2014",
                ToolTip = on ? yes : no,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = on ? UiBrush.Get("MintBrush")
                                : UiBrush.Get("TextMuted")
            };
        }

        private Button MiniButton(string text, string tip, Func<Task> onClick, bool danger = false)
        {
            var b = new Button
            {
                Content = text,
                ToolTip = tip,
                FontSize = 9.5,
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(4, 0, 0, 0),
                Cursor = Cursors.Hand,
                Style = (Style)FindResource(danger ? "DangerButton" : "GhostButton")
            };
            b.Click += async (_, __) =>
            {
                try { b.IsEnabled = false; await onClick(); }
                catch (Exception ex) { Log("操作失败：" + ex.Message, true); }
                finally { b.IsEnabled = true; }
            };
            return b;
        }

        // ── 用户操作 ─────────────────────────────────────────────────────

        private async Task ToggleHiddenAsync(LocalUserInfo u)
        {
            var r = LocalUserService.SetHidden(u.Name, !u.Hidden);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + "：" + r.Output, !r.Ok);
            await ReloadAsync();
        }

        private async Task ChangePasswordAsync(LocalUserInfo u)
        {
            var dlg = new ChangePasswordWindow(u.Name, u.PasswordNeverExpires) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true || dlg.Password == null) return;
            var r = await LocalUserService.SetPasswordAsync(u.Name, dlg.Password, dlg.NeverExpire);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + "：" + r.Output, !r.Ok);
            if (!r.Ok) return;
            foreach (var account in App.Config.Accounts.Where(a => string.Equals(a.UserName,u.Name,StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.RdpUserName,u.Name,StringComparison.OrdinalIgnoreCase)))
                ConfigStore.SetPassword(account, dlg.Password);
            ConfigStore.Save(App.Config);
            await ReloadAsync();
        }

        private async Task ToggleExpireAsync(LocalUserInfo u)
        {
            var r = await LocalUserService.SetPasswordNeverExpiresAsync(u.Name, !u.PasswordNeverExpires);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + " 密码策略：" + r.Output, !r.Ok);
            await ReloadAsync();
        }

        private async Task DeleteUserAsync(LocalUserInfo u)
        {
            if (!Dialogs.Confirm(
                "确定删除账户「" + u.Name + "」吗？\n\n" +
                "这会永久删除该用户的配置文件与个人数据，且不可恢复。\n" +
                "如果该用户正在挂机，请先关闭其会话。",
                "删除 Windows 账户（危险操作）", true))
                return;

            // ★ 删除前检测活动/断开会话：该账户可能仍有 RDP 会话在线。
            //   实测 net user X /delete 即使有会话也能删掉（exit 0），但删掉后
            //   那些会话会失去账户（变成孤儿会话），中控台里已打开的连接也会失效。
            //   所以这里明确告知后果，而不是让用户点完才发现画面断了。
            try
            {
                var sessions = await SessionService.QueryAsync();
                var live = sessions
                    .Where(s => string.Equals(SessionService.BareName(s.UserName), u.Name,
                        StringComparison.OrdinalIgnoreCase)
                        && (s.IsActive || s.IsDisconnected))
                    .ToList();
                if (live.Count > 0)
                {
                    var states = live.Select(s => s.Badge).Distinct().ToList();
                    if (!Dialogs.Confirm(
                        "该账户当前还有会话处于在线/断开状态（" + string.Join("、", states) + "）。\n\n" +
                        "删除 Windows 账户后，这些会话将失去账户，中控台里对应的连接配置也会一并移除。\n" +
                        "确定继续删除吗？",
                        "删除 Windows 账户（仍有活动会话）", true))
                        return;
                }
            }
            catch { /* 会话查询失败不阻断删除 */ }

            var r = await LocalUserService.DeleteAsync(u.Name);
            Log((r.Ok ? "✔ " : "✘ ") + "删除 " + u.Name + "：" + r.Output, !r.Ok);

            if (r.Ok)
            {
                // ★ 同步清理中控台（RDP 配置页）里的连接配置。
                //   否则删除 Windows 账户后，中控台列表仍会显示一个指向已删除账户的
                //   配置条目——这正是「删除用户会自己回来」的根源之一（两处删除不联动）。
                int removed = App.Config.Accounts.RemoveAll(a =>
                    string.Equals(a.UserName, u.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a.RdpUserName, u.Name, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    ConfigStore.Save(App.Config);
                    if (Application.Current?.MainWindow is MainWindow main)
                        main.ConsoleView.RebuildUserList();
                }
            }
            await ReloadAsync();
        }

        // ── 新建用户 ─────────────────────────────────────────────────────

        private void NewField_TextChanged(object sender, TextChangedEventArgs e) => ValidateNewUser();
        private void NewPassword_Changed(object sender, RoutedEventArgs e) => ValidateNewUser();
        /// <summary>
        /// 实时校验「新建用户」表单。
        ///
        /// ★★ 3.1.11 交互修正（用户实测原话）：
        ///    「创建用户按钮无法点击，不能创建用户」
        ///    「没有点击动作，不能点的时候没有变灰色。交互性太差。」
        ///    以前不满足条件时直接 BtnCreateUser.IsEnabled = false —— 禁用控件收不到鼠标事件，
        ///    用户点上去毫无反馈；而且按钮只是变淡，看上去仍然能点。
        ///    现在改成 IsBlocked（按钮始终可点、外观置灰），并把「还差哪一项」写进提示行；
        ///    用户真去点，也会看到明确的说明，而不是静默无反应。
        /// </summary>
        private bool ValidateNewUser()
        {
            string user = NewUserBox.Text?.Trim() ?? "", pwd = NewPwdBox.Password ?? "", pwd2 = NewPwd2Box.Password ?? "";
            string error = user.Length == 0 ? "" : LocalUserService.ValidateUserName(user) ?? "";
            if (error.Length == 0 && pwd.Length > 0) error = LocalUserService.ValidatePassword(pwd,user) ?? "";
            if (error.Length == 0 && pwd2.Length > 0 && pwd != pwd2) error = "两次输入的密码不一致";

            bool ready = user.Length > 0 && pwd.Length > 0 && pwd == pwd2 && error.Length == 0;

            // 提示行：有错说错；没错但没填完就说"还差什么"，别让用户猜。
            NewValidText.Text = error.Length > 0 ? error : (ready ? "" : MissingHint(user, pwd, pwd2));

            BtnCreateUser.IsBlocked = !ready;
            BtnCreateUser.BlockedHint = error.Length > 0 ? error : MissingHint(user, pwd, pwd2);
            return ready;
        }

        /// <summary>列出还差哪几项，用逗号连起来（用户点不可用按钮时看到的就是这句）。</summary>
        private static string MissingHint(string user, string pwd, string pwd2)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (user.Length == 0) missing.Add("Windows 用户名");
            if (pwd.Length == 0) missing.Add("密码");
            else if (pwd2.Length == 0) missing.Add("再次输入密码");
            return missing.Count == 0 ? "表单还没填完" : "还差：" + string.Join("、", missing);
        }
        private async void CreateUser_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateNewUser()) return;
            string user = NewUserBox.Text.Trim(), pwd = NewPwdBox.Password, nick = NewNickBox.Text?.Trim() ?? "";
            // ★ 3.1.11：创建过程用 IsBlocked 挡住重复点击，不用 IsEnabled=false。
            //   禁用会让按钮在"创建中"这几秒里再次变成点不动的死角；
            //   IsBlocked 给的是同样的灰底不可点，但点了会说"正在创建，请稍候"。
            BtnCreateUser.IsBlocked = true;
            BtnCreateUser.BlockedHint = "正在创建，请稍候…";
            BtnCreateUser.Content = "创建中…";
            try
            {
                var spec = new LocalUserService.CreateSpec { UserName=user, Password=pwd, AddToAdministrators=NewAdminCheck.IsChecked==true, AddToRemoteDesktopUsers=NewRemoteCheck.IsChecked==true, Hide=NewHideCheck.IsChecked==true, PasswordNeverExpires=NewNeverExpireCheck.IsChecked==true };
                var result = await LocalUserService.CreateAsync(spec);
                if (!result.Ok) { NewValidText.Text=result.Output; Log("创建失败："+result.Output,true); return; }
                if (NewConfigCheck.IsChecked==true) AccountProvisioner.Persist(AccountProvisioner.Create(user,pwd,nick,App.Config.Accounts));
                Log("已创建账户："+user);
                NewUserBox.Clear(); NewPwdBox.Clear(); NewPwd2Box.Clear(); NewNickBox.Clear();
                await ReloadAsync();
                NewHostText.Text = "连接地址：" + AccountProvisioner.NextLoopbackHost(App.Config.Accounts);
                if (Application.Current?.MainWindow is MainWindow main) main.ConsoleView.RebuildUserList();
            }
            catch (Exception ex) { NewValidText.Text=ex.Message; Log("创建失败："+ex.Message,true); }
            finally { BtnCreateUser.Content="创建用户"; ValidateNewUser(); }
        }

        // ── RDP Wrapper ──────────────────────────────────────────────────

        private void RefreshWrapStatus()
        {
            try
            {
                var st = RdpWrapService.GetStatus(WrapDirBox.Text?.Trim() ?? "");
                WrapStatusText.Text = st.Summary;
                WrapStatusText.Foreground = st.Installed && st.DllLoaded
                    ? UiBrush.Get("MintBrush")
                    : st.Installed ? UiBrush.Get("AmberBrush")
                                   : UiBrush.Get("TextSecondary");

                WrapDetail.Text =
                    (st.DllExists ? "DLL✓" : "DLL✗") +
                    " · 服务" + (st.ServiceRunning ? "运行" : "停止") +
                    " · 已加载" + (st.DllLoaded ? "✓" : "✗") +
                    " · " + (string.IsNullOrWhiteSpace(st.CurrentServiceDll) ? "未设置" : st.CurrentServiceDll) +
                    (RdpWrapService.HasBackup() ? "  [已备份原始值]" : "  [无备份]");
            }
            catch (Exception ex) { Log("读取 RDP Wrapper 状态失败：" + ex.Message, true); }
        }

        private void BtnBrowseWrap_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "选择 RDP Wrapper 安装目录",
                    SelectedPath = System.IO.Directory.Exists(WrapDirBox.Text)
                        ? WrapDirBox.Text : RdpWrapService.DefaultWrapDir
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    WrapDirBox.Text = dlg.SelectedPath;
                    RefreshWrapStatus();
                }
            }
            catch (Exception ex) { Log("选择目录失败：" + ex.Message, true); }
        }

        /// <summary>
        /// 一键安装 / 更新 RDP Wrapper。
        ///
        /// ★ 用户诉求（原话）：「每次更新系统，导入 0 开头的注册表就可以使用多用户了」
        ///   「确保能使用，越简单越好，我每次都要去找文件，然后还得重启」。
        ///
        ///   所以这里做到：
        ///     ① 目录自动探测，不用手动找 RDP Wrap 目录
        ///     ② 注册表双写 CurrentControlSet + 实际 ControlSet00x（等同官方 0-*.reg）
        ///     ③ 不重启电脑，只重启 TermService
        ///     ④ 结果如实显示，不再"永远成功"
        /// </summary>
        private async void BtnInstallWrap_Click(object sender, RoutedEventArgs e)
        {
            // ① 目录：优先用输入框；为空时自动探测；都找不到就用默认目录（会自动创建+释放）
            string dir = WrapDirBox.Text?.Trim() ?? "";

            if (dir.Length == 0)
                dir = RdpWrapService.ConfiguredWrapDir() ?? RdpWrapService.DefaultWrapDir;
            if (!Path.IsPathFullyQualified(dir))
            {
                Log("请选择完整的本地安装目录。", true);
                return;
            }
            WrapDirBox.Text = dir;

            int running = RdpWrapService.CountActiveRdpSessions();

            string tip = running > 0
                ? "检测到 " + running + " 个正在活动的远程会话。\n\n" +
                  "重启远程桌面服务会让这些会话短暂断开，服务恢复后可重新连接。\n" +
                  "如果现在正在挂机，建议稍后再操作。\n\n"
                : "";

            if (!Dialogs.Confirm(
                "将把 TermService 指向：" + Environment.NewLine
                + System.IO.Path.Combine(dir, "TermWrap.dll") + Environment.NewLine + Environment.NewLine
                + tip +
                "不需要重启电脑，只会重启远程桌面服务。继续吗？",
                "安装 / 更新 RDP Wrapper", false))
                return;

            await RunWrapOperationAsync("正在安装并重启服务…", () => RdpWrapService.InstallAsync(dir, autoRestart: true));
        }

        private async void BtnApplyRdpPolicy_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(
                "把推荐的远程桌面会话主机设置写入本机计算机组策略，包括最多 10 个连接、画面编码、TCP 传输和音频重定向。刷新适用于整台电脑。\n\n" +
                "此操作无需安排重启 Windows 或远程桌面服务。图形和设备重定向设置请在新建的远程桌面会话中确认。若 WDDM 驱动策略有差异，将保留当前配置，因为切换驱动需要重启 Windows。",
                "应用推荐远程桌面组策略"))
                return;

            await RunWrapOperationAsync("正在应用推荐远程桌面组策略…", RdpGroupPolicy.ApplyRecommendedAsync, "RDP");
        }

        private async Task RunWrapOperationAsync(string progress, Func<Task<(bool ok, string message)>> operation,
            string? logComponent = null)
        {
            SetWrapControlsEnabled(false);
            Log(progress);
            WrapStatusText.Text = progress;
            string? error = null;
            try
            {
                var (ok, message) = await operation();
                Log((ok ? "✔ " : "✘ ") + message, !ok, logComponent);
                if (!ok) error = message;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                Log(error, true, logComponent);
            }
            finally
            {
                RefreshWrapStatus();
                if (error != null)
                {
                    WrapStatusText.Text = "操作失败";
                    WrapStatusText.Foreground = UiBrush.Get("RoseBrush");
                    WrapDetail.Text = error;
                }
                SetWrapControlsEnabled(true);
            }
        }

        private void SetWrapControlsEnabled(bool enabled)
        {
            BtnInstallWrap.IsEnabled = BtnRestoreWrap.IsEnabled = BtnBrowseWrap.IsEnabled =
                BtnApplyRdpPolicy.IsEnabled = WrapDirBox.IsEnabled = enabled;
        }

        private async void BtnRestoreWrap_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(
                "恢复 TermService 为系统默认的 termsrv.dll？\n\n" +
                "这会关闭多用户同时远程登录的能力，并重启服务（当前 RDP 会话会断开）。",
                "恢复默认配置", true))
                return;

            await RunWrapOperationAsync("正在恢复配置并重启服务…", () => RdpWrapService.RestoreAsync(autoRestart: true));
        }
    }
}
