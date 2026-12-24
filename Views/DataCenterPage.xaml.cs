using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 数据中心：把账号状态中心的每账号快照直接可视化。
    ///
    /// ★ 用途是**核对**，不是操作：
    ///   自动化跑之前先来这里看一眼，确认"哪个账号 → 哪条会话 → 哪个 BGI → 当前任务"
    ///   都对得上，避免因为状态错位导致操作串到别的账号。
    /// ★ 只读：这个页面不修改任何数据。
    /// </summary>
    public partial class DataCenterPage : UserControl
    {
        private readonly DesktopPageRefresh _refreshTick = new("DataCenter");
        private DesktopDisplay _pageDisplay;
        internal RunLogPage RunLogView => (RunLogPage)(RunLogTab.Content ??= new RunLogPage());
        private string? _focusedAccountId;
        private string? _shownFocusUser;
        private readonly Dictionary<string, BgiAccountData> _bgiSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _bgiSnapshotGate = new(1, 1);
        private DateTime _lastBgiSnapshotAt;

        /// <summary>上一轮渲染依据的数据签名；相同就不重建视觉树。</summary>
        private string _lastSignature = "";
        /// <summary>t64：上次整页重建的时刻 —— 用于强制冷却，防止签名高频变化导致每秒重建。</summary>
        private DateTime _lastRebuildAt = DateTime.MinValue;
        /// <summary>t64：两次整页重建之间的最小间隔（毫秒）。3 秒是实测安全的：状态显示延迟可接受，DWM 压力可忽略。</summary>
        private const int RebuildMinIntervalMs = 3000;

        // ══ t2 问题2：配置组卡片按组名合并 ═══════════════════════════════════
        private readonly Dictionary<string, string> _expandedGroupByAccount = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>今日某个配置组的一次运行（SQLite 与实时增量统一成这个形状）。</summary>
        private sealed class GroupRunView
        {
            public string RunId = "";
            public string Name = "";
            public ScriptGroupState State;
            public DateTime StartedAt = DateTime.MinValue;
            public DateTime EndedAt = DateTime.MinValue;
            public int ScriptCount;
            public int Picks;
            public string Detail = "";
            public bool EndUnconfirmed;
            // ── 轮次（2026-11-26）──────────────────────────────────────────
            //   锄地类：round_total>0，显示「N 轮」；好感/CD采集等无轮次概念，显示「N 次启动」。
            public int RoundIndex;
            public int RoundTotal;
            public int RoundCount;
            public string RoundHost = "";
            /// <summary>该组是否有轮次概念（锄地多世界）。</summary>
            public bool HasRounds => RoundTotal > 0 || RoundCount > 0;
            public TimeSpan? Duration
                => EndedAt > StartedAt && StartedAt != DateTime.MinValue
                   ? EndedAt - StartedAt : (TimeSpan?)null;
        }

        /// <summary>同名配置组今日的全部运行（Runs[0] = 最后一次）。</summary>
        private sealed class GroupAggregate
        {
            public string Name = "";
            public List<GroupRunView> Runs = new();
            public GroupRunView Last => Runs[0];
        }

        // ── t52：主程序数据中心改用 SQLite 作为「今日配置组」权威数据源 ──
        //   首帧显示 run.db 的今日记录（历史+当前），Tracker 只负责实时增量，
        //   异步加载、幂等合并（同组名+同时刻去重），UI 线程零 IO。
        private readonly Dictionary<string, IReadOnlyList<SoulLink.Services.RunRecord>> _sqliteTodayRuns
            = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unavailableTodayRuns = new(StringComparer.OrdinalIgnoreCase);
        private bool _sqliteLoading;
        private int _dataScopeGeneration;
        private int _todayRunsDirty = 1;
        private (string Id, string UserName, string RecordAccount)[] _todayRunScope = [];
        private DateTime _todayRunDay = DateTime.MinValue;
        /// <summary>上次查询今日运行记录的时刻。</summary>
        private DateTime _lastSqliteQuery = DateTime.MinValue;
        /// <summary>t71：查库最小间隔。3 秒足够跟上「配置组切换」这类低频变化。</summary>
        private const int SqliteQueryMinIntervalMs = 3000;


        // ── t70：轻量原地刷新时间戳（不重建整页）──────────────────────

        /// <summary>
        /// 保存运行状态、日志文件和数据中心占用的 TextBlock 引用，
        /// 由 RefreshLiveStamps 原地改 Text —— **不触发任何布局重建**。
        /// 
        /// ★ 为什么这样做：这两个字段每秒都在变（日志在写），
        ///   放进签名会导致每秒整页 Rebuild（就是 t64 修掉的卡死元凶），
        ///   不放又会「画面不刷新」（用户实测反馈）。
        ///   唯一正确的解：**只改这两个 Text 的字符串**，视觉树结构完全不动。
        ///   WPF 对一个 TextBlock 改 Text 只重排那一个元素，开销可忽略。
        /// </summary>
        private readonly Dictionary<string, (TextBlock Bgi, TextBlock LogFile, TextBlock TaskLine, TextBlock Center)> _liveStamps
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>原地刷新所有账号的时间戳文本（每次 Tick 调，开销 ~微秒级）。</summary>
        private void RefreshLiveStamps(IEnumerable<Account> accounts)
        {
            if (_liveStamps.Count == 0) return;
            try
            {
                foreach (var acc in accounts)
                {
                    if (string.IsNullOrWhiteSpace(acc.UserName)) continue;
                    if (!_liveStamps.TryGetValue(acc.Id, out var refs)) continue;
                    var st = GetDisplayState(acc);
                    if (st == null) continue;
                    BgiRuntimeStatus.RefreshVisible(st);
                    string bgiText = BgiStatusText(st);
                    if (refs.Bgi.Text != bgiText) refs.Bgi.Text = bgiText;

                    string logText = LogFileText(st);
                    if (refs.LogFile.Text != logText) refs.LogFile.Text = logText;
                    string taskLine = st.LastTaskLine.Length == 0 ? "—" : st.LastTaskLine;
                    if (refs.TaskLine.Text != taskLine) refs.TaskLine.Text = taskLine;

                    string centerText = LogBindingText(st)
                        + "  ·  " + FormatSize(BgiLogCenter.ResidentChars() * 2L) + "（全部账号）"
                        + "  ·  尾窗 " + CountLines(st.RecentLog) + " 行"
                        + "  ·  " + (st.RecentLogAt == DateTime.MinValue
                            ? "未采集"
                            : st.RecentLogAt.ToString("HH:mm:ss") + " 更新");
                    if (refs.Center.Text != centerText) refs.Center.Text = centerText;
                }
            }
            catch { }
        }

        /// <summary>
        /// 把"界面会显示的东西"压成一个字符串。
        /// ★ 只要它没变，重建出来的视觉树和现在完全一样，纯属白烧 CPU。
        /// </summary>
        private string BuildSignature(IEnumerable<Account> accounts)
        {
            var sb = new System.Text.StringBuilder(512);
            try
            {
                foreach (var a in accounts)
                {
                    sb.Append(a.Id).Append('|').Append(a.UserName).Append('|').Append(a.Caption).Append('|');
                    var st = GetDisplayState(a);
                    if (st == null) { sb.Append("null;"); continue; }
                    var currentGroup = BgiLogCenter.CurrentGroupForDisplay(st);
                    sb.Append(st.SessionId).Append(',')
                      .Append(st.SessionState).Append(',')
                      .Append(st.BgiRunning).Append(',')
                      .Append(st.BgiPid).Append(',')
                      .Append(st.Bound).Append(',')
                      .Append(st.LanLogSource).Append(',')
                      .Append(st.LanAgentOnline).Append(',')
                      .Append(currentGroup?.Name).Append(',')
                      .Append(currentGroup?.StartedAt.Ticks ?? st.StoppedAt.Ticks).Append(',')
                      .Append(BgiRuntimeStatus.ForDisplay(st)?.Running).Append(',')
                      .Append(st.OneDragon).Append(',')
                      .Append(st.Groups.Count).Append(',')
                      // ★★ t64 根治：**移除 ErrorCount/WarnCount/FailCount**。
                      //   它们是高频变化的计数器 —— A1 的 37MB 日志里报错很多，
                      //   这三个数每秒都在涨 → 签名每秒都变 → 每秒整页 Rebuild。
                      //   而整页 Rebuild（Children.Clear + 重建全部卡片）会产生海量
                      //   视觉树节点重排 → DWM 合成队列积压 → 整个桌面黑屏。
                      //
                      //   代价：这三个数字在界面上的更新会延迟到「其它字段变化时」才刷新。
                      //   这是**正确的取舍** —— 报错计数不值得用整页重建来换实时性。
                      .Append(st.DogfoodRoute).Append(',')
                      .Append(st.DogfoodValid).Append(',')
                      .Append(st.BgiPath).Append(';');
                    // ★★ t70：**时间戳不放进签名**（会每秒变 → 每秒重建 → 回到卡死老路）。
                    //   改成 Rebuild 之后「原地刷新时间戳文本」，见 RefreshLiveStamps()。
                    // ★ 绝对不要把 st.UpdatedAt 放进签名：它在每轮刷新里都会被
                    //   赋成 DateTime.Now，等于签名每秒都变，去重完全失效
                    //   （实测：加了它 CPU 从 13% 反弹到 52%）。

                }

                // 展开状态由卡片原地更新，不触发全页重建。
            }
            catch { }
            return sb.ToString();
        }

        public DataCenterPage()
        {
            InitializeComponent();
            InitializeAnalysis();
            Unloaded += (_, _) => OnPageDeactivated();
        }

        private void RefreshVisibleData() => RefreshVisibleData(catchUp: false);

        private void RefreshVisibleData(bool catchUp)
        {
            if (!_refreshTick.Visible || !IsVisible) return;
            if (CollectionTab.IsSelected)
            {
                UpdateAccountScopeSummary();
                RefreshCollection(force: catchUp);
                return;
            }
            if (AnalysisTab.IsSelected)
            {
                UpdateAccountScopeSummary();
                RefreshAnalysis(force: catchUp);
                return;
            }
            _ = RefreshBgiSnapshotsAsync();

            var accounts = AccountScope.Accounts(App.Config);
            ScheduleTodayRunsRefresh(accounts);
            var focused = FindFocusedAccount(accounts);
            // 删除或管理范围变化时优先移除旧卡片，常规状态更新仍使用重建冷却时间。
            if (_focusedAccountId != null && focused?.UserName != _shownFocusUser)
            {
                Rebuild();
                return;
            }

            // 时间戳原地更新，限制整页重建频率以避免持续触发 DWM 合成。
            IEnumerable<Account> displayAccounts = _focusedAccountId == null ? accounts
                : focused == null ? Array.Empty<Account>() : new[] { focused };
            RefreshLiveStamps(displayAccounts);
            string signature = BuildSignature(displayAccounts);
            if (signature == _lastSignature) return;
            var now = DateTime.UtcNow;
            if (!catchUp && (now - _lastRebuildAt).TotalMilliseconds < RebuildMinIntervalMs) return;
            _lastSignature = signature;
            _lastRebuildAt = now;
            Rebuild();
        }

        private Account? FindFocusedAccount(IEnumerable<Account> accounts)
            => _focusedAccountId == null ? null : accounts.FirstOrDefault(account =>
                account.Id == _focusedAccountId && !string.IsNullOrWhiteSpace(account.UserName));

        private AccountState? GetDisplayState(Account account)
        {
            var state = AccountStateCenter.Get(account.Id);
            if (state != null && state.LanLogSource == AccountScope.IsLanAgentPaired(account)
                && string.Equals(state.UserName, account.UserName, StringComparison.OrdinalIgnoreCase))
                return state;
            return null;
        }

        private static AccountState EmptyState(Account account)
            => new() { AccountId = account.Id, UserName = account.UserName, Caption = account.Caption,
                LanLogSource = AccountScope.IsLanAgentPaired(account), Bound = AccountScope.IsLanAgentPaired(account) };

        internal void OpenRunLog()
        {
            // Compatibility links have already supplied their own account and date.
            if (!RunLogTab.IsSelected)
            {
                SetDisplay(DesktopDisplay.Hidden);
                DataTabs.SelectedItem = RunLogTab;
            }
            SetDisplay(DesktopPageRefresh.For(Window.GetWindow(this)), entered: true);
        }

        private void SetFocusedAccount(string? accountId)
        {
            if (_focusedAccountId != accountId)
            {
                AccountCardsScroll.ScrollToTop();
                _dataScopeGeneration++;
            }
            _focusedAccountId = accountId;
        }

        internal void OnPageActivated(string? accountId)
        {
            if (RunLogTab.IsSelected)
            {
                SetDisplay(DesktopDisplay.Hidden);
                accountId ??= RunLogView.SelectedAccountId;
                SyncAnalysisDayFromLog();
                DataTabs.SelectedItem = AnalysisTab;
            }
            SetFocusedAccount(accountId);
            SetDisplay(DesktopPageRefresh.For(Window.GetWindow(this)), entered: true);
        }

        internal void SetDisplay(DesktopDisplay display, bool entered = false)
        {
            _pageDisplay = display;
            // RunLogPage owns its own TickHub registration while selected.
            bool showLog = RunLogTab.IsSelected && display != DesktopDisplay.Hidden;
            if (showLog)
            {
                AccountScopeBar.Visibility = Visibility.Collapsed;
                RunLogView.SetDisplay(display);
            }
            else if (RunLogTab.Content is RunLogPage log) log.SetDisplay(DesktopDisplay.Hidden);

            bool wasVisible = _refreshTick.Visible;
            bool catchUp = _refreshTick.Update(showLog ? DesktopDisplay.Hidden : display, RefreshVisibleData);
            if (!_refreshTick.Visible)
            {
                if (wasVisible)
                {
                    _dataScopeGeneration++;
                    CancelAnalysis();
                    CancelCollection();
                    BgiLogCenter.Changed -= MarkTodayRunsDirty;
                }
                return;
            }
            if (!wasVisible) BgiLogCenter.Changed += MarkTodayRunsDirty;
            if (!catchUp && !entered) return;
            _lastBgiSnapshotAt = _lastSqliteQuery = DateTime.MinValue;
            MarkTodayRunsDirty();
            if (entered) Activate();
            else RefreshVisibleData(catchUp: true);
        }

        public void Activate()
        {
            if (!_refreshTick.Visible || !IsVisible) return;
            if (CollectionTab.IsSelected || AnalysisTab.IsSelected)
            {
                RefreshVisibleData(catchUp: true);
                return;
            }
            _ = RefreshBgiSnapshotsAsync();
            ScheduleTodayRunsRefresh(AccountScope.Accounts(App.Config));
            _lastSignature = "";
            Rebuild();
        }

        internal void OnPageDeactivated() => SetDisplay(DesktopDisplay.Hidden);

        private void ReturnToOverview_Click(object sender, RoutedEventArgs e)
            => (Window.GetWindow(this) as MainWindow)?.NavigateTo("overview");

        private void ShowAllAccounts_Click(object sender, RoutedEventArgs e)
            => (Window.GetWindow(this) as MainWindow)?.NavigateTo("datacenter");

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            BtnRefresh.IsEnabled = false;
            try
            {
                if (RunLogTab.IsSelected)
                {
                    RunLogView.Refresh();
                    return;
                }
                if (CollectionTab.IsSelected)
                {
                    RefreshCollection(force: true);
                    return;
                }
                if (AnalysisTab.IsSelected)
                {
                    RefreshAnalysis(force: true);
                    return;
                }
                int generation = _dataScopeGeneration;
                await RefreshBgiSnapshotsAsync(force: true);
                if (generation != _dataScopeGeneration || !_refreshTick.Visible || !AccountDataTab.IsSelected) return;
                _lastSqliteQuery = DateTime.MinValue;
                ScheduleTodayRunsRefresh(AccountScope.Accounts(App.Config));
                _lastSignature = "";
            }
            finally { BtnRefresh.IsEnabled = true; }
        }

        private readonly Dictionary<(string Account, string Title), bool> _openSections = new();
        private sealed record DataOwner(string Id, string Label);
        private bool _syncOwners;

        private static string SnapshotTime()
        {
            var time = AccountStateCenter.LastRefresh;
            return time == DateTime.MinValue ? "等待账号快照" : $"快照更新于 {time:HH:mm:ss}";
        }

        private void SyncAccountChoices(IEnumerable<Account> accounts)
        {
            var choices = accounts.Where(a => !string.IsNullOrWhiteSpace(a.UserName))
                .Select(a => new DataOwner(a.Id, a.Caption)).Prepend(new DataOwner("", "全部账号")).ToArray();
            _syncOwners = true;
            try
            {
                if (AnalysisOwner.ItemsSource is not DataOwner[] previous || !previous.SequenceEqual(choices))
                    AnalysisOwner.ItemsSource = AccountDataOwner.ItemsSource = choices;
                string id = _focusedAccountId ?? "";
                if (!Equals(AnalysisOwner.SelectedValue, id)) AnalysisOwner.SelectedValue = id;
                if (!Equals(AccountDataOwner.SelectedValue, id)) AccountDataOwner.SelectedValue = id;
            }
            finally { _syncOwners = false; }
        }

        private void DataOwner_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_syncOwners || !_analysisReady || sender is not ComboBox { SelectedItem: DataOwner owner }) return;
            if (owner.Id.Length > 0 && !AccountScope.Accounts().Any(a => a.Id == owner.Id)) return;
            OnPageActivated(owner.Id.Length == 0 ? null : owner.Id);
        }

        private void UpdateAccountScopeSummary()
        {
            var accounts = AccountScope.Accounts(App.Config);
            SyncAccountChoices(accounts);
            var focused = FindFocusedAccount(accounts);
            AccountScopeBar.Visibility = _focusedAccountId == null ? Visibility.Collapsed : Visibility.Visible;
            AccountScopeText.Text = _focusedAccountId == null ? "" : focused == null ? "当前账号不可查看"
                : $"当前账号：{focused.Caption}";
            AccountScopeText.ToolTip = focused?.UserName;
            SubTitle.Text = SnapshotTime();
        }

        // ── 渲染 ─────────────────────────────────────────────────────

        private void Rebuild()
        {
            try
            {
                // 账号是否显示由配置和管理范围决定。离线账号也保留卡片。
                var accounts = AccountScope.Accounts(App.Config);
                SyncAccountChoices(accounts);
                var allStates = accounts
                    .Where(a => !string.IsNullOrWhiteSpace(a.UserName))
                    .GroupBy(LanAgentLogs.RecordAccountFor,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .Select(a => GetDisplayState(a) ?? EmptyState(a))
                    .OrderBy(s => s.Caption, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var focused = FindFocusedAccount(accounts);
                _shownFocusUser = focused?.UserName;
                AccountScopeBar.Visibility = _focusedAccountId == null ? Visibility.Collapsed : Visibility.Visible;
                AccountScopeText.Text = _focusedAccountId == null ? "" : focused == null ? "当前账号不可查看"
                    : $"当前账号：{focused.Caption}";
                AccountScopeText.ToolTip = focused?.UserName;

                var states = _focusedAccountId == null ? allStates
                    : focused == null ? Array.Empty<AccountState>() : new[] { GetDisplayState(focused) ?? EmptyState(focused) };

                SubTitle.Text = SnapshotTime();

                FootNote.Text = "这里汇总每个账号的运行状态、BGI 路径、配置目录和快捷键。流程编辑器、启动台、更新页使用同一份账号数据。\n"
                    + "更换账号或路径会重新读取对应目录；BGI 的配置文件变更也会自动刷新。";

                _liveStamps.Clear();   // t70：旧 TextBlock 即将丢弃，引用不能留
                CardList.Children.Clear();

                if (states.Length == 0)
                {
                    CardList.Children.Add(new TextBlock
                    {
                        Text = _focusedAccountId == null
                            ? "还没有账号状态。确认配置里有账号，且状态中心已启动。"
                            : "所选账号已移除、超出当前管理范围，或未配置 Windows 用户名。",
                        Margin = new Thickness(4, 10, 4, 10),
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = UiBrush.Get("TextMuted")
                    });
                }

                for (int i = 0; i < states.Length; i++) CardList.Children.Add(BuildCard(states[i]));
            }
            catch (Exception ex)
            {
                SubTitle.Text = "渲染失败：" + ex.Message;
            }
        }

        /// <summary>是否主用户（当前进程所在会话、或 Windows console 会话）。</summary>
        private static bool IsMainUser(AccountState st, int selfSessionId)
        {
            try
            {
                if (selfSessionId > 0 && st.HasSession && st.SessionId == selfSessionId) return true;

                // 兜底：与当前登录用户同名，且没有独立会话
                var cur = SessionService.CurrentUser;
                if (!string.IsNullOrWhiteSpace(cur)
                    && string.Equals(SessionService.BareName(st.UserName),
                                     SessionService.BareName(cur), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            return false;
        }

        private async Task RefreshBgiSnapshotsAsync(bool force = false)
        {
            int generation = _dataScopeGeneration;
            if (force)
                await _bgiSnapshotGate.WaitAsync();
            else if ((DateTime.UtcNow - _lastBgiSnapshotAt).TotalSeconds < 5 || !_bgiSnapshotGate.Wait(0))
                return;
            try
            {
                if (generation != _dataScopeGeneration || !_refreshTick.Visible || !AccountDataTab.IsSelected) return;
                _lastBgiSnapshotAt = DateTime.UtcNow;
                var config = App.Config;
                string[] users = AccountScope.Accounts(config).Where(a => !AccountScope.IsLanAgentPaired(a)).Select(a => a.UserName)
                    .Where(user => !string.IsNullOrWhiteSpace(user)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var snapshots = await Task.Run(() =>
                {
                    if (force) AccountStateCenter.RefreshNow(config);
                    return users.Select(user => force ? BgiDataCenter.Refresh(user) : BgiDataCenter.Get(user)).ToArray();
                });
                if (generation != _dataScopeGeneration || !_refreshTick.Visible || !IsVisible || !AccountDataTab.IsSelected) return;
                var allowed = AccountScope.Accounts(App.Config).Select(account => account.UserName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                snapshots = snapshots.Where(snapshot => allowed.Contains(snapshot.UserName)).ToArray();
                bool changed = _bgiSnapshots.Count != snapshots.Length;
                foreach (var snapshot in snapshots)
                {
                    if (!_bgiSnapshots.TryGetValue(snapshot.UserName, out var previous)
                        || !string.Equals(SnapshotSignature(previous), SnapshotSignature(snapshot), StringComparison.Ordinal))
                        changed = true;
                }

                _bgiSnapshots.Clear();
                foreach (var snapshot in snapshots) _bgiSnapshots[snapshot.UserName] = snapshot;
                if (changed) _lastSignature = "";
            }
            catch (Exception ex) { App.AppendErrorLog("DataCenter.BgiSnapshots", ex); }
            finally
            {
                _bgiSnapshotGate.Release();
                if (generation != _dataScopeGeneration && _refreshTick.Visible && IsVisible && AccountDataTab.IsSelected)
                    _ = RefreshBgiSnapshotsAsync();
            }
        }

        private static string SnapshotSignature(BgiAccountData data)
            => data.ExePath + "|" + data.CancelTaskHotkey + "|" + data.Error
                + "|" + string.Join(",", data.OneDragonConfigs) + "|" + string.Join(",", data.ScriptGroups)
                + "|" + string.Join(",", data.DisplayHotkeys.Select(item => item.Name + "=" + item.Key));

        private static string BgiStatusText(AccountState state)
        {
            if (state.LanLogSource) return "局域网代理 · " + (state.LanAgentOnline ? "已连接" : "离线") + " · BGI 进程状态未知";
            if (!state.BgiRunning) return "未运行";
            string text = "运行中  PID " + state.BgiPid;
            var runtime = BgiRuntimeStatus.ForDisplay(state);
            return runtime == null ? text : text + "  ·  " + runtime.DisplayText();
        }

        private static string LogBindingText(AccountState state) => state.LanLogSource ? "局域网日志"
            : state.Bound ? "已绑定" : "未绑定（不读日志）";

        private static string LogFileText(AccountState state)
        {
            if (!string.IsNullOrWhiteSpace(state.BgiLogFile))
                return System.IO.Path.GetFileName(state.BgiLogFile) + "  " + state.BgiLogWrite.ToString("HH:mm:ss");
            return state.LanLogSource && state.GroupsReadError.Length > 0 ? state.GroupsReadError : "—";
        }

        private UIElement BuildCard(AccountState st)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = UiBrush.Get("TextPrimary", 0x20),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 8)
            };
            card.SetResourceReference(Theme.MoonFrame.EnabledProperty, "MoonFrameEnabled");
            card.SetResourceReference(Border.BackgroundProperty, "DesktopPanel");
            card.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
            card.SetResourceReference(Border.CornerRadiusProperty, "DesktopCardRadius");

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ── 标题行：昵称 + 用户名 + 状态灯 ──
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new Ellipse
            {
                Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Fill = st.BgiRunning ? UiBrush.Get("MintBrush")
                                     : UiBrush.Get("TextSecondary")
            });
            head.Children.Add(new TextBlock
            {
                Text = st.Caption,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiBrush.Get("TextPrimary")
            });
            if (!string.Equals(st.Caption, st.UserName, StringComparison.OrdinalIgnoreCase))
            {
                head.Children.Add(new TextBlock
                {
                    Text = "（" + st.UserName + "）",
                    FontSize = 11,
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = UiBrush.Get("TextSecondary")
                });
            }
            var header = new DockPanel();
            var analysis = BuildRunAnalysisButton(st.AccountId, "运行分析");
            DockPanel.SetDock(analysis, Dock.Right);
            header.Children.Add(analysis);
            header.Children.Add(head);
            root.Children.Add(header);



            // ── 左侧基本信息 ──
            var grid = new Grid { Margin = new Thickness(0) };
            Grid.SetColumn(grid,0);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 11; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            int row = 0;
            AddRow(grid, row++, "会话", st.LanLogSource ? "局域网代理" : st.HasSession
                ? ("#" + st.SessionId + "  " + st.SessionState)
                : "无会话（未登录）");
            int rowBgi = row;
            AddRow(grid, row++, "BGI", BgiStatusText(st));
            var shared = !st.LanLogSource && _bgiSnapshots.TryGetValue(st.UserName, out var snapshot)
                ? snapshot : new BgiAccountData { UserName = st.UserName, ExePath = st.BgiPath };
            if (!st.LanLogSource)
            {
                AddRow(grid, row++, "BGI 路径", shared.ExePath.Length == 0 ? "未设置" : shared.ExePath, mono: true);
                AddRow(grid, row++, "配置目录", shared.RootPath.Length == 0 ? "—" : shared.DirectoryOf("User"), mono: true);
                AddRow(grid, row++, "配置组", shared.ScriptGroups.Count + " 个：" + (shared.ScriptGroups.Count == 0 ? "未发现" : string.Join("、", shared.ScriptGroups)));
                AddRow(grid, row++, "一条龙", shared.OneDragonConfigs.Count + " 个：" + (shared.OneDragonConfigs.Count == 0 ? "未发现" : string.Join("、", shared.OneDragonConfigs)));
                AddRow(grid, row++, "停止快捷键", shared.HotkeyText);
                AddRow(grid, row++, "配置读取", shared.Error.Length > 0 ? shared.Error : (shared.ConfigExists ? "正常" : "尚未读取") + " · " + shared.ReadAt.ToString("HH:mm:ss"));
            }
            int rowLogFile = row;   // 记住行号，稍后取回 TextBlock 引用（t70 原地刷新用）
            AddRow(grid, row++, "日志文件", LogFileText(st), mono: true);
            int rowTaskLine = row;
            AddRow(grid, row++, "任务原文", st.LastTaskLine.Length == 0 ? "—" : st.LastTaskLine, mono: true);

            // ── 数据中心占用（回归哨兵：改造后应稳定在百 KB 级）──
            //   ★ 2.17.45 起不再保留日志原文，这里改成数据中心常驻量；
            //     如果这个数字开始涨到 MB 级，说明尾窗预算失守。
            //   ★ t61：用户要求恢复 —— 我 t60 时未经确认就删了它，是我越权了。
            long centerChars = BgiLogCenter.ResidentChars();
            long centerBytes = centerChars * 2L;
            int rowCenter = row;
            AddRow(grid, row++, "数据中心占用",
                LogBindingText(st)
                + "  ·  " + FormatSize(centerBytes) + "（全部账号）"
                + "  ·  尾窗 " + CountLines(st.RecentLog) + " 行"
                + "  ·  " + (st.RecentLogAt == DateTime.MinValue
                    ? "未采集"
                    : st.RecentLogAt.ToString("HH:mm:ss") + " 更新"));

            // 取回各状态行的值 TextBlock，供 RefreshLiveStamps 原地更新。
            try
            {
                TextBlock? tbBgi = FindCell(grid, rowBgi);
                TextBlock? tbLog = FindCell(grid, rowLogFile);
                TextBlock? tbTaskLine = FindCell(grid, rowTaskLine);
                TextBlock? tbCen = FindCell(grid, rowCenter);
                if (tbBgi != null && tbLog != null && tbTaskLine != null && tbCen != null)
                    _liveStamps[st.AccountId] = (tbBgi, tbLog, tbTaskLine, tbCen);
            }
            catch { }

            bool expand = _focusedAccountId != null || CardList.Children.Count == 0;
            AddSection(1, "账号快照", grid, expand);
            AddSection(2, "自动化使用的数据", BuildAutomationData(st), expand);
            AddSection(3, "快捷键", BuildHotkeyTable(shared), false);

            void AddSection(int rowIndex, string title, UIElement child, bool initial)
            {
                var key = (st.AccountId, title);
                var section = new Expander
                {
                    Header = title, Content = child, Margin = new Thickness(0, 12, 0, 0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    IsExpanded = _openSections.TryGetValue(key, out var expanded) ? expanded : initial
                };
                section.SetResourceReference(ForegroundProperty, "TextPrimary");
                section.Expanded += (_, e) => { if (e.Source == section) _openSections[key] = true; };
                section.Collapsed += (_, e) => { if (e.Source == section) _openSections[key] = false; };
                Grid.SetRow(section, rowIndex);
                root.Children.Add(section);
            }
            card.Child = root;
            return card;
        }

        private UIElement BuildAutomationData(AccountState st)
        {
            var panel = new StackPanel { Margin = new Thickness(0,14,0,0) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            grid.Children.Add(BuildGroupRuns(st));
            var dogfood = st.LanLogSource ? BuildDogfoodBreakdown(st) : BuildDogfood(st);
            if (dogfood != null)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360), MinWidth = 280 });
                Grid.SetColumn(dogfood, 1);
                grid.Children.Add(dogfood);
            }
            panel.Children.Add(grid); return panel;
        }

        private void MarkTodayRunsDirty() => Interlocked.Exchange(ref _todayRunsDirty, 1);

        private void ScheduleTodayRunsRefresh(IEnumerable<Account> accounts)
        {
            if (!_refreshTick.Visible || !IsVisible || !AccountDataTab.IsSelected || _sqliteLoading) return;
            DateTime now = DateTime.UtcNow;
            TimeSpan sinceLast = now - _lastSqliteQuery;
            if (sinceLast.TotalMilliseconds < SqliteQueryMinIntervalMs) return;
            var scope = accounts.Where(account => !string.IsNullOrWhiteSpace(account.UserName))
                .Select(account => (account.Id, account.UserName, RecordAccount: LanAgentLogs.RecordAccountFor(account))).Distinct().ToArray();
            bool dirty = Interlocked.Exchange(ref _todayRunsDirty, 0) != 0;
            DateTime today = now.ToLocalTime().Date;
            bool dayChanged = _todayRunDay != today;
            // Fall back occasionally for writes that did not originate in the live log collector.
            if (!dirty && !dayChanged && scope.SequenceEqual(_todayRunScope) && sinceLast < TimeSpan.FromSeconds(30)) return;
            if (dayChanged)
            {
                _sqliteTodayRuns.Clear();
                _unavailableTodayRuns.Clear();
                _lastSignature = "";
                _todayRunDay = today;
            }
            _todayRunScope = scope;
            _lastSqliteQuery = now;
            var removed = _sqliteTodayRuns.Keys.Except(scope.Select(account => account.RecordAccount),
                StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var user in removed) _sqliteTodayRuns.Remove(user);
            _unavailableTodayRuns.RemoveWhere(user => !scope.Any(account =>
                string.Equals(user, account.RecordAccount, StringComparison.OrdinalIgnoreCase)));
            if (removed.Length > 0) _lastSignature = "";
            if (scope.Length > 0) _ = RefreshTodayRunsAsync(scope, _dataScopeGeneration, today);
        }

        private async Task RefreshTodayRunsAsync((string Id, string UserName, string RecordAccount)[] scope, int generation, DateTime today)
        {
            _sqliteLoading = true;
            try
            {
                bool changed = false;
                foreach (var (accountId, user, recordAccount) in scope)
                {
                    if (generation != _dataScopeGeneration || !IsVisible) return;
                    try
                    {
                        var runQuery = BgiLogCenter.ReadCalendarRunsAsync(recordAccount, today);
                        var tasksQuery = BgiNativeTasks.QueryDayAsync(recordAccount, today);
                        await Task.WhenAll(runQuery, tasksQuery);
                        if (generation != _dataScopeGeneration || !IsVisible || DateTime.Today != today) return;
                        if (!AccountScope.Accounts(App.Config).Any(account => account.Id == accountId
                            && string.Equals(account.UserName, user, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(LanAgentLogs.RecordAccountFor(account), recordAccount, StringComparison.OrdinalIgnoreCase))) continue;

                        if (await runQuery is not { } groupRuns)
                        {
                            changed |= _unavailableTodayRuns.Add(recordAccount);
                            continue;
                        }
                        changed |= _unavailableTodayRuns.Remove(recordAccount);
                        var current = groupRuns.ToList();
                        current.AddRange((await tasksQuery).Select(task => new SoulLink.Services.RunRecord
                        {
                            RunId = task.Id, Account = user, GroupName = task.Name,
                            StartAtMs = task.StartAtMs, EndAtMs = task.EndAtMs,
                            DurMs = task.EndAtMs - task.StartAtMs, State = "Finished", Detail = "BetterGI 内置任务"
                        }));
                        changed |= !_sqliteTodayRuns.TryGetValue(recordAccount, out var previous) || !previous.SequenceEqual(current);
                        _sqliteTodayRuns[recordAccount] = current;
                    }
                    catch (Exception ex) { App.AppendErrorLog("DataCenter.TodayRuns", ex); }
                }
                if (changed) _lastSignature = "";
            }
            finally
            {
                _sqliteLoading = false;
                if (generation != _dataScopeGeneration && _refreshTick.Visible && IsVisible && AccountDataTab.IsSelected)
                    ScheduleTodayRunsRefresh(AccountScope.Accounts(App.Config));
            }
        }

        /// <summary>t52：本地 DateTime → epoch ms（幂等合并去重用）。</summary>
        private static long ToMsLocal(DateTime dt)
            => dt == DateTime.MinValue ? 0 : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local)).ToUnixTimeMilliseconds();

        /// <summary>
        /// t52/t2：把 SQLite 的 RunRecord 映射成页面用的运行视图。
        /// ★ t2 起多带 Picks（用户要求卡片显示「拾取」），并保留 Detail 供 tooltip。
        /// </summary>
        private static GroupRunView ToGroupRunView(SoulLink.Services.RunRecord r)
        {
            var state = r.State switch
            {
                "Running" => ScriptGroupState.Running,
                "Finished" => ScriptGroupState.Finished,
                "Failed" => ScriptGroupState.Failed,
                "Cancelled" => ScriptGroupState.Cancelled,
                "Interrupted" => ScriptGroupState.Interrupted,
                _ => ScriptGroupState.Never,
            };
            return new GroupRunView
            {
                RunId = r.RunId,
                Name = r.GroupName ?? "",
                State = state,
                StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.StartAtMs).LocalDateTime,
                EndedAt = r.EndAtMs.HasValue
                    ? DateTimeOffset.FromUnixTimeMilliseconds(r.EndAtMs.Value).LocalDateTime
                    : DateTime.MinValue,
                ScriptCount = r.ScriptCount,
                Picks = r.Picks,
                Detail = r.Detail ?? "",
                RoundIndex = r.RoundIndex,
                RoundTotal = r.RoundTotal,
                RoundCount = r.RoundCount,
                RoundHost = r.RoundHost ?? "",
            };
        }

        private UIElement BuildGroupRuns(AccountState st)
        {
            var panel = new StackPanel();

            // ★ 未绑定 BGI 路径：不读任何文件，明确告诉用户"没绑定"而不是"没数据"。
            if (!st.Bound)
            {
                panel.Children.Add(new TextBlock { Text="配置组", FontSize=11, FontWeight=FontWeights.SemiBold, Foreground=UiBrush.Get("TextPrimary") });
                panel.Children.Add(new TextBlock
                {
                    Text = "未绑定 BGI 路径 · 不读取日志\n请到「设置 → BetterGI 路径」点一次「从进程取」",
                    FontSize=10.5, TextWrapping=TextWrapping.Wrap,
                    Foreground=UiBrush.Get("TextMuted"), Margin=new Thickness(0,5,0,0)
                });
                return panel;
            }

            // ★ t52：今日配置组改用 SQLite（run.db）为权威数据源，重启后历史不丢、不扫 36MB 日志。
            //   Tracker 只负责「启动后实时增量」，与 SQLite 历史做幂等合并（同名+同时刻去重）。
            // ★ t2：合并后再**按组名折叠**，同一组只出一张卡片（见 BuildGroupAggregates）。
            //
            // ★★ 2026-11-26 修复「同一次运行显示成两条（今日 2 次却列 3 行）」：
            //   两个数据源解析同一条日志锚点的毫秒值**不可能完全相等** ——
            //     · SQLite：走 RunRecordCollector.ResolveTs，毫秒来自 char 偏移换算；
            //     · Tracker：走 ScriptGroupTracker.EventTime，毫秒来自正则 capture。
            //   旧去重键用**精确毫秒**，两者差 1ms 就被判成两次不同运行 → 多出一行。
            //   改为**按秒对齐**（同组 + 同一秒 = 同一次运行）。日志锚点秒级精度已足够，
            //   而同一配置组不可能在同一秒内启动两次。
            var merged = new Dictionary<(string Name, long StartSec), GroupRunView>();
            long SecOf(DateTime dt) => dt == DateTime.MinValue ? 0 : ToMsLocal(dt) / 1000;
            var currentGroup = BgiLogCenter.OverviewGroupLog(st);
            bool RunningUnconfirmed(GroupRunView run) => run.State == ScriptGroupState.Running &&
                (currentGroup is not { } current || current.StartedAt == DateTime.MinValue
                 || !string.Equals(run.Name, current.Name, StringComparison.OrdinalIgnoreCase)
                 || SecOf(run.StartedAt) != SecOf(current.StartedAt));
            if (_sqliteTodayRuns.TryGetValue(st.RunRecordAccount, out var sqlRuns) && sqlRuns != null)
            {
                foreach (var r in sqlRuns)
                {
                    var v = ToGroupRunView(currentGroup?.ForDisplay(r) ?? r);
                    v.EndUnconfirmed = v.State == ScriptGroupState.Running && currentGroup?.MatchesActiveRecord(r) != true;
                    if (BgiLogCenter.IsBogusGroupName(v.Name)) continue;   // 误识别的英文异常消息不进卡片
                    merged.TryAdd((v.Name.ToUpperInvariant(), SecOf(v.StartedAt)), v);
                }
            }
            foreach (var tr in st.Groups)
            {
                if (BgiLogCenter.IsBogusGroupName(tr.Name)) continue;
                if (tr.StartedAt.Date != DateTime.Today && tr.EndedAt.Date != DateTime.Today) continue;
                var key = (tr.Name.ToUpperInvariant(), SecOf(tr.StartedAt));
                if (merged.TryGetValue(key, out var previous))
                {
                    if (previous.State == ScriptGroupState.Running && previous.EndUnconfirmed && tr.State != ScriptGroupState.Running)
                    {
                        previous.State = tr.State;
                        previous.EndedAt = tr.EndedAt;
                        previous.Detail = tr.Detail ?? "";
                        previous.EndUnconfirmed = false;
                    }
                }
                else
                {
                    var run = new GroupRunView
                    {
                        Name = tr.Name, State = tr.State, StartedAt = tr.StartedAt,
                        EndedAt = tr.EndedAt, ScriptCount = tr.ScriptCount, Detail = tr.Detail ?? "",
                    };
                    run.EndUnconfirmed = RunningUnconfirmed(run);
                    merged.Add(key, run);
                }
            }
            var runs = merged.Values.OrderByDescending(x => x.StartedAt).ToList();
            var groups = BuildGroupAggregates(runs);

            var runtime = BgiRuntimeStatus.ForDisplay(st);
            // ★ t2：标题按「按组名合并后的卡片数」报，括号里补今日运行总次数，
            //   这样「22 个组 / 79 次运行」一眼可见，不再是 79 张看起来一样的卡片。
            string head = "今日配置组（" + groups.Count + " 个 · " + runs.Count + " 次运行）"
                + (_unavailableTodayRuns.Contains(st.RunRecordAccount) ? " · SQLite 暂不可用"
                    : _sqliteTodayRuns.ContainsKey(st.RunRecordAccount) ? " · SQLite" : "");
            if (currentGroup is { } group)
                head += " · 当前：" + group.Name
                     + (group.StartedAt == DateTime.MinValue ? "" : "（" + group.StartedAt.ToString("HH:mm:ss") + "）");
            else if (runtime is { Running: false })
                head += " · 空闲";
            else if (!st.LanLogSource && runtime is null && st.StoppedAt != DateTime.MinValue)
                head += " · 已停止"
                     + (st.LastGroup.Length > 0 ? "（上一个：" + st.LastGroup + "）" : "")
                     + "（" + st.StoppedAt.ToString("HH:mm:ss") + "）";
            panel.Children.Add(new TextBlock { Text=head, FontSize=11, FontWeight=FontWeights.SemiBold, TextWrapping=TextWrapping.Wrap, Foreground=UiBrush.Get("TextPrimary") });
            panel.Children.Add(new TextBlock { Text="今日运行记录 · 含 BetterGI 内置任务" + (st.GroupsSource.Length>0 ? " · 实时增量 " + st.GroupsUpdatedAt.ToString("HH:mm:ss") : ""), FontSize=9.5, TextWrapping=TextWrapping.Wrap, Foreground=UiBrush.Get("TextMuted"), Margin=new Thickness(0,3,0,5) });
            if (groups.Count == 0)
            {
                string empty = _sqliteTodayRuns.ContainsKey(st.RunRecordAccount) && !_unavailableTodayRuns.Contains(st.RunRecordAccount)
                    ? "今日暂无配置组运行记录" : "今日运行记录尚未核实";
                panel.Children.Add(new TextBlock { Text = empty, FontSize = 10.5, Foreground = UiBrush.Get("TextMuted") });
                return panel;
            }
            const int columns = 3;
            var grid = new Grid();
            for (int i=0;i<columns;i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            for (int i=0;i<(groups.Count+columns-1)/columns;i++) grid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            var redraw = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);
            for (int i=0;i<groups.Count;i++)
            {
                var item = BuildGroupCard(groups[i], st.AccountId, i % 2 != 0, redraw);
                Grid.SetRow(item,i/columns); Grid.SetColumn(item,i%columns); grid.Children.Add(item);
            }
            panel.Children.Add(grid); return panel;
        }

        /// <summary>
        /// 把「今日运行列表」按组名折叠：同名只留一张卡片，Runs 按时间倒序（[0] = 最后一次）。
        /// ★ t2 用户诉求：「配置组卡片太多了，能不能合并或者展示最后状态？」
        ///   实测 22 个组 79 次运行（其中一个组跑 44 次），合并后 79 张 → 22 张。
        /// </summary>
        private static List<GroupAggregate> BuildGroupAggregates(List<GroupRunView> runsDesc)
        {
            var map = new Dictionary<string, GroupAggregate>(StringComparer.OrdinalIgnoreCase);
            var order = new List<GroupAggregate>();
            foreach (var run in runsDesc)
            {
                if (string.IsNullOrWhiteSpace(run.Name)) continue;
                if (!map.TryGetValue(run.Name, out var agg))
                {
                    agg = new GroupAggregate { Name = run.Name };
                    map[run.Name] = agg;
                    order.Add(agg);
                }
                agg.Runs.Add(run);
            }
            // 卡片顺序：按「最后一次运行时间」倒序（最活跃/最新的组在最上面）
            order.Sort((a,b) => b.Last.StartedAt.CompareTo(a.Last.StartedAt));
            return order;
        }

        /// <summary>
        /// 过滤被当成配置组名的框架异常消息（**展示层兜底**）。
        /// ★ 采集层 RunRecordCollector.ValidGroup 已经拦了，这里再拦一次是因为
        ///   run.db 里**历史已有**这些行（采集不回头删库）；用户看到的界面不能有它们。
        /// </summary>
        /// <summary>
        /// 单张「按组名合并」的配置组卡片：
        ///   组名 + 今日 N 次 · 最后一次 <状态> / 起止时刻 / 时长 / 脚本数 / 拾取
        ///   + 点击展开该组今日全部运行（可选项，用户要求「展开看历史」）。
        /// </summary>

        /// <summary>
        /// t60：构建「分组卡片的内容」（组名 + 摘要 + 可选的历史列表）。
        /// ★ 单独提出来是为了**只重建这一张卡片**，而不是整页 Rebuild ——
        ///   旧实现点展开时整页 Children.Clear()，把米游社的 ComboBox 也销毁了，
        ///   导致下拉框选不中、视觉上「展开又收回」。
        /// </summary>
        /// <summary>
        /// ★ 2026-11-26 用户要求：「有轮次要记录轮次，没轮次只记录配置组启动次数」。
        ///   · 有轮次（锄地多世界，日志有 `[第 N/M 轮 房主]`）→「今日 N 轮」
        ///   · 无轮次（好感/CD采集/钓鱼等）→「今日 N 次」（配置组启动次数）
        ///   判定用 RoundTotal/RoundCount（都来自日志真实锚点），绝不用组名猜。
        /// </summary>
        private static string BuildCountText(GroupAggregate agg)
        {
            int withRounds = agg.Runs.Count(r => r.HasRounds);
            if (withRounds > 0)
            {
                int rounds = agg.Runs.Sum(r => r.RoundCount > 0 ? r.RoundCount : r.RoundTotal);
                if (rounds <= 0) rounds = agg.Runs.Max(r => r.RoundTotal);
                return "今日 " + agg.Runs.Count + " 次启动" + (rounds > 0 ? " · " + rounds + " 轮" : "");
            }
            return "今日 " + agg.Runs.Count + " 次";
        }

        private List<UIElement> BuildGroupCardChildren(GroupAggregate agg, string accountId, bool expanded)
        {
            var last = agg.Last;
            string state = StateText(last);
            string times = TimeText(last);
            // ★ 2026-11-26 用户要求：「有轮次要记录轮次，没轮次只记录配置组启动次数」。
            //   锄地类有 `[第 N/M 轮]` 锚点 → 报「今日 N 轮」；
            //   好感/CD采集等无轮次概念 → 报「今日 N 次」（=配置组启动次数）。
            string countText = BuildCountText(agg);
            string meta = countText + " · 最后一次 " + state
                + (times.Length > 0 ? " · " + times : "")
                + (last.ScriptCount > 0 ? " · " + last.ScriptCount + " 脚本" : "")
                + (last.Duration.HasValue ? " · " + FmtDur(last.Duration.Value) : "")
                + (last.Picks > 0 ? " · 拾取 " + last.Picks : "");

            var list = new List<UIElement>();
            list.Add(new TextBlock
            {
                Text = (agg.Runs.Count > 1 ? (expanded ? "▾ " : "▸ ") : "") + agg.Name,
                FontSize = 11, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, Foreground = UiBrush.Get("TextPrimary")
            });
            list.Add(new TextBlock
            {
                Text = meta, FontSize = 9.5, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0), Foreground = UiBrush.Get("TextSecondary")
            });
            if (expanded)
                list.Add(BuildGroupHistory(agg, accountId));
            else if (agg.Runs.Count == 1 && last.RunId.Length > 0)
                list.Add(BuildRunAnalysisButton(accountId, "查看路线与日志", last));
            return list;
        }

        private Border BuildGroupCard(GroupAggregate agg, string accountId, bool alternate, Dictionary<string, Action> redraw)
        {
            var last = agg.Last;
            Brush accent = GroupAccent(last);

            var stack = new StackPanel();
            void Render()
            {
                bool expanded = agg.Runs.Count > 1 && _expandedGroupByAccount.TryGetValue(accountId, out var selected)
                    && string.Equals(selected, agg.Name, StringComparison.OrdinalIgnoreCase);
                stack.Children.Clear();
                foreach (UIElement child in BuildGroupCardChildren(agg, accountId, expanded)) stack.Children.Add(child);
            }
            Render();
            var card = new Border
            {
                Padding = new Thickness(8,5,8,5), Margin = new Thickness(0,3,7,3),
                BorderBrush = accent, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                ToolTip = last.Detail.Length > 0 ? last.Detail : (agg.Runs.Count > 1 ? "点击展开今日全部运行" : null),
                Child = stack
            };
            card.SetResourceReference(Border.BackgroundProperty, alternate ? "DesktopRow" : "PanelBackground");
            if (agg.Runs.Count > 1)
            {
                redraw[agg.Name] = Render;
                card.Cursor = System.Windows.Input.Cursors.Hand;
                card.Focusable = true;
                void Toggle()
                {
                    _expandedGroupByAccount.TryGetValue(accountId, out var previous);
                    if (string.Equals(previous, agg.Name, StringComparison.OrdinalIgnoreCase))
                        _expandedGroupByAccount.Remove(accountId);
                    else
                        _expandedGroupByAccount[accountId] = agg.Name;
                    if (previous != null && !string.Equals(previous, agg.Name, StringComparison.OrdinalIgnoreCase)
                        && redraw.TryGetValue(previous, out var restorePeer)) restorePeer();
                    Render();
                }
                card.MouseLeftButtonUp += (_, e) => { e.Handled = true; Toggle(); };
                card.KeyDown += (_, e) =>
                {
                    if (e.OriginalSource != card || e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)) return;
                    e.Handled = true;
                    Toggle();
                };
            }

            if (last.State == ScriptGroupState.Running && !last.EndUnconfirmed)
                card.SetResourceReference(Border.BorderBrushProperty, "DesktopAccent");
            return card;
        }

        private Button BuildRunAnalysisButton(string accountId, string label, GroupRunView? run = null)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
            button.SetResourceReference(FrameworkElement.StyleProperty, "DesktopLink");
            button.Click += (_, e) =>
            {
                e.Handled = true;
                ShowRunAnalysis(accountId, run);
            };
            return button;
        }

        /// <summary>展开后的历史列表：该组今日每一次运行一行（新的在上）。</summary>
        private UIElement BuildGroupHistory(GroupAggregate agg, string accountId)
        {
            var list = new StackPanel { Margin = new Thickness(0,5,0,0) };
            list.Children.Add(new TextBlock
            {
                Text = "今日全部运行（" + agg.Runs.Count + " 次）",
                FontSize = 9.5, Foreground = UiBrush.Get("TextMuted"), Margin = new Thickness(0,0,0,2)
            });
            int shown = Math.Min(agg.Runs.Count, 40);          // 兜底：单组最多列 40 行
            for (int i = 0; i < shown; i++)
            {
                var r = agg.Runs[i];
                // 每行带上该次运行的轮次（锄地类才有）；无轮次的组不显示。
                string roundText = "";
                if (r.HasRounds)
                {
                    int rc = r.RoundCount > 0 ? r.RoundCount : r.RoundTotal;
                    roundText = " · " + rc + " 轮";
                    if (r.RoundHost.Length > 0) roundText += "（房主 " + r.RoundHost + "）";
                }
                string line = TimeText(r) + " · " + StateText(r)
                    + roundText
                    + (r.Duration.HasValue ? " · " + FmtDur(r.Duration.Value) : "")
                    + (r.Picks > 0 ? " · 拾取 " + r.Picks : "");
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (r.RunId.Length > 0)
                {
                    var details = BuildRunAnalysisButton(accountId, "明细", r);
                    DockPanel.SetDock(details, Dock.Right);
                    row.Children.Add(details);
                }
                row.Children.Add(new TextBlock
                {
                    Text = line, FontSize = 9.5, TextWrapping = TextWrapping.Wrap,
                    Foreground = GroupAccent(r)
                });
                var background = new Border { Child = row, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 3, 5, 0) };
                background.SetResourceReference(Border.BackgroundProperty, i % 2 == 0 ? "FieldBackground" : "PanelBackground");
                list.Children.Add(background);
            }
            if (agg.Runs.Count > shown)
                list.Children.Add(new TextBlock
                {
                    Text = "… 另有 " + (agg.Runs.Count - shown) + " 次未列出",
                    FontSize = 9.5, Foreground = UiBrush.Get("TextMuted")
                });
            return list;
        }

        private static string StateText(GroupRunView run) => run.EndUnconfirmed ? "结束未确认" : run.State switch
        {
            ScriptGroupState.Running => "执行中",
            ScriptGroupState.Finished => "已完成",
            ScriptGroupState.Failed => "失败",
            ScriptGroupState.Cancelled => "已取消",
            ScriptGroupState.Interrupted => "已中断",
            _ => "未运行",
        };

        private static string TimeText(GroupRunView run)
        {
            string start = run.StartedAt == DateTime.MinValue ? "" : run.StartedAt.ToString("HH:mm:ss");
            string end = run.EndedAt == DateTime.MinValue ? "" : run.EndedAt.ToString("HH:mm:ss");
            if (start.Length == 0) return end;
            return end.Length > 0 ? start + " → " + end : start;
        }

        private static string FmtDur(TimeSpan d)
            => d.TotalHours >= 1 ? ((int)d.TotalHours) + ":" + d.ToString(@"mm\:ss") : d.ToString(@"mm\:ss");

        private static Brush GroupAccent(GroupRunView run)
        {
            if (run.EndUnconfirmed) return UiBrush.Get("TextSecondary");
            return run.State switch
            {
                ScriptGroupState.Running => UiBrush.Get("DesktopAccent"),
                ScriptGroupState.Finished => UiBrush.Get("MintBrush"),
                ScriptGroupState.Failed => UiBrush.Get("RoseBrush"),
                ScriptGroupState.Cancelled or ScriptGroupState.Interrupted => UiBrush.Get("AmberBrush"),
                _ => UiBrush.Get("TextSecondary")
            };
        }

        /// <summary>
        /// ★ 2026-11-26 修复「读取时刻」误导：
        ///   用户看到「读取：14:08:52」在跳，以为数据在更新，实际 records 文件已 9.6 小时没动。
        ///   「读取时刻」只说明程序去读了，「文件写入时刻」才是数据真正的年龄。
        ///   两者同时显示，用户一眼就能判断是「程序卡住」还是「源文件没变」。
        /// </summary>
        private static string DescribeDogfoodFreshness(AccountState st)
        {
            string readText = st.DogfoodReadAt == DateTime.MinValue ? "—" : st.DogfoodReadAt.ToString("HH:mm:ss");
            if (st.DogfoodFileWriteAt == DateTime.MinValue)
                return "读取：" + readText + " · 源文件不存在";

            var age = DateTime.Now - st.DogfoodFileWriteAt;
            string ageText = age.TotalMinutes < 1 ? "刚刚"
                : age.TotalHours < 1 ? (int)age.TotalMinutes + " 分钟前"
                : age.TotalDays < 1 ? (int)age.TotalHours + " 小时前"
                : (int)age.TotalDays + " 天前";

            // 超过 1 小时没更新 → 明确提示「源文件未更新」，避免用户以为卡死
            string warn = age.TotalHours >= 1 ? "（源文件未更新）" : "";
            return "数据更新于 " + st.DogfoodFileWriteAt.ToString("HH:mm:ss")
                 + "（" + ageText + "）" + warn
                 + " · 读取：" + readText;
        }

        private UIElement BuildDogfood(AccountState st)
        {
            var panel = new StackPanel { Margin=new Thickness(20,0,0,0) };
            // ★ 狗粮保持 04:00 业务日（它读的是独立 records 文件，不随日志滚动）；
            //   原来这里还取了一份 00:00 视图做对照，现在日志侧统一 00:00、
            //   狗粮侧统一 04:00，双视图已无意义，去掉后少一份缓存。
            var rec = DogfoodRecordReader.ForDay(
                st.DogfoodRecords.FirstOrDefault(r => DogfoodRecordReader.ForDay(r, DateTime.Now, 4).IsValid)
                    ?? st.DogfoodRecords.FirstOrDefault() ?? new DogfoodRecord(),
                DateTime.Now, 4);
            panel.Children.Add(new TextBlock { Text="狗粮记录 · 日界 04:00", FontSize=11, FontWeight=FontWeights.SemiBold, Foreground=UiBrush.Get("TextPrimary") });
            string route = rec.Route switch { DogfoodEndingRoute.EndingA=>"A：走联机",DogfoodEndingRoute.EndingB=>"B：自己跑",_=>"无有效记录" };
            string dayKey = rec.BusinessDay == DateTime.MinValue ? "—" : rec.BusinessDay.ToString("yyyy-MM-dd");
            panel.Children.Add(new TextBlock
            {
                Text = "业务日 " + dayKey + "：" + (rec.IsValid ? "有效" : "不可用") + " · " + route
                     + "\n日期：" + (rec.Date.Length == 0 ? "—" : rec.Date)
                     + "\n经验：" + rec.Exp.ToString("N0") + " · 摩拉：" + rec.Mora.ToString("N0")
                     + "\n" + (rec.Reason.Length == 0 ? "记录读取正常" : rec.Reason)
                     + "\n" + DescribeDogfoodFreshness(st)
                     + "\n" + st.DogfoodRecordPath,
                FontSize = 10.5, TextWrapping = TextWrapping.Wrap,
                Foreground = UiBrush.Get("TextSecondary"), Margin = new Thickness(0, 5, 0, 0)
            });

            // ── 今日各组收益分解（2026-11-26 用户要求：两个数据分别显示 + 汇总，共三行）──
            //   数据来自 run.db 的 dogfood_exp/dogfood_mora（采集层按日志格式解析）。
            //   ★ 不写死组名：哪个组产出了收益就列哪个组（用户：别人组名可能不一样）。
            var breakdown = BuildDogfoodBreakdown(st);
            if (breakdown != null) panel.Children.Add(breakdown);

            return panel;
        }

        /// <summary>
        /// ★ 2026-11-26 用户要求：把各组的狗粮收益「分别显示 + 汇总」，一共三行。
        ///   数据来自 run.db（采集层按日志格式 `分解可获得经验` / `收益：…摩拉 N` 解析，
        ///   取每组最后一次 = 本轮真实收益，第一次是清空背包不算）。
        ///   ★ 组名完全来自数据，不写死 —— 用户换了组名照样能显示。
        /// </summary>
        private UIElement? BuildDogfoodBreakdown(AccountState st)
        {
            try
            {
                if (!_sqliteTodayRuns.TryGetValue(st.RunRecordAccount, out var runs) || runs == null || runs.Count == 0)
                    return null;

                // 只取有狗粮收益的 run，按组聚合（同组多次 → 累加，因为每次都是独立的一轮收益）
                var byGroup = new Dictionary<string, (long Exp, long Mora)>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in runs)
                {
                    if (r.DogfoodExp <= 0 && r.DogfoodMora <= 0) continue;
                    string g = string.IsNullOrWhiteSpace(r.GroupName) ? "（未标注组）" : r.GroupName;
                    byGroup.TryGetValue(g, out var cur);
                    byGroup[g] = (cur.Exp + r.DogfoodExp, cur.Mora + r.DogfoodMora);
                }
                if (byGroup.Count == 0) return null;

                var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                int row = 0;
                void AddRow(string label, long exp, long mora, bool bold)
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var brush = bold ? UiBrush.Get("TextPrimary") : UiBrush.Get("TextSecondary");
                    var w = bold ? FontWeights.SemiBold : FontWeights.Normal;
                    var cells = new[]
                    {
                        label,
                        exp > 0 ? exp.ToString("N0") : "—",
                        mora > 0 ? mora.ToString("N0") : "—",
                    };
                    for (int c = 0; c < cells.Length; c++)
                    {
                        var tb = new TextBlock
                        {
                            Text = cells[c], FontSize = 10.5, Foreground = brush, FontWeight = w,
                            Margin = new Thickness(0, 2, 8, 2),
                        };
                        Grid.SetRow(tb, row); Grid.SetColumn(tb, c);
                        grid.Children.Add(tb);
                    }
                    row++;
                }

                // 表头
                AddRow("组（经验 / 摩拉）", 0, 0, false);
                // 各组一行
                long totalExp = 0, totalMora = 0;
                foreach (var kv in byGroup.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    AddRow(kv.Key, kv.Value.Exp, kv.Value.Mora, false);
                    totalExp += kv.Value.Exp;
                    totalMora += kv.Value.Mora;
                }
                // 合计行
                AddRow("合计", totalExp, totalMora, true);

                return grid;
            }
            catch { return null; }
        }

        private UIElement BuildHotkeyTable(BgiAccountData data)
        {
            var panel = new StackPanel { Margin = new Thickness(0,8,0,0) };
            var entries = data.DisplayHotkeys.Where(x => x.Name.Length > 0 && x.Key.Length > 0).OrderBy(x => x.Name,StringComparer.OrdinalIgnoreCase).ToList();
            if (entries.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text="没有已设置的快捷键", FontSize=10.5, Foreground=UiBrush.Get("TextMuted") });
                return panel;
            }
            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(150) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            for (int i=0;i<entries.Count;i++)
            {
                table.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                var name = new TextBlock { Text=entries[i].Name, FontSize=10.5, Foreground=UiBrush.Get("TextSecondary"), Margin=new Thickness(0,3,8,3) };
                var key = new TextBlock { Text=entries[i].Key, FontSize=11, FontWeight=FontWeights.SemiBold, Foreground=UiBrush.Get("TextPrimary"), Margin=new Thickness(0,3,0,3) };
                Grid.SetRow(name,i); Grid.SetRow(key,i); Grid.SetColumn(key,1);
                table.Children.Add(name); table.Children.Add(key);
            }
            panel.Children.Add(table); return panel;
        }

        private static string HotkeyName(string key) => key switch
        {
            "cancelTaskHotkey" => "停止当前脚本",
            "bgiEnabledHotkey" => "启动或暂停 BGI",
            "autoPickEnabledHotkey" => "自动拾取",
            "autoSkipEnabledHotkey" => "自动跳过剧情",
            "autoSkipHangoutEnabledHotkey" => "自动跳过邀约",
            "autoWoodHotkey" => "自动伐木",
            "enhanceArtifactHotkey" => "强化圣遗物",
            "quickBuyHotkey" => "快捷购买",
            "oneKeyClaimRewardHotkey" => "一键领取奖励",
            "quickSereniteaPotHotkey" => "快捷尘歌壶",
            "quickTeleportEnabledHotkey" => "快捷传送",
            "quickTeleportTickHotkey" => "连续传送",
            "skillCdEnabledHotkey" => "技能冷却提示",
            "takeScreenshotHotkey" => "截图",
            "recognitionTemplateEditorHotkey" => "识别模板编辑器",
            "turnAroundHotkey" => "原地转圈",
            "clickGenshinConfirmButtonHotkey" => "点击确认按钮",
            "clickGenshinCancelButtonHotkey" => "点击取消按钮",
            "oneKeyFightHotkey" => "一键战斗",
            "mapPosRecordHotkey" => "记录地图位置",
            "autoMusicGameHotkey" => "自动音游",
            "autoFishingGameHotkey" => "自动钓鱼",
            "autoCookGameHotkey" => "自动烹饪",
            _ => "其它功能"
        };

        private static int CountLines(string? s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            foreach (var c in s) if (c == '\n') n++;
            return n + 1;
        }

        /// <summary>把字节数格式化成易读形式。</summary>
        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("0.00") + " MB";
        }


        /// <summary>
        /// ★ t70：从 Grid 里取出「指定行、第 1 列」的 TextBlock（即 AddRow 建的值控件）。
        /// AddRow 没有返回值，而改它的签名会影响十几处调用点；
        /// 用这个查找代替，改动面最小。
        /// </summary>
        private static TextBlock? FindCell(Grid grid, int rowIdx)
        {
            try
            {
                foreach (UIElement child in grid.Children)
                {
                    if (child is TextBlock tb
                        && Grid.GetRow(tb) == rowIdx
                        && Grid.GetColumn(tb) == 1)
                        return tb;
                }
            }
            catch { }
            return null;
        }

        private void AddRow(Grid grid, int rowIdx, string label, string value, bool mono = false)
        {
            var lab = new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                Margin = new Thickness(0, 2, 0, 2),
                VerticalAlignment = VerticalAlignment.Top,
                Foreground = UiBrush.Get("TextSecondary")
            };
            Grid.SetRow(lab, rowIdx);
            Grid.SetColumn(lab, 0);
            grid.Children.Add(lab);

            var val = new TextBlock
            {
                Text = value,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 2),
                VerticalAlignment = VerticalAlignment.Top,
                TextWrapping = TextWrapping.Wrap,
                Foreground = UiBrush.Get("TextPrimary")
            };
            if (mono) val.FontFamily = (FontFamily)FindResource("MonoFont");
            Grid.SetRow(val, rowIdx);
            Grid.SetColumn(val, 1);
            grid.Children.Add(val);
        }
    }
}
