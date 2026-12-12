using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Relay;

namespace SoulLink.Views
{
    public partial class ActionEditorWindow : Window
    {
        private readonly AppConfig _cfg;
        private readonly ActionItem _result;
        private readonly List<Account> _accounts;
        private const string PrimaryLabel = "主账号";
        private readonly List<TaskDraft> _tasks = new();
        private readonly HashSet<string> _newTaskIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pendingBgiPaths = new(StringComparer.OrdinalIgnoreCase);
        private string _targetAccountId = "";
        private string? _localSessionPreset;
        private ProgramLaunchMode _lastExecutableLaunchMode;
        private TextBlock? _currentTaskSummary;
        private int _taskIndex;

        private sealed record TaskDraft(string UserText, ActionItem Values);

        private bool _loading;

        /// <summary>启动方式：0=无参数 1=启动 2=一条龙 3=配置组 4=自定义。</summary>
        private int _presetIndex;

        /// <summary>选中的配置组（可多选，BGI 支持一次传多个）。</summary>
        private readonly List<string> _scriptGroups = new List<string>();

        /// <summary>
        /// 给含空格的参数值加引号。
        /// BGI 的配置名/一条龙名可能带空格，不加引号会被拆成多个参数。
        /// </summary>
        private static string Quote(string s) => BgiTaskArguments.QuoteName(s);

        /// <summary>选中的一条龙配置名（User 下的 OneDragon 目录）。</summary>
        private string _oneDragonName = "";

        /// <summary>选中的配置组名（User 下的 ScriptGroup 目录）。</summary>
        private string _scriptGroupName = "";
        private bool _buildingArgs;
        private bool _clearingBgiQueue;
        /// <summary>构造函数跑完之前，ComboBox 的 IsSelected 也会触发 SelectionChanged</summary>
        private bool _ready;

        public ActionItem Result => _result;
        internal static Account PrimaryAccount => new()
        {
            Id = QuickActionPlan.PrimaryId, UserName = SessionService.CurrentUser, DisplayName = PrimaryLabel
        };

        internal static bool TargetsOwner(ActionItem action, Account account, AppConfig config)
            => QuickActionPlan.IncludesTarget(action, account.Id) ||
                QuickActionPlan.ConfiguredPrimaryAccount(config) is { } primary &&
                (account.Id == QuickActionPlan.PrimaryId && QuickActionPlan.IncludesTarget(action, primary.Id) ||
                 account.Id == primary.Id && QuickActionPlan.IncludesTarget(action, QuickActionPlan.PrimaryId));

        public ActionEditorWindow(ActionItem? existing, AppConfig cfg) : this(existing, cfg, null)
        {
        }

        internal ActionEditorWindow(ActionItem? existing, AppConfig cfg, Account? scopedAccount)
        {
            InitializeComponent();
            _cfg = cfg;
            _accounts = AccountScope.Accounts(cfg);
            _result = new ActionItem
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = existing?.Name ?? "",
                LegacySchedule = existing?.LegacySchedule
            };
            if (existing != null && QuickActionPlan.IsBatch(existing))
                _tasks.AddRange(existing.Steps.Select(step => new TaskDraft(UserTextFor(step.AccountId), step)));
            else if (existing != null)
                _tasks.Add(new TaskDraft(UserTextFor(existing.AccountId), existing));
            else
                _tasks.Add(new TaskDraft(scopedAccount == null ? "" : UserTextFor(scopedAccount.Id),
                    NewTask(scopedAccount?.Id ?? "")));

            HeaderText.Text = existing == null ? "新建快捷动作" : "编辑快捷动作";
            NameBox.Text = _result.Name == "新动作" ? "" : _result.Name;
            _ready = true;
            LoadTask(0);
            Loaded += (_, _) => { NameBox.Focus(); UpdateHints(); };
        }

        private string UserTextFor(string id)
        {
            if (id == QuickActionPlan.PrimaryId) return PrimaryLabel;
            var account = _cfg.Accounts.FirstOrDefault(account => account.Id == id);
            if (account == null) return "";
            if (AccountScope.IsPrimaryUser(account, _cfg)) return PrimaryLabel;
            return AccountScope.IsAllowed(account, _cfg) ? account.UserName : "";
        }

        private ActionItem NewTask(string accountId)
        {
            var task = new ActionItem { AccountId = accountId, LaunchMode = ProgramLaunchMode.ChildProcess, LaunchModeExplicit = true };
            _newTaskIds.Add(task.Id);
            return task;
        }

        /// <summary>从会话列表直接带入用户名。</summary>
        public void PresetAccount(string userName)
        {
            _localSessionPreset = SessionService.BareName(userName);
            bool primary = AccountScope.IsPrimaryUser(userName, _cfg);
            if (primary) _targetAccountId = QuickActionPlan.ConfiguredPrimaryAccount(_cfg)?.Id ?? QuickActionPlan.PrimaryId;
            UserBox.Text = primary ? PrimaryLabel : userName;
            NameBox.Focus();
        }

        private void LoadTask(int index)
        {
            _taskIndex = index;
            var task = _tasks[index];
            var values = task.Values;
            _loading = true;
            try
            {
                _targetAccountId = values.AccountId;
                UserBox.Text = task.UserText;
                ExeBox.Text = values.ExePath;
                WorkingDirectoryBox.Text = values.WorkingDirectory ?? "";
                DelayBox.Text = values.DelaySeconds.ToString();
                StopBgiCheck.IsChecked = values.StopBgiFirst;
                CloseGenshinCheck.IsChecked = values.CloseGenshin;
                StopWaitBox.Text = values.StopWaitSeconds.ToString();
                BgiQueueCheck.IsChecked = Enum.IsDefined(values.BgiQueueMode) && values.BgiQueueMode != BgiQueueMode.Off;
                _lastExecutableLaunchMode = DisplayLaunchMode(values);
                ProgramLaunchBox.IsEnabled = true;
                ProgramLaunchBox.SelectedValue = _lastExecutableLaunchMode;
                KindOpen.IsChecked = values.Kind == ActionKind.Launch;
                KindClose.IsChecked = values.Kind == ActionKind.Close;
                KindRestart.IsChecked = values.Kind == ActionKind.Restart;
                _oneDragonName = _scriptGroupName = "";
                _scriptGroups.Clear();
                ArgsBox.Clear();
                ApplyExistingArgs(values.Arguments);
            }
            finally { _loading = false; }

            ApplyPresetUi();
            RefreshTasks();
        }

        private ProgramLaunchMode DisplayLaunchMode(ActionItem action)
        {
            if (!action.LaunchModeExplicit && BgiSessionLaunch.TryExecutable(action.ExePath, out _) &&
                action.AccountId != QuickActionPlan.PrimaryId && UserTextFor(action.AccountId) != PrimaryLabel)
                return action.UseDesktopBgiHelper ? ProgramLaunchMode.Explorer : ProgramLaunchMode.ChildProcess;
            return Enum.IsDefined(action.LaunchMode) ? action.LaunchMode : ProgramLaunchMode.ChildProcess;
        }

        private void CaptureTask()
        {
            var previous = _tasks[_taskIndex];
            string user = UserBox.Text.Trim();
            var target = MatchAccount(user);
            bool paired = AccountScope.IsLanAgentPaired(target);
            bool local = RdpSessionOperation.UsesLocalSession(target?.RdpHost, paired);
            bool keepBgiPreparation = !local || SupportsBgiPreparation;
            var mode = CurrentBgiQueueMode;
            string path = ExeBox.Text.Trim().Trim('"');
            string workingDirectory = WorkingDirectoryBox.Text.Trim().Trim('"');
            var values = new ActionItem
            {
                Id = previous.Values.Id,
                Name = BuildAutoName("").Trim(),
                AccountId = target?.Id ?? (AccountScope.IsPrimaryUser(user, _cfg) || user == PrimaryLabel
                    ? QuickActionPlan.PrimaryId : ""),
                ExePath = local ? ActionService.ResolveProgramPath(path) : path,
                Arguments = BuildArguments(),
                WorkingDirectory = local && CurrentKind != ActionKind.Close && mode == BgiQueueMode.Off && workingDirectory.Length > 0
                    ? workingDirectory : null,
                Kind = CurrentKind,
                LaunchMode = paired ? ProgramLaunchMode.Explorer : CurrentLaunchMode,
                LaunchModeExplicit = local && CurrentKind != ActionKind.Close,
                BgiQueueMode = mode,
                ResumeAfterPreempt = mode == previous.Values.BgiQueueMode && previous.Values.ResumeAfterPreempt,
                DelaySeconds = int.TryParse(DelayBox.Text, out int delay) ? Math.Max(0, delay) : 0,
                StopBgiFirst = keepBgiPreparation && StopBgiCheck.IsChecked == true,
                CloseGenshin = keepBgiPreparation && CloseGenshinCheck.IsChecked == true,
                StopWaitSeconds = int.TryParse(StopWaitBox.Text, out int wait) ? Math.Max(0, wait) : 2
            };
            _tasks[_taskIndex] = new TaskDraft(user, values);
        }

        private void AddTask_Click(object sender, RoutedEventArgs e)
        {
            ClearError();
            CaptureTask();
            var prior = _tasks[_taskIndex];
            _tasks.Add(new TaskDraft(prior.UserText, NewTask(prior.Values.AccountId)));
            LoadTask(_tasks.Count - 1);
            UserBox.Focus();
        }

        private void RefreshTasks()
        {
            CurrentTaskText.Visibility = _tasks.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            CurrentTaskText.Text = $"正在编辑任务 {_taskIndex + 1} / {_tasks.Count}";
            TaskList.Children.Clear();
            _currentTaskSummary = null;
            if (_tasks.Count == 1) return;
            for (int i = 0; i < _tasks.Count; i++)
            {
                int index = i;
                var task = _tasks[i];
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                KeyboardNavigation.SetTabNavigation(row, KeyboardNavigationMode.Local);
                var remove = TaskButton("移除", $"移除任务 {i + 1}", () => RemoveTask(index));
                var down = TaskButton("↓", $"下移任务 {i + 1}", () => MoveTask(index, 1));
                down.IsEnabled = i < _tasks.Count - 1;
                var up = TaskButton("↑", $"上移任务 {i + 1}", () => MoveTask(index, -1));
                up.IsEnabled = i > 0;
                foreach (var control in new[] { remove, down, up })
                {
                    DockPanel.SetDock(control, Dock.Right);
                    row.Children.Add(control);
                }

                string title = $"{i + 1}. {FormatTask(task.UserText, task.Values.ExePath, task.Values.Kind)}";
                var edit = TaskButton(title, title, () => SelectTask(index));
                edit.HorizontalContentAlignment = HorizontalAlignment.Left;
                var summary = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis };
                edit.Content = summary;
                KeyboardNavigation.SetTabIndex(edit, 0);
                KeyboardNavigation.SetTabIndex(up, 1);
                KeyboardNavigation.SetTabIndex(down, 2);
                KeyboardNavigation.SetTabIndex(remove, 3);
                System.Windows.Automation.AutomationProperties.SetHelpText(edit,
                    index == _taskIndex ? "当前编辑的任务" : "选择后编辑此任务");
                if (index == _taskIndex)
                {
                    edit.SetResourceReference(ForegroundProperty, "DesktopAccent");
                    _currentTaskSummary = summary;
                }
                row.Children.Add(edit);
                TaskList.Children.Add(row);
            }
        }

        private Button TaskButton(string content, string name, Action activate)
        {
            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = name
            };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => activate();
            return button;
        }

        private static string FormatTask(string user, string path, ActionKind kind)
        {
            if (user.Length == 0) user = "选择账号";
            string exe = path.Length == 0 ? "选择程序" : Path.GetFileName(path);
            string verb = kind == ActionKind.Close ? "关闭" : kind == ActionKind.Restart ? "重启" : "打开";
            return $"{user} · {verb} {exe}";
        }

        private void SelectTask(int index)
        {
            ClearError();
            CaptureTask();
            LoadTask(index);
            UserBox.Focus();
        }

        private void RemoveTask(int index)
        {
            ClearError();
            CaptureTask();
            _tasks.RemoveAt(index);
            LoadTask(Math.Min(index == _taskIndex ? index : index < _taskIndex ? _taskIndex - 1 : _taskIndex,
                _tasks.Count - 1));
            UserBox.Focus();
        }

        private void MoveTask(int index, int offset)
        {
            CaptureTask();
            var task = _tasks[index];
            _tasks.RemoveAt(index);
            _tasks.Insert(index + offset, task);
            LoadTask(index + offset);
            UserBox.Focus();
        }

        private void TitleRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try { DragMove(); } catch { }
        }

        // ── 账号联动 ─────────────────────────────────────────────────────────

        private Account? MatchAccount(string user)
        {
            user = user.Trim();
            var selected = _accounts.FirstOrDefault(account => account.Id == _targetAccountId);
            if (user == PrimaryLabel)
            {
                if (selected?.UserName == PrimaryLabel || selected != null && AccountScope.IsPrimaryUser(selected, _cfg))
                    return selected;
                return _targetAccountId == QuickActionPlan.PrimaryId ? null : QuickActionPlan.ConfiguredPrimaryAccount(_cfg);
            }
            string bare = SessionService.BareName(user);
            if (bare.Length == 0) return null;
            if (selected != null && string.Equals(SessionService.BareName(selected.UserName), bare, StringComparison.OrdinalIgnoreCase))
                return selected;
            if (AccountScope.IsPrimaryUser(user, _cfg) && !user.Contains('\\'))
                return QuickActionPlan.ConfiguredPrimaryAccount(_cfg);
            var accounts = _accounts.Where(account =>
                string.Equals(SessionService.BareName(account.UserName), bare, StringComparison.OrdinalIgnoreCase)).ToArray();
            return accounts.FirstOrDefault(account => !AccountScope.IsLanAgentPaired(account))
                ?? (accounts.Length == 1 && !AccountScope.IsPrimaryUser(user, _cfg) && !IsLocalSessionPreset(user) ? accounts[0] : null);
        }

        private bool IsLocalSessionPreset(string user) =>
            string.Equals(SessionService.BareName(user), _localSessionPreset, StringComparison.OrdinalIgnoreCase);

        private bool IsPairedTarget => AccountScope.IsLanAgentPaired(MatchAccount(UserBox.Text));

        private string CurrentWindowsUser()
        {
            string user = UserBox.Text.Trim();
            return user == PrimaryLabel ? SessionService.CurrentUser : SessionService.BareName(user);
        }

        private void UserBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || !_ready) return;
            if (MatchAccount(UserBox.Text)?.Id != _targetAccountId) _targetAccountId = "";
            ClearError();          // 用户开始改输入 → 收起上次的错误提示
            UpdateHints();
        }

        /// <summary>
        /// 点右侧下拉按钮：弹出已保存账号的菜单，选中后填入用户名。
        /// 左侧是普通 TextBox，任何时候都能自由输入；
        /// 这个按钮只是"从已有账号里挑一个"的快捷方式。
        /// </summary>
        private void UserDrop_Click(object sender, RoutedEventArgs e)
        {
            UserPopupList.Children.Clear();
            var primary = QuickActionPlan.ConfiguredPrimaryAccount(_cfg);
            UserPopupList.Children.Add(BuildAccountRow(primary?.Id ?? QuickActionPlan.PrimaryId, PrimaryLabel,
                primary == null ? PrimaryLabel : $"{primary.Caption} · {primary.UserName}"));
            foreach (var account in _accounts.Where(account => !AccountScope.IsPrimaryUser(account, _cfg)))
                UserPopupList.Children.Add(BuildAccountRow(account.Id, account.UserName,
                    (string.IsNullOrWhiteSpace(account.DisplayName) ? account.UserName : $"{account.DisplayName} · {account.UserName}")
                    + (AccountScope.IsLanAgentPaired(account) ? " · 局域网" : "")));

            UserPopup.IsOpen = true;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (UserPopup.IsOpen && UserPopupList.Children[0] is Button first) first.Focus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        private void UserPopup_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            UserPopup.IsOpen = false;
            UserDropButton.Focus();
        }

        private Button BuildAccountRow(string id, string user, string label)
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)FindResource("DesktopLink"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 7, 10, 7)
            };
            button.Click += (_, _) =>
            {
                _targetAccountId = id;
                UserBox.Text = user;
                UpdateHints();
                UserPopup.IsOpen = false;
                UserBox.Focus();
            };
            return button;
        }

        /// <summary>上一次自动生成的名称（用于判断用户是否手动改过）。</summary>
        private string _lastAutoName = "";

        /// <summary>
        /// 按当前选择拼自动名称，例如：
        ///   A2 打开 BetterGIGI
        ///   A2 一条龙 启动
        ///   A2 配置组 CD采集-全采集
        ///   A2 启动
        /// </summary>
        private string BuildAutoName(string user)
        {
            string u = SessionService.BareName(user);
            string exe = Path.GetFileNameWithoutExtension((ExeBox.Text ?? "").Trim().Trim('"'));

            switch (_presetIndex)
            {
                case 1:   // 启动
                    return exe.Length > 0 ? (u + " 启动 " + exe) : (u + " 启动");

                case 2:   // 一条龙
                {
                    string d = _oneDragonName;
                    if (string.IsNullOrWhiteSpace(d) && DragonCombo?.SelectedItem is string ds) d = ds;
                    return string.IsNullOrWhiteSpace(d)
                        ? (u + " 一条龙")
                        : (u + " 一条龙 " + d);
                }

                case 3:   // 配置组
                    return _scriptGroups.Count > 0
                        ? (u + " 配置组 " + _scriptGroups[0]
                           + (_scriptGroups.Count > 1 ? " 等" + _scriptGroups.Count + "组" : ""))
                        : (u + " 配置组");

                case 4:   // 自定义
                    return exe.Length > 0 ? (u + " 自定义参数 " + exe) : (u + " 自定义参数");

                default:  // 无参数
                {
                    string kind = KindClose.IsChecked == true ? "关闭"
                                : KindRestart.IsChecked == true ? "重启" : "打开";
                    return exe.Length > 0 ? (u + " " + kind + " " + exe) : (u + " " + kind);
                }
            }
        }

        /// <summary>
        /// 清掉红色错误提示。
        /// ★ 原来错误只在"保存"时清除，用户改完东西后那条警告还挂着，
        ///   看起来像一直有错。现在任何输入变化都会把它收起来。
        /// </summary>
        private void ClearError()
        {
            try
            {
                if (ErrorText != null) ErrorText.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        private void UpdateHints()
        {
            if (!_ready || _loading) return;
            string user = (UserBox.Text ?? "").Trim();
            var acc = MatchAccount(user);
            bool paired = AccountScope.IsLanAgentPaired(acc);
            bool local = RdpSessionOperation.UsesLocalSession(acc?.RdpHost, paired);

            if (paired)
                UserHint.Text = "在「" + acc!.Caption + "」的局域网代理中执行。请填写目标电脑上已授权的 .exe 完整路径。" +
                    (CurrentKind == ActionKind.Close ? "" : " 打开程序时沿用配对设备的 EXE 启动方式。");
            else if (user == PrimaryLabel || AccountScope.IsPrimaryUser(user, _cfg))
                UserHint.Text = "在当前主账号的 Windows 会话中执行。";
            else if (acc != null)
                UserHint.Text = "使用该 Windows 账号当前的会话。";

            else
            {
                UserHint.Text = user.Length == 0
                    ? "输入 Windows 用户名（不带域名），已有的账号会自动带出。"
                    : "账号：" + user + " —— 保存后请到通用设置中配置凭据。";
                UserHint.Foreground = UiBrush.Get("TextMuted");
            }

            var localPickerVisibility = paired ? Visibility.Collapsed : Visibility.Visible;
            PickBgiButton.Visibility = BrowseExeButton.Visibility = PickRunningButton.Visibility = localPickerVisibility;
            ProgramPathHint.Visibility = local && CurrentKind == ActionKind.Launch ? Visibility.Visible : Visibility.Collapsed;
            if (paired && _newTaskIds.Contains(_tasks[_taskIndex].Values.Id)) StopBgiCheck.IsChecked = false;
            if (paired && (CloseGenshinCheck.IsChecked == true ||
                CurrentKind == ActionKind.Launch && StopBgiCheck.IsChecked == true))
                UserHint.Text += " 请取消自动清理选项。";
            StopBgiCheck.IsEnabled = !paired || StopBgiCheck.IsChecked == true;
            CloseGenshinCheck.IsEnabled = !paired || CloseGenshinCheck.IsChecked == true;
            StopWaitBox.IsEnabled = !paired;
            UpdateBgiQueueUi();
            var queueMode = CurrentBgiQueueMode;
            bool batchFile = IsBatchProgram;
            LegacyBgiPreparation.Visibility = queueMode == BgiQueueMode.Off && (!local || SupportsBgiPreparation)
                ? Visibility.Visible : Visibility.Collapsed;
            ProgramLaunchPanel.Visibility = local && CurrentKind != ActionKind.Close && queueMode == BgiQueueMode.Off
                ? Visibility.Visible : Visibility.Collapsed;
            if (batchFile == ProgramLaunchBox.IsEnabled)
            {
                _loading = true;
                try
                {
                    ProgramLaunchBox.IsEnabled = !batchFile;
                    ProgramLaunchBox.SelectedValue = batchFile ? ProgramLaunchMode.HiddenBat : _lastExecutableLaunchMode;
                }
                finally { _loading = false; }
            }

            // ★ 自动命名：名称空着或还是上次自动生成的就跟着刷新，
            //   这样"选一条龙 / 选配置组 / 换动作类型"之后名字都会自动变，
            //   用户手动改过的名字则不会被覆盖。
            if (_tasks.Count == 1 && user.Length > 0)
            {
                string auto = BuildAutoName(user);
                if (string.IsNullOrWhiteSpace(NameBox.Text) || NameBox.Text == _lastAutoName)
                {
                    if (NameBox.Text != auto) NameBox.Text = auto;
                    _lastAutoName = auto;
                }
            }

            UpdateCommandHint();
            if (_currentTaskSummary?.Parent is Button current)
            {
                string title = $"{_taskIndex + 1}. {FormatTask(user, ExeBox.Text.Trim().Trim('"'), CurrentKind)}";
                _currentTaskSummary.Text = title;
                current.ToolTip = title;
                System.Windows.Automation.AutomationProperties.SetName(current, title);
            }
        }

        private void UpdateCommandHint()
        {
            string user = CurrentWindowsUser();
            var mode = CurrentBgiQueueMode;
            bool savedCommand = _tasks.Count > 1 || IsPairedTarget || UserBox.Text.Trim() == PrimaryLabel
                || (mode == BgiQueueMode.Off && CurrentKind != ActionKind.Close && CurrentLaunchMode != ProgramLaunchMode.ChildProcess)
                || (CurrentKind != ActionKind.Close && WorkingDirectoryBox.Text.Trim().Length > 0)
                || AccountScope.IsPrimaryUser(user, _cfg);
            CopyCmdButton.Visibility = savedCommand || mode == BgiQueueMode.Off ? Visibility.Visible : Visibility.Collapsed;
            string arguments = BuildArguments();
            if (savedCommand)
            {
                CmdHint.Text = CommandBuilder.ForSavedAction(_result.Id,
                    _tasks.Count > 1 ? ActionKind.Launch : CurrentKind);
            }
            else
                CmdHint.Text = mode == BgiQueueMode.Off
                    ? CommandBuilder.ForTarget(user, string.IsNullOrWhiteSpace(ExeBox.Text) ? "程序路径" : ActionService.ResolveProgramPath(ExeBox.Text),
                        CurrentKind, null, arguments)
                    : BgiQueueModePresentation.Label(mode) + " · " + arguments;
        }

        // ── 启动参数／预设 ───────────────────────────────────────────────────

        /// <summary>反推已有参数属于哪个预设。</summary>
        private void ApplyExistingArgs(string? args)
        {
            string raw = (args ?? "").Trim();
            if (!IsBgiProgram)
            {
                _presetIndex = 4;
                ArgsBox.Text = raw;
                return;
            }
            if (raw.Length == 0)
            {
                _presetIndex = 0;
                return;
            }

            if (BgiTaskArguments.TryParseNamedTask(raw, out var dragon, out var groups))
            {
                _oneDragonName = dragon ?? "";
                _scriptGroups.Clear();
                _scriptGroups.AddRange(groups);
                _presetIndex = dragon == null ? 3 : 2;
                return;
            }

            if (string.Equals(raw, "--startGroups", StringComparison.OrdinalIgnoreCase))
            {
                _scriptGroups.Clear();
                _presetIndex = 3;
                return;
            }

            if (string.Equals(raw, "--startOneDragon", StringComparison.OrdinalIgnoreCase))
            {
                _presetIndex = 2;
                _oneDragonName = "";
                return;
            }

            if (string.Equals(raw, "start", StringComparison.OrdinalIgnoreCase))
            {
                _presetIndex = 1;
                return;
            }

            _presetIndex = 4;
            ArgsBox.Text = raw;
        }

        /// <summary>
        /// 按当前选择切换显示：
        ///   0 无参数   → 只显示"打开/关闭/重启"
        ///   1 一条龙   → 显示一条龙下拉（User 下的 OneDragon 目录）
        ///   2 配置组   → 显示配置组下拉（User 下的 ScriptGroup 目录）
        ///   3 自定义   → 显示参数输入框
        /// </summary>
        private void ApplyPresetUi()
        {
            if (!_ready || PresetCombo == null || ArgsHint == null ||
                ArgsTitle == null || ArgsRow == null) return;

            _buildingArgs = true;
            try
            {
                PresetCombo.SelectedIndex = Math.Max(0, Math.Min(4, _presetIndex));
                PresetCombo.Visibility = IsBgiProgram ? Visibility.Visible : Visibility.Collapsed;

                // 索引：0=无参数 1=启动 2=一条龙 3=配置组 4=自定义
                bool dragon = _presetIndex == 2;
                bool group = _presetIndex == 3;
                bool custom = _presetIndex == 4;

                if (DragonPickShell != null) DragonPickShell.Visibility = dragon ? Visibility.Visible : Visibility.Collapsed;
                if (GroupPickShell != null) GroupPickShell.Visibility = group ? Visibility.Visible : Visibility.Collapsed;
                if (ArgsBox != null)
                {
                    ArgsBox.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
                    ArgsBox.Margin = IsBgiProgram ? new Thickness(8, 0, 0, 0) : new Thickness(0);
                }

                // ★ 选了一条龙 / 配置组时，"打开/关闭/重启"整块隐藏：
                //   这两种方式的语义就是"启动"某个任务，不存在关闭或重启的概念。
                //   隐藏而不是禁用，能省出整栏宽度给下拉列表。
                bool hideKind = dragon || group;
                if (KindShell != null) KindShell.Visibility = hideKind ? Visibility.Collapsed : Visibility.Visible;
                if (KindTitle != null) KindTitle.Visibility = hideKind ? Visibility.Collapsed : Visibility.Visible;

                // ★ 动作隐藏后，把启动参数那栏**横跨整行**：
                //   否则中间还留着 14px 间隔 + 右侧空列，下拉框被限制在半宽，
                //   看起来"没变大"。
                if (ArgsRow != null)
                {
                    Grid.SetColumnSpan(ArgsRow, hideKind ? 3 : 1);
                }

                // 隐藏动作时，强制按"打开"处理，避免残留的"关闭"导致参数被忽略
                if (hideKind && _ready && KindOpen != null)
                {
                    KindOpen.IsChecked = true;
                }

                if (dragon) LoadDragonChoices();
                if (group) LoadGroupChoices();

                // 关闭动作时参数没意义，淡出
                bool argsUsed = CurrentKind != ActionKind.Close;
                ArgsTitle.Opacity = argsUsed ? 1 : 0.4;
                ArgsRow.IsEnabled = argsUsed;
                ArgsRow.Opacity = argsUsed ? 1 : 0.4;
            }
            finally
            {
                _buildingArgs = false;
            }
            UpdateHints();
        }

        private bool CanConfigureBgiQueue
        {
            get
            {
                var account = MatchAccount(UserBox.Text.Trim());
                return RdpSessionOperation.UsesLocalSession(account?.RdpHost, AccountScope.IsLanAgentPaired(account))
                    && CurrentKind == ActionKind.Launch && _presetIndex is 2 or 3
                    && string.Equals(Path.GetFileName(ExeBox.Text.Trim().Trim('"')), "BetterGI.exe",
                        StringComparison.OrdinalIgnoreCase);
            }
        }

        private BgiQueueMode CurrentBgiQueueMode => CanConfigureBgiQueue && BgiQueueCheck?.IsChecked == true
            ? (_tasks[_taskIndex].Values.BgiQueueMode is var stored && Enum.IsDefined(stored) && stored != BgiQueueMode.Off
                ? stored : BgiQueueMode.Preempt)
            : BgiQueueMode.Off;

        private void UpdateBgiQueueUi()
        {
            if (!_ready) return;
            bool eligible = CanConfigureBgiQueue;
            BgiQueuePanel.Visibility = IsBgiProgram ? Visibility.Visible : Visibility.Collapsed;
            if (!eligible && BgiQueueCheck.IsChecked == true)
            {
                _clearingBgiQueue = true;
                try { BgiQueueCheck.IsChecked = false; }
                finally { _clearingBgiQueue = false; }
            }
            BgiQueueCheck.IsEnabled = eligible;
            BgiQueueHint.Text = eligible
                ? "勾选后，任务交给已运行的茶包版 BetterGI。"
                : "选择本机 BetterGI 的一条龙或配置组后可开启。";
            BgiQueueCheck.ToolTip = BgiQueueHint.Text;
            var mode = CurrentBgiQueueMode;
            ArgsHint.Text = _presetIndex switch
            {
                1 => "传入 start：等同于打开 BGI 后点「启动」按钮。",
                2 when mode != BgiQueueMode.Off => "选择要提交的一条龙方案。",
                2 => "传入 --startOneDragon：不选名称则执行 BGI 页面上选定的那条；选了名称则执行指定的一条龙。",
                3 when mode != BgiQueueMode.Off => "此模式只支持一个配置组。",
                3 => "传入 --startGroups 组名1 组名2…：可多选，BGI 会按顺序执行这些配置组。",
                4 => "直接把完整参数写进输入框，程序不再添加任何前缀。",
                _ => "不带任何参数，直接启动程序。"
            };
        }

        private void ActionOptions_Changed(object sender, RoutedEventArgs e)
        {
            if (!_ready || _loading || _clearingBgiQueue) return;
            if (ReferenceEquals(sender, ProgramLaunchBox) && ProgramLaunchBox.SelectedValue is ProgramLaunchMode launchMode)
                _lastExecutableLaunchMode = launchMode;
            UpdateHints();
        }


        /// <summary>加载该账号 UserOneDragon 下的一条龙配置名。</summary>
        private void LoadDragonChoices()
        {
            try
            {
                if (DragonCombo == null) return;
                var names = ListConfigNames("OneDragon");
                DragonCombo.ItemsSource = names;
                if (!string.IsNullOrEmpty(_oneDragonName) && !names.Contains(_oneDragonName))
                {
                    names.Add(_oneDragonName);
                    DragonCombo.ItemsSource = names.ToArray();
                }
                DragonCombo.SelectedItem = string.IsNullOrEmpty(_oneDragonName) ? null : _oneDragonName;
            }
            catch { }
        }

        /// <summary>
        /// 配置组是多选的，这里只刷新摘要文字；
        /// 候选列表在点下拉时按当前 exe 路径现场扫描。
        /// </summary>
        private void LoadGroupChoices()
        {
            try
            {
                RefreshGroupSummary();
            }
            catch { }
        }

        /// <summary>
        /// 列出目标账号 BGI 目录下指定子目录里的配置名（去掉 .json）。
        /// 目录从 ExeBox 的程序路径推出来 —— 即 exe 同级的 User\&lt;sub&gt;。
        /// </summary>
        private List<string> ListConfigNames(string sub)
        {
            var list = new List<string>();
            if (IsPairedTarget) return list;
            try
            {
                string exe = (ExeBox?.Text ?? "").Trim().Trim('"');
                if (exe.Length == 0) return list;

                string? dir = Path.GetDirectoryName(exe);
                if (string.IsNullOrEmpty(dir)) return list;

                string target = Path.Combine(dir, "User", sub);
                if (!Directory.Exists(target)) return list;

                foreach (var f in Directory.GetFiles(target, "*.json"))
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrWhiteSpace(n)) list.Add(n);
                }
                list.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { }
            return list;
        }

        /// <summary>程序路径变化时刷新配置组/一条龙候选（它们都从 exe 同级 User 目录读）。</summary>
        private void ExeBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_buildingArgs || _loading || !_ready) return;
            ClearError();
            if (IsBgiProgram != (PresetCombo.Visibility == Visibility.Visible))
            {
                _buildingArgs = true;
                try
                {
                    if (IsBgiProgram)
                        _presetIndex = string.IsNullOrWhiteSpace(ArgsBox.Text) ? 0 : 4;
                    else if (_presetIndex != 4)
                        ApplyExistingArgs(IsBatchProgram ? BuildArguments() : null);
                }
                finally { _buildingArgs = false; }
                ApplyPresetUi();
                return;
            }
            try
            {
                if (_presetIndex == 2)
                {
                    _buildingArgs = true;
                    LoadDragonChoices();
                }
                else if (_presetIndex == 3) LoadGroupChoices();
            }
            catch { }
            finally { _buildingArgs = false; }
            UpdateHints();
        }

        /// <summary>
        /// BGI 快捷按钮：填入该用户的 BetterGI 路径。
        ///
        /// ★ 首次点击：弹文件选择框，让用户指定 BGI 在哪，
        ///   然后把"用户名 → 路径"记进配置；
        /// ★ 以后点击：同一个用户直接回填记住的路径，不用再选。
        /// ★ 若该用户的 BGI 正在运行，优先用运行中的真实路径（最准）。
        /// </summary>
        private void PickBgi_Click(object sender, RoutedEventArgs e)
        {
            if (IsPairedTarget) return;
            try
            {
                string user = CurrentWindowsUser();

                // ★ 必须先填用户名：BGI 路径是"某个用户的"，不填就无从判断该用谁的。
                //   否则会在所有会话里随便找一个运行中的 BGI 填进来，
                //   造成 A2 的动作被填成 A1 的路径这种串号错误。
                if (user.Length == 0)
                {
                    ShowError("请先填写用户名，再点 BGI 自动填入该用户的程序路径。");
                    try { UserBox?.Focus(); } catch { }
                    return;
                }

                // ① 优先：该用户正在运行的 BetterGI 进程路径
                string running = FindRunningBgiPath(user);
                if (!string.IsNullOrEmpty(running))
                {
                    ExeBox.Text = running;
                    _pendingBgiPaths[user] = running;
                    UpdateHints();
                    return;
                }

                // ② 其次：之前记住的路径
                string saved = _pendingBgiPaths.TryGetValue(user, out string? pending) ? pending : LoadBgiPath(user);
                if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
                {
                    ExeBox.Text = saved;
                    UpdateHints();
                    return;
                }

                // ③ 首次：让用户指定
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = user.Length > 0
                        ? ("指定「" + user + "」的 BetterGI.exe 位置")
                        : "指定 BetterGI.exe 的位置",
                    Filter = "BetterGI (BetterGI.exe)|BetterGI.exe|程序 (*.exe)|*.exe",
                    CheckFileExists = true
                };
                if (dlg.ShowDialog() != true) return;

                ExeBox.Text = dlg.FileName;
                _pendingBgiPaths[user] = dlg.FileName;
                UpdateHints();
            }
            catch (Exception ex)
            {
                ShowError("选择 BGI 路径失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 找**指定用户会话**里正在运行的 BetterGI 路径。
        /// ★ user 为空时直接返回空 —— 绝不跨会话乱拿别人的 BGI，
        ///   否则会把 A1 的路径填给 A2 的动作。
        /// </summary>
        private static string FindRunningBgiPath(string user)
        {
            if (string.IsNullOrWhiteSpace(user)) return "";
            try
            {
                // 先把这个用户对应的会话号查出来，避免在循环里反复 query user
                var sessions = SessionService.QueryAsync().GetAwaiter().GetResult();
                var s = SessionService.Find(sessions, user);
                if (s == null) return "";
                int wantSession = s.Id;

                foreach (var p in System.Diagnostics.Process.GetProcessesByName("BetterGI"))
                {
                    try
                    {
                        if (p.SessionId != wantSession) continue;
                        string? exe = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe)) return exe;
                    }
                    catch { }
                }
            }
            catch { }
            return "";
        }

        /// <summary>按"用户名 → BGI 路径"从配置里读回。</summary>
        private string LoadBgiPath(string user)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(user)) return "";
                // ★ 统一走解析器：手动指定 > 正在运行 > 记忆，避免各处看到不同结果
                return BgiDataCenter.Get(user).ExePath;
            }
            catch { return ""; }
        }

        /// <summary>记住"用户名 → BGI 路径"。</summary>
        private void SaveBgiPath(string user, string path)
        {
            try
            {
                if (user.Length == 0 || string.IsNullOrWhiteSpace(path)) return;
                var cfg = App.Config.Settings;
                // ★ 用户手填 = 明确指定，走 Pin（自动探测之后不再覆盖）
                BgiDataCenter.SetPath(user, path);
            }
            catch { }
        }

        private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready || _buildingArgs) return;
            if (PresetCombo.SelectedIndex < 0) return;
            _presetIndex = PresetCombo.SelectedIndex;
            ApplyPresetUi();
        }

        private void DragonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_buildingArgs) return;
            if (DragonCombo.SelectedItem is string s) _oneDragonName = s;
            UpdateHints();
        }

        private void ArgsBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_buildingArgs) return;
            UpdateHints();
        }

        /// <summary>
        /// 点"配置组"右侧下拉：弹出可勾选列表（BGI 支持一次传多个组名，空格分隔）。
        /// </summary>
        private void GroupPick_Click(object sender, RoutedEventArgs e)
        {
            GroupPopupList.Children.Clear();

            var names = ListConfigNames("ScriptGroup");
            if (names.Count == 0)
            {
                GroupPopupList.Children.Add(new TextBlock
                {
                    Text = "没有找到配置组（请先确认上面的程序路径是 BetterGI.exe）",
                    FontSize = 11.5,
                    Margin = new Thickness(10, 8, 10, 8),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = UiBrush.Get("TextMuted")
                });
            }
            else
            {
                foreach (var n in names)
                {
                    var cb = new CheckBox
                    {
                        Content = n,
                        FontSize = 12,
                        Margin = new Thickness(9, 5, 9, 5),
                        IsChecked = _scriptGroups.Contains(n),
                        Foreground = UiBrush.Get("TextPrimary")
                    };
                    string captured = n;
                    cb.Checked += (_, __) =>
                    {
                        if (!_scriptGroups.Contains(captured)) _scriptGroups.Add(captured);
                        RefreshGroupSummary();
                    };
                    cb.Unchecked += (_, __) =>
                    {
                        _scriptGroups.Remove(captured);
                        RefreshGroupSummary();
                    };
                    GroupPopupList.Children.Add(cb);
                }
            }

            GroupPopup.IsOpen = true;
        }

        /// <summary>刷新"已选配置组"的摘要文字。</summary>
        private void RefreshGroupSummary()
        {
            try
            {
                if (GroupSummary == null) return;
                GroupSummary.Text = _scriptGroups.Count == 0
                    ? "（未选择）"
                    : string.Join("  ", _scriptGroups);
                UpdateHints();
            }
            catch { }
        }

        /// <summary>
        /// 拼出最终传给 BGI 的命令行参数（依据官方文档
        /// bettergi.com/feats/command/introduce.html）：
        ///
        ///   无参数     → ""
        ///   启动       → "start"
        ///   一条龙     → "--startOneDragon"（不带名称 = 执行页面上选定的那条）
        ///                "--startOneDragon 配置名称"（指定，需 0.45.3+）
        ///   配置组     → "--startGroups 组名1 组名2 …"（多个用空格分隔）
        ///   自定义     → 原样
        /// </summary>
        private string BuildArguments()
        {
            switch (_presetIndex)
            {
                case 1:
                    // 启动：等同双击后点「启动」按钮
                    return "start";

                case 2:
                {
                    string dragon = _oneDragonName;
                    if (string.IsNullOrWhiteSpace(dragon) && DragonCombo?.SelectedItem is string ds) dragon = ds;
                    // 不填名称时 BGI 会用页面上选定的那条，合法
                    return string.IsNullOrWhiteSpace(dragon)
                        ? "--startOneDragon"
                        : "--startOneDragon " + Quote(dragon.Trim());
                }

                case 3:
                {
                    if (_scriptGroups.Count == 0) return "--startGroups";
                    var parts = new List<string>();
                    foreach (var g in _scriptGroups) parts.Add(Quote(g));
                    return "--startGroups " + string.Join(" ", parts);
                }

                case 4:
                    return (ArgsBox.Text ?? "").Trim();

                default:
                    return "";
            }
        }

        private ActionKind CurrentKind =>
            KindClose.IsChecked == true ? ActionKind.Close :
            KindRestart.IsChecked == true ? ActionKind.Restart : ActionKind.Launch;

        private bool IsBatchProgram => SystemLauncher.IsBatchFile(ExeBox.Text.Trim().Trim('"'));

        private bool IsBgiProgram => ActionService.IsBgiProgram(ExeBox.Text);

        private bool SupportsBgiPreparation => IsBgiProgram || IsBatchProgram;

        private ProgramLaunchMode CurrentLaunchMode => IsBatchProgram ? ProgramLaunchMode.HiddenBat
            : ProgramLaunchBox.SelectedValue is ProgramLaunchMode mode ? mode : ProgramLaunchMode.ChildProcess;

        private void Kind_Checked(object sender, RoutedEventArgs e)
        {
            // XAML 解析阶段（IsChecked="True" 写在标记里）也可能触发，此时其它控件还是 null
            if (_loading || KindOpen == null || KindClose == null || KindRestart == null) return;
            if (UserBox == null || NameBox == null || CmdHint == null) return;

            if (sender == KindOpen) { KindClose.IsChecked = false; KindRestart.IsChecked = false; }
            else if (sender == KindClose) { KindOpen.IsChecked = false; KindRestart.IsChecked = false; }
            else if (sender == KindRestart) { KindOpen.IsChecked = false; KindClose.IsChecked = false; }

            if (ArgsRow != null)
            {
                bool argsUsed = CurrentKind != ActionKind.Close;
                ArgsTitle.Opacity = argsUsed ? 1 : 0.4;
                ArgsRow.IsEnabled = argsUsed;
                ArgsRow.Opacity = argsUsed ? 1 : 0.4;
            }
            UpdateHints();
        }

        // ── 选择程序 ─────────────────────────────────────────────────────────

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            if (IsPairedTarget) return;
            bool canBrowseBatch = RdpSessionOperation.UsesLocalSession(MatchAccount(UserBox.Text.Trim())?.RdpHost, false);
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = canBrowseBatch ? "选择本机程序或批处理脚本" : "选择程序（路径必须在目标用户那边也存在）",
                Filter = canBrowseBatch
                    ? "程序和批处理 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|程序 (*.exe)|*.exe|批处理 (*.bat;*.cmd)|*.bat;*.cmd"
                    : "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                CheckFileExists = false
            };
            if (File.Exists(ExeBox.Text))
                dlg.InitialDirectory = Path.GetDirectoryName(ExeBox.Text);

            if (dlg.ShowDialog() == true)
            {
                if (SystemLauncher.IsBatchFile(dlg.FileName))
                {
                    if (!canBrowseBatch || !ActionService.IsLocalBatchPath(dlg.FileName) || !File.Exists(dlg.FileName))
                    {
                        ShowError("请选择本机磁盘上已存在的批处理脚本。");
                        return;
                    }
                    KindOpen.IsChecked = true;
                }
                ExeBox.Text = dlg.FileName;
                if (string.IsNullOrWhiteSpace(NameBox.Text)) { NameBox.Clear(); UpdateHints(); }
            }
        }

        private void PickRunning_Click(object sender, RoutedEventArgs e)
        {
            if (IsPairedTarget) return;
            string user = CurrentWindowsUser();
            if (user.Length == 0)
            {
                ShowError("请先填写用户名，才能读取该用户正在运行的程序。");
                return;
            }

            var picker = new ProcessPickerWindow(user) { Owner = this };
            if (picker.ShowDialog() == true && picker.Selected != null)
            {
                string path = string.IsNullOrEmpty(picker.Selected.ExePath)
                    ? picker.Selected.Name
                    : picker.Selected.ExePath;
                ExeBox.Text = path;
                if (string.IsNullOrWhiteSpace(NameBox.Text)) UpdateHints();
            }
        }

        // ── 保存 ─────────────────────────────────────────────────────────────

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            ClearError();
            CaptureTask();

            var newAccounts = new Dictionary<string, Account>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _tasks.Count; i++)
            {
                var task = _tasks[i];
                string? error = ValidateTask(task);
                if (error != null)
                {
                    LoadTask(i);
                    ShowError(_tasks.Count == 1 ? error : $"任务 {i + 1}：{error}");
                    return;
                }

                var values = task.Values;
                if (values.AccountId.Length > 0) continue;
                string user = SessionService.BareName(task.UserText);
                if (!newAccounts.TryGetValue(user, out var account))
                {
                    account = new Account { UserName = user };
                    newAccounts.Add(user, account);
                }
            }

            foreach (var task in _tasks)
                if (task.Values.AccountId.Length == 0)
                    task.Values.AccountId = newAccounts[SessionService.BareName(task.UserText)].Id;
            _cfg.Accounts.AddRange(newAccounts.Values);
            foreach (var (user, path) in _pendingBgiPaths)
                if (_tasks.Any(task => !_accounts.Any(account => account.Id == task.Values.AccountId && AccountScope.IsLanAgentPaired(account))
                    && string.Equals(task.UserText == PrimaryLabel ? SessionService.CurrentUser :
                    SessionService.BareName(task.UserText), user, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(task.Values.ExePath, path, StringComparison.OrdinalIgnoreCase)))
                    SaveBgiPath(user, path);

            _result.Name = string.IsNullOrWhiteSpace(NameBox.Text)
                ? _tasks.Count == 1 ? BuildAutoName(UserBox.Text.Trim()) : "批量快捷动作"
                : NameBox.Text.Trim();
            string name = _result.Name;
            int suffix = 2;
            while (_cfg.Actions.Any(action => action.Id != _result.Id &&
                string.Equals(action.Name, _result.Name, StringComparison.OrdinalIgnoreCase)))
                _result.Name = $"{name} ({suffix++})";

            if (_tasks.Count == 1)
            {
                var task = _tasks[0].Values;
                _result.AccountId = task.AccountId;
                _result.ExePath = task.ExePath;
                _result.Arguments = task.Arguments;
                _result.WorkingDirectory = task.WorkingDirectory;
                _result.Kind = task.Kind;
                _result.LaunchMode = task.LaunchMode;
                _result.LaunchModeExplicit = task.LaunchModeExplicit;
                _result.BgiQueueMode = task.BgiQueueMode;
                _result.ResumeAfterPreempt = task.ResumeAfterPreempt;
                _result.DelaySeconds = task.DelaySeconds;
                _result.UseDesktopBgiHelper = task.UseDesktopBgiHelper;
                _result.StopBgiFirst = task.StopBgiFirst;
                _result.CloseGenshin = task.CloseGenshin;
                _result.StopWaitSeconds = task.StopWaitSeconds;
            }
            else
                _result.Steps = _tasks.Select(task => task.Values).ToList();

            DialogResult = true;
        }

        private string? ValidateTask(TaskDraft task)
        {
            if (SessionService.BareName(task.UserText).Length == 0) return "请选择或填写目标账号。";
            var values = task.Values;
            if (values.ExePath.Length == 0) return "请选择或填写要操作的程序路径。";
            var target = _accounts.FirstOrDefault(account => account.Id == values.AccountId);
            if (!ActionService.TryResolveWorkingDirectory(values.WorkingDirectory, out _))
                return ActionService.InvalidWorkingDirectory;
            if (SystemLauncher.IsBatchFile(values.ExePath))
            {
                if (values.Kind != ActionKind.Launch) return "批处理脚本仅支持打开。关闭或重启时请选择实际运行的程序。";
                if (!RdpSessionOperation.UsesLocalSession(target?.RdpHost, AccountScope.IsLanAgentPaired(target)) ||
                    !ActionService.IsLocalBatchPath(values.ExePath))
                    return "请选择本机磁盘上的 .bat 或 .cmd 完整路径。";
            }
            if (values.AccountId.Length == 0 && !IsLocalSessionPreset(task.UserText) && _accounts.Any(account => AccountScope.IsLanAgentPaired(account) &&
                string.Equals(SessionService.BareName(account.UserName), SessionService.BareName(task.UserText), StringComparison.OrdinalIgnoreCase)))
                return "请从账号列表选择局域网目标。";
            if (_accounts.Any(account => account.Id == values.AccountId && AccountScope.IsLanAgentPaired(account)))
            {
                if (!Path.IsPathFullyQualified(values.ExePath) || !string.Equals(Path.GetExtension(values.ExePath), ".exe", StringComparison.OrdinalIgnoreCase))
                    return "请填写目标电脑上已授权的 .exe 完整路径。";
                if (values.BgiQueueMode != BgiQueueMode.Off || values.CloseGenshin || values.Kind == ActionKind.Launch && values.StopBgiFirst)
                    return "局域网快捷动作支持打开、关闭和重启。请取消茶包助手接口及自动清理选项。";
            }
            if (values.BgiQueueMode == BgiQueueMode.Off) return null;
            if (!string.Equals(Path.GetFileName(values.ExePath), "BetterGI.exe", StringComparison.OrdinalIgnoreCase))
                return "茶包助手接口需要选择 BetterGI.exe。";
            if (!BgiTaskArguments.TryParseNamedTask(values.Arguments, out _, out var groups))
                return "请选择一条龙方案或配置组。";
            return groups.Length > 1 ? "茶包助手接口只支持一个配置组。" : null;
        }

        private void CopyCmd_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(CmdHint.Text);
                CmdHint.ToolTip = "已复制";
            }
            catch { }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        private void ShowError(string msg)
        {
            ErrorText.Text = "⚠ " + msg;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
