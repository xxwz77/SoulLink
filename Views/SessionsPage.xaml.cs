using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class SessionsPage : UserControl
    {
        private readonly ObservableCollection<SessionVm> _items = new ObservableCollection<SessionVm>();
        private IDisposable? _refresh;
        private Window? _host;
        private ToolTip? _tip;
        private bool _active;
        private object? _query;

        public event Action<SessionInfo>? OpenProcessesRequested;
        public event Action<SessionInfo>? SaveAsActionRequested;
        public event Action<SessionInfo>? ConnectConsoleRequested;

        public SessionsPage()
        {
            InitializeComponent();
            Grid.ItemsSource = _items;

            Loaded += (_, _) =>
            {
                _host = Window.GetWindow(this);
                if (_host != null) _host.StateChanged += HostStateChanged;
                UpdateActivity();
            };
            Unloaded += (_, _) =>
            {
                if (_host != null) _host.StateChanged -= HostStateChanged;
                _host = null;
                OnPageDeactivated();
            };
            IsVisibleChanged += (_, _) => UpdateActivity();
            AutoRefresh.Checked += (_, _) => UpdateActivity();
            AutoRefresh.Unchecked += (_, _) => UpdateActivity();
        }

        public void Activate() => UpdateActivity();
        private void HostStateChanged(object? sender, EventArgs e) => UpdateActivity();

        private void UpdateActivity()
        {
            if (IsLoaded && IsVisible && _host?.WindowState != WindowState.Minimized) OnPageActivated();
            else OnPageDeactivated();
        }

        internal void OnPageActivated()
        {
            bool first = !_active;
            _active = true;
            if (AutoRefresh.IsChecked == true)
            {
                if (_refresh != null) return;
                _refresh = TickHub.Register("Sessions", 3, () =>
                {
                    if (_active && AutoRefresh.IsChecked == true) Refresh();
                });
                Refresh();
            }
            else
            {
                _refresh?.Dispose();
                _refresh = null;
                if (first && _items.Count == 0) Refresh();
            }
        }

        internal void OnPageDeactivated()
        {
            _active = false;
            _query = null;
            _refresh?.Dispose();
            _refresh = null;
            if (_tip != null) _tip.IsOpen = false;
            _tip = null;
        }

        public async void Refresh()
        {
            if (!_active || _query != null) return;
            var query = _query = new object();
            try
            {
                string? keep = (Grid.SelectedItem as SessionVm)?.Session.UserName;

                // ★ 优先读状态中心的快照（它每秒统一刷新一次，所有页面共用）。
                //   只有中心还没启动/太旧时才自己查，避免首帧空白。
                List<SessionInfo> all;
                var snap = AccountStateCenter.Sessions;
                bool snapFresh = snap.Count > 0
                    && (DateTime.Now - AccountStateCenter.LastRefresh).TotalSeconds < 5;
                if (snapFresh) all = snap;
                else all = await SessionService.QueryAsync().ConfigureAwait(true);
                if (_query != query) return;

                var users = AccountScope.Sessions(SessionService.FilterUsers(all));

                _items.Clear();
                foreach (var s in users) _items.Add(new SessionVm(s));

                CountText.Text = users.Count == 0
                    ? "当前没有用户会话"
                    : "共 " + users.Count + " 个会话在线";

                if (keep != null)
                {
                    var again = _items.FirstOrDefault(i => i.Session.UserName == keep);
                    if (again != null) Grid.SelectedItem = again;
                }
                else if (_items.Count > 0)
                {
                    Grid.SelectedItem = _items[0];
                }
            }
            catch (Exception error)
            {
                if (_query == query) CountText.Text = "读取会话失败，请稍后刷新";
                LogBus.Error("会话刷新失败：" + error.GetType().Name);
            }
            finally { if (_query == query) _query = null; }
        }

        public SessionInfo? SelectedSession => (Grid.SelectedItem as SessionVm)?.Session;

        private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var s = SelectedSession;
            if (s == null)
            {
                DetailUser.Text = "—";
                DetailSub.Text = "未选择会话";
                DetailSid.Text = "—";
                DetailConn.Text = "—";
                return;
            }
            DetailUser.Text = s.UserName;
            DetailSub.Text = s.Badge + " · 空闲 " + s.IdleDisplay;
            DetailSid.Text = "#" + s.Id;
            DetailConn.Text = string.IsNullOrWhiteSpace(s.SessionName) ? "(无)" : s.SessionName;
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

        private void OpenProgram_Click(object sender, RoutedEventArgs e)
        {
            var s = SelectedSession;
            if (s == null) { Toast("请先选择一个会话。"); return; }

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "要在这个用户桌面上打开哪个程序？",
                Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                CheckFileExists = false
            };
            if (dlg.ShowDialog() != true) return;

            RunOpen(s, dlg.FileName);
        }

        private async void RunOpen(SessionInfo s, string exe, string? args = null)
        {
            // 不再需要密码：投送走 SYSTEM 计划任务 + WTSQueryUserToken
            var account = App.Config.Accounts.FirstOrDefault(a =>
                string.Equals(a.UserName, s.UserName, StringComparison.OrdinalIgnoreCase));
            if (account == null)
            {
                account = new Account { UserName = s.UserName };
                App.Config.Accounts.Add(account);
                ConfigStore.Save(App.Config);
            }

            var target = new ActionService.Target { Account = account, Session = s };
            var tool = await Task.Run(() => ActionService.EnsureToolAsync(App.Config));
            if (!tool) { Toast("需要管理员权限才能投送进程。"); return; }

            LogBus.Write(LogLevel.Run, "在 " + s.UserName + " 的会话中打开 " + System.IO.Path.GetFileName(exe));
            var r = await Task.Run(() => ActionService.LaunchFromDesktopAsync(target, exe, args));
            LogBus.Write(r.Ok ? LogLevel.Ok : LogLevel.Error, r.Message);
            Toast(r.Message);
        }

        private void ConnectConsole_Click(object sender, RoutedEventArgs e)
        {
            var s = SelectedSession;
            if (s == null) { Toast("请先选择一个会话。"); return; }
            ConnectConsoleRequested?.Invoke(s);
        }

        private void ViewProcesses_Click(object sender, RoutedEventArgs e)
        {
            var s = SelectedSession;
            if (s == null) { Toast("请先选择一个会话。"); return; }
            OpenProcessesRequested?.Invoke(s);
        }

        private void SaveAsAction_Click(object sender, RoutedEventArgs e)
        {
            var s = SelectedSession;
            if (s == null) { Toast("请先选择一个会话。"); return; }
            SaveAsActionRequested?.Invoke(s);
        }

        private async void Toast(string msg)
        {
            if (!_active) return;
            if (_tip != null) _tip.IsOpen = false;
            var tip = _tip = new ToolTip { Content = msg, PlacementTarget = this, IsOpen = true };
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (_tip != tip) return;
            tip.IsOpen = false;
            _tip = null;
        }
    }
}
