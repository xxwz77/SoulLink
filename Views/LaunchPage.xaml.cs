using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Models;

// 只引入需要的图形类型，避免 Path 与 System.IO.Path 冲突
using Ellipse = System.Windows.Shapes.Ellipse;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class LaunchPage : UserControl
    {
        public event Action<bool, string>? StatusChanged;

        private readonly ObservableCollection<ActionVm> _actions = new ObservableCollection<ActionVm>();
        private readonly ObservableCollection<SessionVm> _sessions = new ObservableCollection<SessionVm>();
        private string? _managedActionAccountId;
        private bool _findManagedActionSession;
        private SessionVm? _selectedSession;
        private bool _busy;

        private readonly DesktopPageRefresh _display = new("LaunchPage");
        private int _sessionTicks;
        private bool _refreshingSessions;

        public LaunchPage()
        {
            InitializeComponent();
            Loaded += (_, __) => LayoutFlowDetail();
            SizeChanged += (_, __) => LayoutFlowDetail();
            ActionList.ItemsSource = _actions;
            SessionChoices.ItemsSource = _sessions;

            Unloaded += (_, _) => SetDisplay(DesktopDisplay.Hidden);
        }

        internal void SetDisplay(DesktopDisplay display)
        {
            if (!_display.Update(display, RefreshDisplayTick)) return;
            _sessionTicks = 0;
            RefreshAutomationList();
            RefreshSessions();
        }

        private void RefreshDisplayTick()
        {
            if (!IsVisible) return;
            RefreshAutomationList();
            if (_display.Focused && ++_sessionTicks < 3) return;
            _sessionTicks = 0;
            RefreshSessions();
        }

        internal void SetTrustEntriesActive(bool active)
        {
            QuickActionsTrustEntries.SetActive(active);
            AutomationTrustEntries.SetActive(active);
        }

        public void Activate(string? actionAccountId = null)
        {
            if (actionAccountId != null)
            {
                _allSessions = false;
                ActionMode.IsChecked = true;
            }
            if (_managedActionAccountId != actionAccountId) RunHint.Visibility = Visibility.Collapsed;
            _managedActionAccountId = actionAccountId;
            _findManagedActionSession = actionAccountId != null && !SelectManagedActionSession();
            if (_findManagedActionSession) SelectSession(null, keepManagedAccount: true);
            ReloadActions();
            if (!_display.Visible) return;
            RefreshSessions();
            RefreshAutomationList();
        }

        // ══════════ 数据加载 ══════════

        private Account? FindActionAccount()
        {
            var accounts = AccountScope.Accounts();
            if (_managedActionAccountId == QuickActionPlan.PrimaryId) return ActionEditorWindow.PrimaryAccount;
            if (_managedActionAccountId is { } id) return accounts.FirstOrDefault(account => account.Id == id);
            if (_selectedSession is not SessionVm session) return null;

            string user = SessionService.BareName(session.Session.UserName);
            if (string.IsNullOrWhiteSpace(user)) return null;
            if (session.Session.IsConsoleSession && AccountScope.IsPrimaryUser(user))
                return QuickActionPlan.ConfiguredPrimaryAccount(App.Config) ?? ActionEditorWindow.PrimaryAccount;
            var matches = accounts.Where(account => !string.IsNullOrWhiteSpace(account.Id) &&
                string.Equals(SessionService.BareName(account.UserName), user, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private bool CanManageAction(ActionItem action)
            => FindActionAccount() is { } account &&
                ActionEditorWindow.TargetsOwner(action, account, App.Config) && App.Config.Actions.Contains(action);

        private bool SelectManagedActionSession()
        {
            if (FindActionAccount() is not { } account) return false;
            var session = _sessions.FirstOrDefault(vm => string.Equals(SessionService.BareName(vm.Session.UserName),
                SessionService.BareName(account.UserName), StringComparison.OrdinalIgnoreCase));
            if (session == null) return false;
            SelectSession(session, keepManagedAccount: true);
            return true;
        }

        public void ReloadActions()
        {
            var config = App.Config;
            var account = FindActionAccount();
            string? keepId = (ActionList.SelectedItem as ActionVm)?.Model.Id;
            _actions.Clear();
            if (account != null)
                foreach (var action in config.Actions.Where(action =>
                    action != null && ActionEditorWindow.TargetsOwner(action, account, config)))
                    _actions.Add(new ActionVm(action));

            ActionHeading.Text = account == null ? "快捷动作" : $"快捷动作 · {account.Caption}";
            ActionHeading.ToolTip = account?.Caption;
            BtnNewAction.IsEnabled = account != null;
            EmptyActionTitle.Text = account != null ? "当前账号暂无快捷动作"
                : _selectedSession == null && _managedActionAccountId == null ? "请选择一个账号" : "当前账号未配置";
            EmptyActionHelp.Visibility = BtnNewAction.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            EmptyHintHost.Visibility = _actions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var sel = _actions.FirstOrDefault(v => v.Model.Id == keepId) ?? _actions.FirstOrDefault();
            if (sel != null) ActionList.SelectedItem = sel;
            else UpdateCommandPreview(null);
        }

        /// <param name="force">
        /// true = 用户主动点击刷新，**强制重新查询系统**（起 query.exe + qwinsta）。
        /// false = 定时刷新，优先复用 AccountStateCenter 的快照，省资源。
        ///
        /// ★ 为什么要区分：
        ///   定时刷新每几秒一次，走快照足够（快照本身就是后台查来的）。
        ///   而用户点"刷新"就是想立刻看到最新状态 —— 如果还拿旧快照，
        ///   按钮看起来"点了没反应"（实测快照 5 秒内就直接复用，完全不查系统）。
        /// </param>
        public void RefreshSessions(bool force = false)
        {
            // ★ 防重入：定时器 3 秒触发一次，而一次查询要 ~30ms；
            //   若上次还没回来就再发，会堆积请求并让列表反复重建（闪烁）。
            if (!_display.Visible || _refreshingSessions) return;
            int generation = _display.Generation;
            _refreshingSessions = true;

            var spin = ThemeManager.AnimationsDisabled
                ? null : FindResource("SpinRefresh") as System.Windows.Media.Animation.Storyboard;
            try { spin?.Begin(RefreshGlyph); } catch { }

            _ = Task.Run(async () =>
            {
                try
                {
                    // ★ 优先读账号状态中心快照：它每秒统一刷新一次，
                    //   本页原来每 3 秒自己 query user + 枚举 BGI 进程，
                    //   与其他页面重复。快照太旧时才自己查。
                    List<SessionInfo> all;
                    if (force)
                    {
                        // 用户主动点击：真查一次系统，并让状态中心也走一轮快档，
                        // 这样其他页面（数据中心/会话页）同时拿到最新数据。
                        try { await AccountStateCenter.ForceRefreshAsync(App.Config).ConfigureAwait(false); }
                        catch { }
                        all = AccountStateCenter.Sessions;
                        if (all == null || all.Count == 0)
                            all = await SessionService.QueryAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        var snap = AccountStateCenter.Sessions;
                        bool fresh = snap.Count > 0
                            && (DateTime.Now - AccountStateCenter.LastRefresh).TotalSeconds < 5;
                        if (fresh) all = snap;
                        else all = await SessionService.QueryAsync().ConfigureAwait(false);
                    }

                    // 保留主会话和已配置的账号，供流程、快捷动作共用。
                    var users = SessionService.FilterUsers(all);
                    var accounts = App.Config?.Accounts;
                    if (accounts != null && accounts.Count > 0)
                    {
                        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var a in accounts)
                        {
                            if (a == null) continue;
                            managed.Add(SessionService.BareName(a.UserName));
                        }

                        users = users.Where(s =>
                        {
                            if (s.IsConsoleSession) return true;
                            return managed.Contains(SessionService.BareName(s.UserName));
                        }).ToList();
                    }

                    await Dispatcher.InvokeAsync(() => ApplySessions(users, generation));
                }
                catch { }
                finally
                {
                    if (!Dispatcher.HasShutdownStarted)
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            _refreshingSessions = false;
                            if (_display.Visible && generation != _display.Generation) RefreshSessions();
                        });
                }
            });
        }

        /// <summary>
        /// 增量更新会话列表：只增删有变化的项，不整体 Clear。
        /// ★ 原来每次 RefreshSessions 都先 _sessions.Clear() 再全量重建，
        ///   定时刷新时会造成明显闪烁，而且选中项会丢失。
        /// </summary>
        private void ApplySessions(List<SessionInfo> users, int generation)
        {
            if (generation != _display.Generation || !_display.Visible) return;
            try
            {
                // 移除已消失的会话（按 会话ID + 用户名 判定）
                for (int i = _sessions.Count - 1; i >= 0; i--)
                {
                    var cur = _sessions[i].Session;
                    bool still = false;
                    foreach (var u in users)
                        if (u.Id == cur.Id && string.Equals(u.UserName, cur.UserName, StringComparison.OrdinalIgnoreCase))
                        { still = true; break; }
                    if (!still) _sessions.RemoveAt(i);
                }

                // 新增或就地更新
                foreach (var u in users)
                {
                    SessionVm? exist = null;
                    foreach (var vm in _sessions)
                        if (vm.Session.Id == u.Id &&
                            string.Equals(vm.Session.UserName, u.UserName, StringComparison.OrdinalIgnoreCase))
                        { exist = vm; break; }

                    // 备注名 + 真实大小写：都从账号配置里取
                    string remark = "";
                    string realName = "";
                    foreach (var acc in App.Config.Accounts)
                        if (string.Equals(acc.UserName, u.UserName, StringComparison.OrdinalIgnoreCase))
                        {
                            remark = acc.DisplayName ?? "";
                            realName = acc.UserName ?? "";   // 配置里的大小写为准
                            break;
                        }

                    if (exist == null)
                    {
                        var newVm = new SessionVm(u);
                        newVm.SetRealName(realName);
                        newVm.SetRemark(remark);
                        _sessions.Add(newVm);
                    }
                    else
                    {
                        exist.SetRealName(realName);
                        exist.SetRemark(remark);
                        exist.Session = u;      // 就地替换，触发绑定刷新
                    }
                }

                if (_selectedSession != null && !_sessions.Contains(_selectedSession))
                {
                    _findManagedActionSession = _managedActionAccountId != null;
                    SelectSession(null, keepManagedAccount: true);
                }
                if (_findManagedActionSession)
                    _findManagedActionSession = !SelectManagedActionSession();
                if (_selectedSession == null && _managedActionAccountId == null && _sessions.Count > 0)
                    SelectSession(_sessions.FirstOrDefault(vm => vm.Session.IsConsoleSession) ?? _sessions[0]);
                RefreshAutomationList();
            }
            catch (Exception ex) { App.AppendErrorLog("LaunchPage.ApplySessions", ex); }
        }

        // ══════════ 选择 / 预览 ══════════

        private void ActionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateCommandPreview(ActionList.SelectedItem as ActionVm);
        }

        /// <summary>
        /// 选中动作时记忆它（下次启动恢复），并刷新上次执行结果提示。
        /// ★ 底部"执行/命令预览"区已移除：执行、编辑、删除都在卡片上直接点，
        ///   不需要先选中再点下面的按钮。
        /// </summary>
        private void UpdateCommandPreview(ActionVm? vm)
        {
            if (vm == null) return;

            var state = ConfigStore.LoadState();
            state.SelectedActionId = vm.Model.Id;
            ConfigStore.SaveState(state);
        }

        private void SelectSession(SessionVm? session, bool keepManagedAccount = false)
        {
            bool changed = _selectedSession != session;
            _selectedSession = session;
            if (!keepManagedAccount)
            {
                _managedActionAccountId = null;
                _findManagedActionSession = false;
            }
            SyncSessionButtons();
            if (changed)
            {
                RunHint.Visibility = Visibility.Collapsed;
                ReloadActions();
            }
            RefreshAutomationList();
        }

        public MainWindow? MainWindowRef { get; set; }

        // ══════════ 执行 ══════════

        private async void RunAction_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is ActionVm vm && CanManageAction(vm.Model))
            {
                ActionList.SelectedItem = vm;
                await RunAsync(vm.Model, showRunHint: true);
            }
        }

        internal Task<(bool Ok, string Message)> RunOverviewActionAsync(ActionItem action)
            => RunAsync(action, showRunHint: false);

        internal void CreateOverviewAction(Account account)
            => ShowEditor(Window.GetWindow(this), null, account, RefreshActionLists);

        internal void EditOverviewFlow(AutomationFlow flow, Account account) => OpenFlowEditor(flow, account);

        private async Task<(bool Ok, string Message)> RunAsync(ActionItem action, bool showRunHint)
        {
            if (_busy) return (false, "已有动作正在执行");
            _busy = true;
            // 执行结果统一走日志总线 + 顶部状态提示（底部操作区已移除）
            if (showRunHint) SetRunHint("执行中…「" + action.Name + "」", ok: null);

            try
            {
                LogBus.Write(LogLevel.Run, "执行「" + action.Name + "」");
                var result = await Task.Run(() => ActionService.ExecuteQuickActionAsync(action, App.Config, bringToForeground: true));
                LogBus.Write(result.Ok ? LogLevel.Ok : LogLevel.Error, result.Message,
                    result.Command + Environment.NewLine + "耗时 " + result.ElapsedMs + " ms");

                if (showRunHint && CanManageAction(action))
                    SetRunHint((result.Ok ? "✓ " : "✕ ") + action.Name + " · " + result.Message, result.Ok);

                if (QuickActionPlan.IsBatch(action) || result.Ok && action.Kind != ActionKind.Launch)
                    RefreshSessions();
                return (result.Ok, result.Message);
            }
            catch (Exception ex)
            {
                LogBus.Error("执行失败：" + ex.Message);
                if (showRunHint && CanManageAction(action)) SetRunHint("✕ " + ex.Message, false);
                return (false, ex.Message);
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>
        /// 在执行按钮旁边给一句即时反馈。
        /// ok = null 表示"进行中"（灰色），true/false 表示成功/失败（绿/红）。
        /// </summary>
        private void SetRunHint(string text, bool? ok)
        {
            try
            {
                RunHint.Text = text;
                RunHint.Foreground = UiBrush.Get(ok == null ? "TextMuted" : ok.Value ? "MintBrush" : "RoseBrush");
                RunHint.Visibility = Visibility.Visible;

                // 成功提示 6 秒后自动淡出，避免一直占位
                if (ok != null)
                {
                    var t = new System.Windows.Threading.DispatcherTimer
                    { Interval = TimeSpan.FromSeconds(6) };
                    t.Tick += (_, __) =>
                    {
                        t.Stop();
                        try { RunHint.Visibility = Visibility.Collapsed; } catch { }
                    };
                    t.Start();
                }
            }
            catch { }
        }

        // ══════════ 编辑动作 ══════════

        private void NewAction_Click(object sender, RoutedEventArgs e) => ShowManagedActionEditor(null);

        private void EditAction_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is ActionVm vm) ShowManagedActionEditor(vm.Model);
        }

        private void QuickActionCard_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ListBoxItem { ContextMenu: null } card) return;
            var menu = new ContextMenu();
            menu.Opened += QuickActionMenu_Opened;
            card.ContextMenu = menu;
        }

        private void QuickActionMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu { PlacementTarget: ListBoxItem { Content: ActionVm vm } placement } menu) return;
            var resolveOwner = CaptureActionScope(vm.Model);
            WorkbenchCopyMenu.PopulateAction(menu, placement, vm.Model, () => RefreshActionLists(),
                () => resolveOwner(App.Config) != null,
                () => EditQuickAction(Window.GetWindow(this), vm.Model, resolveOwner, RefreshActionLists),
                () => DeleteQuickAction(Window.GetWindow(this), vm.Model, resolveOwner, () => RefreshActionLists()));
        }

        private void ShowManagedActionEditor(ActionItem? existing)
        {
            if (existing != null)
                EditQuickAction(Window.GetWindow(this), existing, CaptureActionScope(existing), RefreshActionLists);
            else if (FindActionAccount() is { } account)
                ShowEditor(Window.GetWindow(this), null, account, RefreshActionLists);
        }

        private Func<AppConfig, Account?> CaptureActionScope(ActionItem action)
        {
            string? id = FindActionAccount()?.Id;
            return config => FindActionAccount()?.Id == id ? ResolveQuickActionOwner(action, id, config) : null;
        }

        internal static Account? ResolveQuickActionOwner(ActionItem action, string? id, AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(action.Id) ||
                config.Actions.Where(item => item?.Id == action.Id).Take(2).ToArray() is not [var current] ||
                !ReferenceEquals(current, action)) return null;

            if (id == QuickActionPlan.PrimaryId)
            {
                var primary = ActionEditorWindow.PrimaryAccount;
                return ActionEditorWindow.TargetsOwner(action, primary, config) ? primary : null;
            }

            return config.Accounts.Where(account => account?.Id == id).Take(2).ToArray() is [var owner] &&
                AccountScope.IsAllowed(owner, config) && ActionEditorWindow.TargetsOwner(action, owner, config)
                ? owner : null;
        }

        internal static void EditQuickAction(Window? window, ActionItem action, Func<AppConfig, Account?> resolveOwner,
            Action<string> refresh)
        {
            if (resolveOwner(App.Config) is { } owner) ShowEditor(window, action, owner, refresh, resolveOwner);
        }

        private static void ShowEditor(Window? window, ActionItem? existing, Account scopedAccount, Action<string> refresh,
            Func<AppConfig, Account?>? resolveOwner = null)
        {
            var config = App.Config;
            var dlg = new ActionEditorWindow(existing, config, scopedAccount) { Owner = window };
            if (dlg.ShowDialog() != true) return;

            int index = existing == null ? -1 : config.Actions.IndexOf(existing);
            if (!ReferenceEquals(config, App.Config) || existing != null && (index < 0 || resolveOwner?.Invoke(config) == null))
            {
                if (existing != null) refresh(existing.Id);
                ThemedMessage.Info(window, "快捷动作已变更", "编辑期间此动作已变更或没有管理权限，请重新打开。");
                return;
            }

            if (existing == null) config.Actions.Add(dlg.Result);
            else config.Actions[index] = dlg.Result;
            ConfigStore.Save(config);
            refresh(dlg.Result.Id);
        }

        private void RefreshActionLists(string? selectedId = null)
        {
            ReloadActions();
            if (selectedId != null && _actions.FirstOrDefault(vm => vm.Model.Id == selectedId) is { } selected)
                ActionList.SelectedItem = selected;
            MainWindowRef?.RefreshOverviewQuickActions();
        }

        // Compare the rendered values, including command targets (configuration objects can be replaced).
        private readonly record struct CardState(Account Owner, string Caption, AutomationFlow Flow, string Name, string Summary, AutomationStatusPresentation Status,
            bool Paused, int Ok, int Fail);
        private Account? _renderedAccount;
        private List<CardState>? _renderedCards;

        private void RefreshAutomationList()
        {
            try
            {
                if (AutomationList == null) return;
                bool all = _allSessions && FlowMode.IsChecked == true;
                var owners = _sessions.Where(vm => all || vm == _selectedSession)
                    .Select(SessionOwner).OfType<Account>().DistinctBy(a => a.Id).ToArray();
                var cards = new List<CardState>();
                var now = DateTime.Now;
                foreach (var owner in owners)
                {
                    foreach (var f in App.Config.Automations)
                    {
                        if (f.AccountId != owner.Id) continue;
                        bool paused = f.Paused || !f.Enabled;
                        if (PausedFlows.IsChecked == true && !paused) continue;
                        if (IssueFlows.IsChecked == true && !AutomationStatusPresentation.HasPendingReceipt(f)
                            && string.IsNullOrEmpty(f.WaitingChannel) && f.LastRunOk != false && string.IsNullOrEmpty(f.PauseReason)) continue;
                        var (ok, fail) = f.TodayCounts(now);
                        var status = AutomationStatusPresentation.ForFlow(f, now);
                        cards.Add(new(owner, owner.Caption, f, f.DisplayName, AutomationSummary(f), status, paused, ok, fail));
                    }
                }
                var selected = cards.FirstOrDefault(c => c.Flow.Id == _selectedFlow);
                if (selected.Flow == null && cards.Count > 0) selected = cards[0];
                _selectedFlow = selected.Flow?.Id;
                var account = selected.Owner ?? owners.FirstOrDefault();
                UpdateAutomationSelectionScope(account, cards);
                FlowFilters.Visibility = IsSelectingAutomations ? Visibility.Collapsed : Visibility.Visible;
                var meta = IsSelectingAutomations ? AutomationSelectionLabel(cards.Count) : cards.Count.ToString();
                if (ReferenceEquals(account, _renderedAccount) && AutomationMeta.Text == meta
                    && _renderedCards != null && cards.SequenceEqual(_renderedCards)) return;

                _renderedCards = null;
                AutomationList.Children.Clear();
                FlowActions.Children.Clear();
                FlowContextActions.Children.Clear();
                AutomationMeta.Text = meta;
                FlowHelp.Text = IsSelectingAutomations ? "选择同一账号的两条或更多流程。保存合并稿后，原流程将暂停并保留。"
                    : "成功和失败按今日动作计数。运行一次仍需满足流程条件。";
                _hasFlowDetail = !IsSelectingAutomations && selected.Flow != null;
                LayoutFlowDetail();
                if (_hasFlowDetail) ShowFlowDetail(selected);
                if (cards.Count == 0)
                {
                    var empty = new TextBlock
                    {
                        Text = _sessions.Count == 0 ? "暂无在线会话" : "当前范围没有流程",
                        FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 30, 12, 30)
                    };
                    empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                    AutomationList.Children.Add(empty);
                }
                foreach (var card in cards) AutomationList.Children.Add(BuildAutomationCard(card, card.Owner));
                _renderedAccount = account;
                _renderedCards = cards;
            }
            catch (Exception ex) { App.AppendErrorLog("RefreshAutomationList", ex); }
        }

        private Border BuildAutomationCard(CardState state, Account account)
        {
            var f = state.Flow;
            bool paused = state.Paused;
            bool selected = f.Id == _selectedFlow;
            var grid = new Grid();
            foreach (var column in FlowColumns.ColumnDefinitions)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column.Width });

            var selection = IsSelectingAutomations ? BuildAutomationSelection(f) : null;
            var title = new DockPanel { Margin = new Thickness(0, 0, 6, 0) };
            if (selection != null) title.Children.Add(selection);
            var badge = new Border { CornerRadius = new CornerRadius(10), MinWidth = 31, Height = 31, Padding = new Thickness(6,0,6,0),
                Margin = new Thickness(0,0,9,0), VerticalAlignment = VerticalAlignment.Center, ToolTip = account.Caption };
            badge.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
            var owner = new TextBlock { Text = account.UserName, FontWeight = FontWeights.SemiBold, FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 40, TextTrimming = TextTrimming.CharacterEllipsis };
            owner.SetResourceReference(TextBlock.ForegroundProperty, "DesktopAccent");
            badge.Child = owner;
            title.Children.Add(badge);
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = state.Name, FontWeight = FontWeights.SemiBold, FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = state.Name };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            sp.Children.Add(name);
            var hint = new TextBlock { Text = state.Summary, FontSize = 11.5, ToolTip = state.Summary,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            sp.Children.Add(hint);
            title.Children.Add(sp);
            grid.Children.Add(title);

            var status = new TextBlock { Text = "●  " + state.Status.Text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = state.Status.Text };
            status.SetResourceReference(TextBlock.ForegroundProperty, state.Status.BrushKey);
            Grid.SetColumn(status, 1);
            grid.Children.Add(status);
            var counts = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
            foreach (var (value, color) in new[] { (state.Ok.ToString(), "MintBrush"), (" / ", "TextSecondary"), (state.Fail.ToString(), "RoseBrush") })
            {
                var number = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold };
                number.SetResourceReference(TextBlock.ForegroundProperty, color);
                counts.Children.Add(number);
            }
            Grid.SetColumn(counts, 2);
            grid.Children.Add(counts);

            if (selection != null)
            {
                var selectionCard = CreateCard(grid, f);
                selectionCard.MouseLeftButtonUp += (_, ev) =>
                {
                    if (ev.OriginalSource is DependencyObject d && FindParent<CheckBox>(d) != null) return;
                    selection.IsChecked = selection.IsChecked != true;
                };
                return selectionCard;
            }

            // 按钮组
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            if (selected && state.Status.DoneToday)
            {
                var btnToday = new AutomationTodayButton
                {
                    Margin = new Thickness(0, 0, 6, 0),
                    IsEnabled = state.Status.CanClearToday
                };
                btnToday.Click += (_, _) =>
                {
                    AutomationStatusPresentation.ClearToday(App.Config, f, DateTime.Now);
                    RefreshAutomationList();
                };
                FlowContextActions.Children.Add(btnToday);
            }

            var btnPause = new Button
            {
                Style = (Style)FindResource("DesktopLink"),
                MinWidth = 42, Padding = new Thickness(4, 5, 4, 5),
                Content = BuildAutoSwitchContent(!paused),
                ToolTip = paused
                    ? "自动运行：已停止。点击恢复——之后会按条件自动执行，不需要再点。".Replace("恢复", "开启")
                    : "自动运行：开启中。条件满足时自动执行；点击可停止（停止后只能手动运行一次）。",
                Tag = f
            };
            System.Windows.Automation.AutomationProperties.SetName(btnPause, state.Name + (paused ? " 自动运行已停止，点击开启" : " 自动运行已开启，点击停止"));
            btnPause.Click += async (_, __) =>
            {
                if (CoopMainOnlineRuntime.IsGenerated(f) || CoopAlternateOnlinePlan.IsGenerated(f))
                {
                    btnPause.IsEnabled = false;
                    try { await FlowRunner.SetAutomaticRunAsync(App.Config, f.Id, f.AccountId, !(f.Enabled && !f.Paused)); }
                    catch (Exception error)
                    {
                        App.AppendErrorLog("ToggleCoopSchedule", error);
                        ThemedMessage.Error(Window.GetWindow(this), "自动运行设置未保存", "请刷新任务后重试。");
                    }
                    finally { btnPause.IsEnabled = true; }
                }
                else
                {
                    f.ToggleAutomaticRun();
                    ConfigStore.Save(App.Config);
                }
                RefreshAutomationList();
            };
            Grid.SetColumn(btnPause, 3);
            btnPause.HorizontalAlignment = HorizontalAlignment.Center;
            grid.Children.Add(btnPause);

            // 手动触发：播放图标 + 「运行一次」，表示"现在就跑一遍"（一次性）。
            // 与上面的自动开关是两个维度：停止状态下也能用，用来验证流程是否正常。
            var btnRun = new Button
            {
                Style = (Style)FindResource("DesktopButton"),
                MinHeight = 30, MinWidth = 78, Padding = new Thickness(7, 0, 7, 0),
                Content = BuildRunOnceContent(),
                ToolTip = "手动触发：立即执行一次（不影响「自动运行」开关）",
                Tag = f,
                Margin = new Thickness(6, 0, 0, 0)
            };
            btnRun.Click += async (_, __) =>
            {
                if (App.Config.Automations.Contains(f) && SelectOwner(account)) await RunFlowNowAsync(f);
            };
            btns.Children.Add(btnRun);

            if (selected && AutomationStatusPresentation.HasPendingReceipt(f))
            {
                var verify = new Button
                {
                    Content = "核对回执",
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = "在设备端核对结果后标记对应动作"
                };
                verify.SetResourceReference(StyleProperty, "PillButton");
                verify.Click += (_, _) => { if (SelectOwner(account)) OpenPendingReceiptMenu(verify, f, account); };
                FlowContextActions.Children.Add(verify);
            }

            // ★ 编辑按钮（用户反馈：已建立的自动化没有编辑入口）
            var btnEdit = new Button
            {
                Style = (Style)FindResource("IconButton"),
                Width = 26, Height = 26,
                Content = new TextBlock
                {
                    Text = "\uE70F", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10
                },
                ToolTip = "编辑这个自动化",
                Tag = f,
                Margin = new Thickness(4, 0, 0, 0)
            };
            btnEdit.Click += (_, __) =>
            {
                // 找到这个流程绑定的账号
                Account? acc = null;
                foreach (var a in App.Config.Accounts)
                    if (a.Id == f.AccountId) { acc = a; break; }
                if (acc == null) acc = new Account { Id = f.AccountId, UserName = "未知" };

                OpenFlowEditor(f, acc);
            };
            btns.Children.Add(btnEdit);

            if (selected && !string.IsNullOrWhiteSpace(f.EditorPlanId) && App.Config.Automations.Any(plan =>
                plan.Id == f.EditorPlanId && FlowEdits.SameOwner(plan, f)))
            {
                var joint = new Button
                {
                    Style = (Style)FindResource("GhostButton"), Content = "联合编辑",
                    ToolTip = "和大号排程一起编辑，两边仍分别运行", Margin = new Thickness(4, 0, 0, 0)
                };
                joint.Click += (_, _) =>
                {
                    try
                    {
                        var draft = WorkbenchMergeService.Reopen(App.Config, f)
                            ?? throw new InvalidOperationException("关联排程已变化，请重新检查排程。");
                        OpenFlowEditor(draft.Flow, account, isNew: true, merge: draft);
                    }
                    catch (InvalidOperationException ex)
                    {
                        ThemedMessage.Info(Window.GetWindow(this), "无法联合编辑", ex.Message);
                    }
                };
                FlowContextActions.Children.Add(joint);
            }

            var btnDel = new Button
            {
                Style = (Style)FindResource("IconButton"),
                Width = 26, Height = 26,
                Content = new TextBlock
                {
                    Text = "\uE74D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10
                },
                ToolTip = "删除流程",
                Tag = f,
                Margin = new Thickness(4, 0, 0, 0)
            };
            btnDel.Click += (_, __) =>
            {
                if (!ThemedMessage.Confirm(Window.GetWindow(this), "删除流程",
                        "确定删除流程「" + f.DisplayName + "」？")) return;
                App.Config.Automations.RemoveAll(x => x.Id == f.Id);
                ConfigStore.Save(App.Config);
                RefreshAutomationList();
            };
            Grid.SetColumn(btns, 4);
            grid.Children.Add(btns);
            var card = CreateCard(grid, f);
            if (selected)
            {
                card.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
                card.SetResourceReference(Border.BorderBrushProperty, "DesktopAccent");
                card.BorderThickness = new Thickness(3, 0, 0, 0);
                card.Padding = new Thickness(12, 9, 15, 9);
                var edit = new Button { Content = "编辑流程", Style = (Style)FindResource("DesktopButton"), Padding = new Thickness(9,5,9,5) };
                edit.Click += (_, _) => OpenFlowEditor(f, account);
                var copy = new Button { Content = "复制", Style = (Style)FindResource("DesktopLink") };
                copy.Click += (_, _) =>
                {
                    if (card.ContextMenu == null) return;
                    card.ContextMenu.PlacementTarget = copy;
                    card.ContextMenu.IsOpen = true;
                };
                FlowActions.Children.Add(edit);
                FlowActions.Children.Add(copy);
                btnDel.Content = "删除";
                btnDel.Width = double.NaN;
                btnDel.Style = (Style)FindResource("DesktopLink");
                btnDel.SetResourceReference(ForegroundProperty, "RoseBrush");
                FlowActions.Children.Add(btnDel);
            }
            var copyMenu = new ContextMenu();
            copyMenu.Opened += (_, _) => WorkbenchCopyMenu.Populate(copyMenu, card, "automation", f.Id, RefreshAutomationList);
            card.ContextMenu = copyMenu;

            void SelectFlow()
            {
                if (_selectedFlow == f.Id) return;
                _selectedFlow = f.Id;
                _renderedCards = null;
                RefreshAutomationList();
            }
            card.Focusable = true;
            card.MouseLeftButtonUp += (_, ev) =>
            {
                if (ev.OriginalSource is DependencyObject d && FindParent<Button>(d) != null) return;
                SelectFlow();
            };
            card.KeyDown += (_, ev) =>
            {
                if (ev.OriginalSource == card && ev.Key == Key.Enter) { ev.Handled = true; SelectFlow(); }
            };
            return card;

            static Border CreateCard(Grid content, AutomationFlow flow)
            {
                var border = new Border
                {
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(15, 9, 15, 9),
                    MinHeight = 60,
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Child = content,
                    Tag = flow
                };
                border.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
                return border;
            }
        }

        private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null)
            {
                if (d is T t) return t;
                d = VisualTreeHelper.GetParent(d);
            }
            return null;
        }

        /// <summary>
        /// 自动化卡片的一行摘要。
        ///
        /// ★ 被「仅管理挂机账号」排除的账号（主用户）：只显示**结构**（几个条件、几个动作），
        ///   不显示**运行数据**（实时触点满足数、今日运行状态）。
        ///
        ///   用户明确要求：「自动化应该要的，不然怎么控制，只是不显示运行数据之类的」
        ///   —— 流程列表是控制入口必须保留，但主用户不该被呈现成挂机目标。
        /// </summary>
        private static string AutomationSummary(AutomationFlow f)
        {
            int contacts = f.Nodes.Count(n => n.IsContact);
            int outs = f.Nodes.Count(n => n.Kind == FlowNodeKind.Action);
            string structure = contacts + " 个条件 · " + outs + " 个动作";

            // 主用户（被全局排除）不显示**触点实时满足数**（那是挂机目标的运行数据），
            // 但"上次执行成功还是失败"是控制状态，必须给出来。
            if (!AccountScope.Allows(OwnerUserNameOf(f)))
                return structure;

            int lit = f.RuntimeStates.Count(kv => kv.Value.Value && f.FindNode(kv.Key)?.IsContact == true);
            return contacts + " 个条件（满足 " + lit + "） · " + outs + " 个动作";
        }

        private static FrameworkElement BuildAutoSwitchContent(bool on)
        {
            var track = new Border
            {
                Width = 34, Height = 19, CornerRadius = new CornerRadius(10), Padding = new Thickness(3),
                Child = new Ellipse
                {
                    Width = 13, Height = 13, Fill = Brushes.White,
                    HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left
                }
            };
            track.SetResourceReference(Border.BackgroundProperty, on ? "DesktopAccent" : "TextSecondary");
            return track;
        }

        private static FrameworkElement BuildRunOnceContent()
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = "\uE768",
                FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiBrush.Get("TextSecondary")
            });
            sp.Children.Add(new TextBlock
            {
                Text = "运行一次",
                FontSize = 12, Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiBrush.Get("TextSecondary")
            });
            return sp;
        }
        /// <summary>取流程所属账号的用户名（找不到返回空，视为不在管理范围内）。</summary>
        private static string OwnerUserNameOf(AutomationFlow f)
        {
            try
            {
                foreach (var a in App.Config.Accounts)
                    if (a != null && a.Id == f.AccountId) return a.UserName ?? "";
            }
            catch { }
            return "";
        }

        private void NewAutomation_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_allSessions && FlowMode.IsChecked == true && _sessions.Count > 0)
                {
                    var menu = new ContextMenu { PlacementTarget = BtnNewAutomation };
                    foreach (var vm in _sessions)
                    {
                        var item = new MenuItem { Header = vm.DisplayName };
                        item.Click += (_, _) =>
                        {
                            if (!_sessions.Contains(vm)) return;
                            _allSessions = false;
                            SelectSession(vm);
                            NewAutomation_Click(BtnNewAutomation, new RoutedEventArgs());
                        };
                        menu.Items.Add(item);
                    }
                    menu.IsOpen = true;
                    return;
                }
                var sess = _selectedSession?.Session;
                if (sess == null)
                {
                    MessageBox.Show("请先在上方选择一个在线账号。", "SoulLink");
                    return;
                }

                Account? account = null;
                foreach (var a in App.Config.Accounts)
                    if (string.Equals(a.UserName, sess.UserName, StringComparison.OrdinalIgnoreCase))
                    { account = a; break; }

                if (account == null)
                {
                    // 没有配置过这个账号：自动建一条
                    account = new Account { UserName = sess.UserName };
                    App.Config.Accounts.Add(account);
                    ConfigStore.Save(App.Config);
                }

                CreateOverviewFlow(account);
            }
            catch (Exception ex)
            {
                MessageBox.Show("新建流程失败：" + ex.Message, "SoulLink");
            }
        }

        internal void CreateOverviewFlow(Account account)
        {
            var flow = new AutomationFlow
            {
                AccountId = account.Id,
                Name = account.UserName + " 自动化",
                CreatedAt = DateTime.Now,
                Enabled = true,
                Paused = false
            };
            OpenFlowEditor(flow, account, isNew: true);
            RefreshAutomationList();
        }

        private void OpenFlowEditor(AutomationFlow flow, Account account, bool isNew = false,
            WorkbenchMergeService.MergeDraft? merge = null)
        {
            try
            {
                var dlg = new FlowEditorWindow(flow, account, App.Config, isNew)
                {
                    Owner = Window.GetWindow(this)
                };
                if (merge != null) dlg.ReviewMerge(merge);
                dlg.ShowDialog();
                RefreshAutomationList();
            }
            catch (Exception ex)
            {
                MessageBox.Show("打开编辑器失败：" + ex.Message, "SoulLink");
            }
        }

        private void OpenPendingReceiptMenu(Button button, AutomationFlow flow, Account account)
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var node in flow.Nodes)
            {
                if (node.Kind != FlowNodeKind.Action || !flow.RunningActions.TryGetValue(node.Id, out var pending)
                    || !pending.IsUnconfirmed) continue;
                var item = new MenuItem { Header = node.Title + " · " + pending.At.ToString("MM-dd HH:mm:ss") };
                foreach (bool executed in new[] { true, false })
                {
                    var confirm = new MenuItem { Header = executed ? "设备端已执行" : "设备端未执行" };
                    confirm.Click += async (_, _) => await ConfirmPendingReceiptAsync(flow, account, node, pending, executed);
                    item.Items.Add(confirm);
                }
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) return;
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private async Task ConfirmPendingReceiptAsync(AutomationFlow flow, Account account, FlowNode node,
            FlowActionResult pending, bool executed)
        {
            var window = Window.GetWindow(this);
            string response = executed ? "已执行" : "未执行";
            var config = App.Config;
            if (!ThemedMessage.Confirm(window, "确认设备端结果",
                $"请先在 {account.UserName} 的设备端核对「{node.Title}」。确认标记为{response}？\n\n保存标记时只更新这条回执记录。"))
                return;
            if (!ReferenceEquals(config, App.Config) || !ReferenceEquals(flow.FindNode(node.Id), node)
                || !config.Accounts.Contains(account) || flow.AccountId != account.Id
                || !string.Equals(_selectedSession?.Session?.UserName, account.UserName, StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                if (!await FlowRunner.ResolvePendingActionAsync(config, flow, node.Id, pending, executed))
                {
                    ThemedMessage.Info(window, "回执状态已变化", "请刷新流程，或等当前扫描结束后重新核对。");
                    return;
                }
                LogBus.Info("已人工核对动作回执", $"「{flow.DisplayName}」 · 「{node.Title}」 · 设备端{response}");
                RefreshAutomationList();
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("ConfirmPendingFlowReceipt", ex);
                ThemedMessage.Error(window, "回执标记保存失败", "动作仍待核对，请稍后重试保存。");
            }
        }

        /// <summary>
        /// 卡片上的 ▶ 按钮：手动请求运行一次并在本页反馈。
        /// ★ 自动触发（调度器）完全不经过这里，那边只写日志、不弹窗。
        /// </summary>
        private async Task RunFlowNowAsync(AutomationFlow flow)
        {
            try
            {
                var sess = _selectedSession?.Session;
                if (sess == null) return;

                SetRunHint("正在运行「" + flow.DisplayName + "」…", null);

                var result = await FlowRunner.RunAsync(flow, sess.Id, App.Config, manual: true, bringToForeground: true);
                ConfigStore.Save(App.Config);
                FlowResult.Report(flow, result);

                LogBus.Write(result.Passed ? LogLevel.Ok : LogLevel.Info,
                    "手动运行「" + flow.DisplayName + "」", result.Message);

                SetRunHint(result.Message, result.OutcomeUnknown ? null : result.Passed);
            }
            catch (OperationCanceledException canceled)
            {
                SetRunHint("运行已取消", null);
                FlowResult.ReportError(flow, canceled);
            }
            catch (Exception ex)
            {
                LogBus.Error("手动运行失败：" + ex.Message);
                SetRunHint("运行失败", false);
                FlowResult.ReportError(flow, ex);
            }
            finally
            {
                RefreshAutomationList();
            }
        }

        private void DeleteAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ActionVm vm })
                DeleteQuickAction(Window.GetWindow(this), vm.Model, CaptureActionScope(vm.Model), () => RefreshActionLists());
        }

        internal static void DeleteQuickAction(Window? window, ActionItem action, Func<AppConfig, Account?> resolveOwner,
            Action refresh)
        {
            var config = App.Config;
            if (resolveOwner(config) == null) return;
            string prompt = QuickActionPlan.IsBatch(action)
                ? $"确定删除整个快捷动作「{action.Name}」及其 {action.Steps.Count} 项任务？"
                : $"确定删除动作「{action.Name}」？";
            if (!ThemedMessage.Confirm(window, "删除快捷动作", prompt, danger: true)) return;

            if (ReferenceEquals(config, App.Config) && resolveOwner(config) != null && config.Actions.Remove(action))
                ConfigStore.Save(config);

            refresh();
        }

        private void BrowseExe_Click(object sender, RoutedEventArgs e)
        {
            if (ActionList.SelectedItem is not ActionVm vm) return;
            if (QuickActionPlan.IsBatch(vm.Model))
            {
                ShowManagedActionEditor(vm.Model);
                return;
            }
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择目标程序（路径必须是目标用户那边也存在的路径）",
                Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                CheckFileExists = false
            };
            if (File.Exists(vm.Model.ExePath))
                dlg.InitialDirectory = Path.GetDirectoryName(vm.Model.ExePath);

            if (dlg.ShowDialog() == true)
            {
                vm.Model.ExePath = dlg.FileName;
                ConfigStore.Save(App.Config);
                // 刷新列表显示
                var idx = _actions.IndexOf(vm);
                if (idx >= 0)
                {
                    var selected = vm.Model.Id;
                    ReloadActions();
                    ActionList.SelectedItem = _actions.FirstOrDefault(v => v.Model.Id == selected);
                }
            }
        }

        private void RefreshSessions_Click(object sender, RoutedEventArgs e) => RefreshSessions(force: true);

    }

    // ══════════ 视图模型 ══════════

    public class ActionVm
    {
        public ActionItem Model { get; }
        public ActionVm(ActionItem model) => Model = model;

        public string Name => Model.Name;
        public string AccessibleName => $"执行快捷动作，{Name}";

        public string ExeName => QuickActionPlan.IsBatch(Model)
            ? $"{QuickActionPlan.Targets(Model).Distinct().Count()} 个目标 · {Model.Steps.Count} 项任务"
            : string.IsNullOrWhiteSpace(Model.ExePath) ? "未设置程序" : Path.GetFileName(Model.ExePath);

        public string Icon
        {
            get
            {
                switch (Model.Kind)
                {
                    case ActionKind.Close: return "\uE71A";
                    case ActionKind.Restart: return "\uE777";
                    default: return "\uE768";
                }
            }
        }

        public string KindText
        {
            get
            {
                if (QuickActionPlan.IsBatch(Model)) return "批量";
                switch (Model.Kind)
                {
                    case ActionKind.Close: return "关闭";
                    case ActionKind.Restart: return "重启";
                    default: return "打开";
                }
            }
        }

        public Brush BadgeBg
        {
            get
            {
                switch (Model.Kind)
                {
                    case ActionKind.Close: return UiBrush.Get("RoseBrush", 0x33);
                    case ActionKind.Restart: return UiBrush.Get("AmberBrush", 0x33);
                    default: return UiBrush.Get("MintBrush", 0x33);
                }
            }
        }

        public Brush BadgeFg
        {
            get
            {
                switch (Model.Kind)
                {
                    case ActionKind.Close: return UiBrush.Get("RoseBrush");
                    case ActionKind.Restart: return UiBrush.Get("AmberBrush");
                    default: return UiBrush.Get("MintBrush");
                }
            }
        }

    }

    public class SessionVm : System.ComponentModel.INotifyPropertyChanged
    {
        private SessionInfo _session;
        public SessionInfo Session
        {
            get => _session;
            set
            {
                _session = value;
                // ★ 就地更新必须通知界面：否则定时刷新时
                //   数据变了但绿灯/文字不刷新（原来只能靠整体 Clear 重建列表）。
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Session)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UserName)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SideText)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsActive)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DotColor)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DotBrush)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IdleBrush)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiLevel)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateText)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateBrush)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiText)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiBrush)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiVisibility)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasChannel)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ChannelText)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ChannelBrush)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public SessionVm(SessionInfo s) { _session = s; }

        public string UserName => Session.UserName;
        public string SideText => "#" + Session.Id;

        /// <summary>
        /// 显示名：中控台里给账号填了备注名就用备注名。
        /// ★ 用户要求左右两侧（会话列表、运行状态）都用这个，
        ///   只填一个备注名即可全局生效，不用每处单独改。
        /// </summary>
        public string DisplayName
        {
            get
            {
                string name = RealName;
                if (string.IsNullOrWhiteSpace(_remark)) return name;
                return name + " · " + _remark;
            }
        }

        /// <summary>
        /// 真实大小写的用户名。
        /// ★ 兜底：如果会话名是 query user 给的小写（a2），
        ///   而账号配置里登记的是大写（A2），就用配置里的写法。
        ///   这样即使 qwinsta 校正失败，界面也不会大小写混杂。
        /// </summary>
        public string RealName
        {
            get
            {
                if (!string.IsNullOrEmpty(_realName)) return _realName;
                return Session.UserName;
            }
        }

        private string _realName = "";
        private string _remark = "";

        /// <summary>设置真实大小写的用户名。</summary>
        public void SetRealName(string name)
        {
            if (string.Equals(_realName, name, StringComparison.Ordinal)) return;
            _realName = name ?? "";
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(RealName)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
        }

        /// <summary>设置备注名（来自中控台账号配置的 DisplayName）。</summary>
        public void SetRemark(string remark)
        {
            if (_remark == remark) return;
            _remark = remark ?? "";
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayNameOnly)));
        }

        /// <summary>仅备注名（没有则回退用户名）。</summary>
        public string DisplayNameOnly
            => string.IsNullOrWhiteSpace(_remark) ? RealName : _remark;
        public bool IsActive => Session.IsActive;

        /// <summary>
        /// 指示灯颜色：**只反映连接状态**，与 BGI 活跃度无关。
        ///   在线 → 绿色
        ///   断开 → 橙色
        ///   其它 → 灰蓝
        /// </summary>
        public SolidColorBrush DotBrush => UiBrush.Get(Session.IsConsoleSession || Session.IsActive
            ? "MintBrush" : Session.IsDisconnected ? "AmberBrush" : "TextMuted");
        public Color DotColor => DotBrush.Color;

        /// <summary>
        /// BGI 日志最后写入时间（由外部按会话号填充）。
        /// null = 该会话没有运行 BGI。
        /// </summary>
        public DateTime? BgiLastWrite { get; set; }

        /// <summary>
        /// 该账号是否**已绑定** BGI 路径（由外部填充）。
        /// ★ 未绑定 = 我们根本没有它的日志路径，连"跑没跑"都不知道，
        ///   不能说成"BGI 未运行"（那是编造结论）。
        /// </summary>
        public bool BgiBound { get; set; }

        /// <summary>最近一次判定为"停止"的时刻（由外部填充）。</summary>
        public DateTime BgiStoppedAt { get; set; } = DateTime.MinValue;

        /// <summary>当前是否真的有一个配置组在跑（由外部填充）。</summary>
        public bool BgiGroupRunning { get; set; }

        /// <summary>
        /// BGI 活跃度等级（决定"空闲"文字的颜色）：
        ///   0 = 绿：1 分钟内有日志（脚本正常运行）
        ///   1 = 黄：1~5 分钟无日志（可能卡住或任务间隙较长）
        ///   2 = 红：超过 5 分钟无日志，或 BGI 未启动
        /// </summary>
        public int BgiLevel
        {
            get
            {
                // ★ 未绑定：不是"异常红"，而是"未知"——用黄色，避免误导成故障。
                if (!BgiBound) return 1;

                if (BgiLastWrite == null) return 2;                 // 没跑 BGI → 红
                double mins = (DateTime.Now - BgiLastWrite.Value).TotalMinutes;
                if (mins < 1) return 0;
                if (mins < 5) return 1;
                return 2;
            }
        }

        /// <summary>
        /// **连接状态**文字（会话在线 / 会话离线 / 当前会话）。
        ///
        /// ★ 这一段只描述连接状态，与 BGI 完全无关：
        ///   之前把 BGI 活跃度混进同一行并染色，会让人误以为"离线"了（用户反馈）。
        /// </summary>
        public string StateText
        {
            get
            {
                if (Session.IsConsoleSession) return "当前会话";
                if (Session.IsActive) return "会话在线";
                if (Session.IsDisconnected) return "会话离线";
                return "会话" + (string.IsNullOrWhiteSpace(Session.State) ? "未知" : Session.State);
            }
        }

        /// <summary>连接状态文字的颜色 —— 跟随系统状态，**不受 BGI 影响**。</summary>
        public System.Windows.Media.Brush StateBrush => DotBrush;

        /// <summary>
        /// 该用户是否在 **RDP 配置的账号列表**里。
        /// ★ 用户要求：「RDP 配置里没有的用户直接隐藏」。
        ///   系统里可能有别人登录的会话（a1/a4 之类的残留、临时登录），
        ///   它们不属于我们管理的挂机账号，不该出现在会话列表里。
        /// </summary>
        public bool IsManaged
        {
            get
            {
                try
                {
                    string bare = Services.SessionService.BareName(Session.UserName);
                    var accounts = App.Config?.Accounts;
                    if (accounts == null) return false;
                    foreach (var a in accounts)
                    {
                        if (a == null) continue;
                        if (string.Equals(Services.SessionService.BareName(a.UserName),
                                bare, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch { }
                return false;
            }
        }

        public System.Windows.Visibility BgiVisibility
            => (Session.IsConsoleSession
                ? BgiBound && QuickActionPlan.ConfiguredPrimaryAccount(App.Config) is { } primary &&
                    string.Equals(SessionService.BareName(primary.UserName), SessionService.BareName(Session.UserName), StringComparison.OrdinalIgnoreCase)
                : IsManaged)
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private bool _hasChannel;
        /// <summary>该会话是否已有可用注入通道（由外部按活代理探测结果填充）。</summary>
        public bool HasChannel
        {
            get => _hasChannel;
            set
            {
                if (_hasChannel == value) return;
                _hasChannel = value;
                if (value) { ChannelError = ""; }
                NotifyChannel();
            }
        }

        private string _channelError = "";
        /// <summary>最近一次投送失败的原因；空表示没有失败记录。</summary>
        public string ChannelError
        {
            get => _channelError;
            set
            {
                if (_channelError == value) return;
                _channelError = value ?? "";
                NotifyChannel();
            }
        }

        private void NotifyChannel()
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasChannel)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ChannelText)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ChannelBrush)));
            // ★ 绑定状态变了也要刷新 BGI 那一行的文字/颜色。
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiText)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BgiBrush)));
        }

        /// <summary>
        /// 三种状态：就绪 / 未投送 / 投送失败。
        /// ★ 用户要求：「主用户这里也不需要检测投送」。
        ///   主会话是操作者自己的桌面，从不投送代理，显示"通道未投送"
        ///   既无意义又误导（看起来像出了问题）。
        ///   不在 RDP 配置里的账号同理。
        /// </summary>
        public string ChannelText
        {
            get
            {
                if (Session.IsConsoleSession) return "当前会话";
                if (!IsManaged) return "";
                return HasChannel ? "通道就绪"
                     : ChannelError.Length > 0 ? ("投送失败：" + ShortError(ChannelError))
                     : "通道未投送";
            }
        }

        private static string ShortError(string msg)
        {
            var m = (msg ?? "").Replace("\n", " ").Trim();
            const string prefix = "投送注入代理失败：";
            if (m.StartsWith(prefix, StringComparison.Ordinal)) m = m.Substring(prefix.Length);
            return m.Length <= 28 ? m : m.Substring(0, 28) + "…";
        }

        /// <summary>通道状态颜色：就绪绿、未投送灰蓝、失败红。</summary>
        public System.Windows.Media.Brush ChannelBrush => UiBrush.Get(HasChannel ? "MintBrush" : ChannelError.Length > 0 ? "RoseBrush" : "TextMuted");

        /// <summary>
        /// **BGI 活跃度**文字（单行显示时用，与连接状态用固定颜色圆点隔开）。
        /// </summary>
        public string BgiText
        {
            get
            {
                // ★ 未绑定优先：没绑定就不知道它跑没跑，不能说"未运行"。
                if (!BgiBound) return "BGI 未绑定";
                if (BgiLastWrite == null) return "BGI 未运行";

                // ★ 已停止：日志里出现停止锚点后，不能再说"空闲 N 分钟"——
                //   空闲是"还在跑但没输出"，停止是"根本不在跑"，两者含义完全不同。
                if (BgiStoppedAt != DateTime.MinValue && BgiGroupRunning == false)
                    return "BGI 已停止 " + BgiStoppedAt.ToString("HH:mm");

                var span = DateTime.Now - BgiLastWrite.Value;
                if (span.TotalSeconds < 5) return "BGI 刚活动";
                if (span.TotalSeconds < 60) return "BGI 空闲 " + (int)span.TotalSeconds + " 秒";
                if (span.TotalMinutes < 60) return "BGI 空闲 " + (int)span.TotalMinutes + " 分钟";
                return "BGI 空闲 " + (int)span.TotalHours + " 小时";
            }
        }

        /// <summary>BGI 行的颜色，按活跃度分级。</summary>
        public System.Windows.Media.Brush BgiBrush => UiBrush.Get(BgiLevel switch
        {
            0 => "MintBrush",
            1 => "AmberBrush",
            _ => "RoseBrush"
        });

        /// <summary>"空闲"文字的颜色，按 BGI 活跃度分级。</summary>
        public System.Windows.Media.Brush IdleBrush => BgiBrush;
    }
}
