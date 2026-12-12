using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

#if COOP_DOGFOOD_MODULE
using SoulLink.Views;
namespace SoulLink.Plugins.CoopDogfood;
#else
namespace SoulLink.Views;
#endif

internal sealed partial class CoopMainOnlineSettingsControl : StackPanel
{
    private sealed record Target(CoopMainOnlineKey Key, string AccountId, string UserName, string SoloGroup);
    private sealed record JoinOption(string Label, CoopMainOnlineJoinWhen Value);
    private sealed record ActionOption(string Label, CoopMainOnlineAction Value, bool Available);

    private readonly StackPanel _inputs = new();
    private readonly CheckBox _enabled = new() { Content = "启用每日狗粮排程", Margin = new(0, 0, 0, 8) };
    private readonly ComboBox _solo = ActionPicker();
    private readonly ComboBox _soloDragon = ActionPicker();
    private readonly TextBox _time = new() { Width = 115, MaxLength = 8 };
    private readonly TextBox _step = new() { Width = 115, MaxLength = 10 };
    private readonly TextBox _reset = new() { Width = 115, MaxLength = 3 };
    private readonly ComboBox _join = new()
    {
        MinWidth = 220, DisplayMemberPath = nameof(JoinOption.Label), SelectedValuePath = nameof(JoinOption.Value),
        ItemsSource = new JoinOption[]
        {
            new("立即上线", CoopMainOnlineJoinWhen.Immediate),
            new("后续任务完成后上线", CoopMainOnlineJoinWhen.AfterTask),
            new("匹配新的 BetterGI 日志后上线", CoopMainOnlineJoinWhen.AfterLog),
        }
    };
    private readonly ComboBox _beforeJoin = ActionPicker();
    private readonly ComboBox _whileWaiting = ActionPicker();
    private readonly ComboBox _afterHostedRide = ActionPicker();
    private readonly ComboBox _onHostedRideFailure = ActionPicker();
    private readonly ComboBox _onRouteB = ActionPicker();
    private readonly TextBox _logPattern = new() { Width = 280, MaxLength = 256 };
    private readonly FrameworkElement _beforeJoinRow;
    private readonly FrameworkElement _logRow;
    private readonly Button _generate = new() { Content = "生成自动化任务" };
    private readonly Button _open = new() { Content = "打开自动化任务" };
    private readonly Button _clear = new() { Content = "清空累计延后" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly TextBlock _feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private Target? _target;
    private bool _busy;
    private bool _loaded;
    private bool _linkedFlow;
    private AutomationFlow? _recovery;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal CoopMainOnlineSettingsControl()
    {
        Visibility = Visibility.Collapsed;
        Focusable = false;
        Children.Add(_inputs);
        _inputs.Children.Add(_enabled);
        _inputs.Children.Add(Field("单机狗粮配置组", _solo));
        _inputs.Children.Add(Field("通过一条龙启动（可选）", _soloDragon));
        _inputs.Children.Add(Field("每日启动时间（时:分:秒）", _time));
        _inputs.Children.Add(Field("每天增加的延后秒数", _step));
        _inputs.Children.Add(Field("累计多少天后重置（0 为不重置）", _reset));
        _inputs.Children.Add(Heading("单机组跑完后的路线 A"));
        _inputs.Children.Add(Field("加入联机大厅的时机", _join));
        _beforeJoinRow = Field("上线前运行的任务（可选）", _beforeJoin);
        _logRow = Field("新日志包含的文字", _logPattern);
        _inputs.Children.Add(_beforeJoinRow);
        _inputs.Children.Add(_logRow);
        _inputs.Children.Add(Field("确认上线后等车时运行（可选）", _whileWaiting));
        _inputs.Children.Add(Field("本车联机完成并下线后运行（可选）", _afterHostedRide));
        _inputs.Children.Add(Field("炸车后等车或冻结时运行（可选）", _onHostedRideFailure));
        const string recovery = "确认炸车后会自动补上线，不选任务也会补。仍在等车时运行一次，分车优先。若本车导致角色冻结，只离线运行一次。";
        var recoveryHint = new TextBlock { Text = recovery, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 4) };
        recoveryHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _inputs.Children.Add(recoveryHint);
        _inputs.Children.Add(Heading("单机组跑完后的路线 B（不上线）"));
        _inputs.Children.Add(Field("跑完后运行（可选）", _onRouteB));

        var buttons = new WrapPanel { Margin = new(0, 8, 0, 0) };
        foreach (var button in new[] { _generate, _open, _clear })
        {
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Margin = new(0, 0, 8, 4);
            buttons.Children.Add(button);
        }
        Children.Add(buttons);
        foreach (var block in new[] { _status, _feedback })
            block.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetHelpText(_solo, "选择当前 Windows 会话中执行单机狗粮的 BetterGI 配置组。");
        AutomationProperties.SetHelpText(_soloDragon, "启动所选一条龙，并按其中的配置组顺序运行。完成判断以所选单机狗粮配置组为准。");
        AutomationProperties.SetHelpText(_onHostedRideFailure, "适用于本轮每日排程发出的车次。" + recovery);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_feedback, AutomationLiveSetting.Polite);
        Children.Add(_status);
        Children.Add(_feedback);

        _join.SelectionChanged += (_, _) => UpdateJoinFields();
        _solo.SelectionChanged += (_, _) => UpdateGenerateState();
        _solo.DropDownOpened += (_, _) => RefreshActions();
        _soloDragon.DropDownOpened += (_, _) => RefreshActions();
        _afterHostedRide.DropDownOpened += (_, _) => RefreshActions();
        _onHostedRideFailure.DropDownOpened += (_, _) => RefreshActions();
        UpdateJoinFields();
        _generate.Click += (_, _) => Generate();
        _open.Click += (_, _) => OpenFlow();
        _clear.Click += (_, _) => ClearDelay();
        _enabled.Click += (_, _) => ToggleAutomaticRun();
        InitializeSoloDetection();
    }

    partial void InitializeSoloDetection();
    partial void ResetSoloDetection();
    partial void VerifyDetectedSolo(string name, ref bool valid);

    private CoopMainOnlineJoinWhen JoinWhen => _join.SelectedValue is CoopMainOnlineJoinWhen value ? value : CoopMainOnlineJoinWhen.Immediate;

    internal void SetSeat(CoopMainOnlineKey? key, Account? account, string? soloGroup)
    {
        var target = key is { } planKey && account != null
            ? new Target(planKey, account.Id, account.UserName, soloGroup ?? "") : null;
        Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        if (target != _target)
        {
            bool sameFlow = target != null && _target is { } previous && target.Key == previous.Key &&
                target.AccountId == previous.AccountId && target.UserName == previous.UserName;
            _target = target;
            if (target == null) return;
            if (!sameFlow || !_loaded)
            {
                _linkedFlow = false;
                LoadSettings(target);
            }
        }
        RefreshStatus();
    }

    private void LoadSettings(Target target)
    {
        ResetSoloDetection();
        SetFeedback("");
        _loaded = false;
        try
        {
            _recovery = CoopMainOnlineRuntime.FindFlow(target.Key) == null
                ? CoopMainOnlineRuntime.RecoverySource(target.Key, target.AccountId) : null;
            var preview = _recovery == null ? null : CoopMainOnlineRuntime.RecoveryPreview(_recovery, target.Key, target.AccountId);
            var settings = preview ?? CoopMainOnlineRuntime.Settings(target.Key, target.AccountId, target.SoloGroup);
            _inputs.Visibility = _recovery != null && preview == null ? Visibility.Collapsed : Visibility.Visible;
            _enabled.IsChecked = settings.Enabled;
            _time.Text = settings.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            _step.Text = settings.StepSeconds.ToString(CultureInfo.InvariantCulture);
            _reset.Text = settings.ResetDays.ToString(CultureInfo.InvariantCulture);
            _join.SelectedValue = settings.JoinWhen;
            _logPattern.Text = settings.JoinLogPattern;
            var actions = ReadActions(target.UserName);
            LoadSoloGroups(actions, settings.SoloGroup);
            LoadSoloDragons(actions, settings.SoloDragon);
            LoadActions(_beforeJoin, actions, settings.BeforeJoin);
            LoadActions(_whileWaiting, actions, settings.WhileWaiting);
            LoadActions(_afterHostedRide, actions, settings.AfterHostedRide);
            LoadActions(_onHostedRideFailure, actions, settings.OnHostedRideFailure);
            LoadActions(_onRouteB, actions, settings.OnRouteB);
            _loaded = true;
        }
        catch (Exception ex) when (IsStorageError(ex)) { SetFeedback("狗粮排程暂时无法读取。"); }
    }

    internal void RefreshActions()
    {
        if (_target is not { } target || _busy || !_loaded) return;
        var actions = ReadActions(target.UserName);
        LoadSoloGroups(actions, ReadAction(_solo).Name);
        LoadSoloDragons(actions, ReadAction(_soloDragon).Name);
        foreach (var picker in new[] { _beforeJoin, _whileWaiting, _afterHostedRide, _onHostedRideFailure, _onRouteB })
            LoadActions(picker, actions, ReadAction(picker));
    }

    internal void RefreshStatus()
    {
        if (_target is not { } target) return;
        _inputs.IsEnabled = _loaded && !_busy && _recovery == null;
        UpdateGenerateState();
        try
        {
            var flow = CoopMainOnlineRuntime.FindFlow(target.Key);
            bool hasFlow = flow?.AccountId == target.AccountId;
            var plan = hasFlow ? CoopMainOnlineRuntime.ReadSchedule(target.Key) : null;
            if (!_busy)
            {
                if (hasFlow) _enabled.IsChecked = flow is { Enabled: true, Paused: false };
                else if (_linkedFlow) _enabled.IsChecked = false;
                _linkedFlow = hasFlow;
            }
            _generate.Content = _recovery != null ? "拆分并修复原排程" : App.IsCoopClient ? "保存大号排程" : hasFlow ? "更新自动化任务" : "生成自动化任务";
            _open.IsEnabled = !_busy && hasFlow;
            _clear.IsEnabled = !_busy && plan?.HasDelay == true;
            var status = plan switch
            {
                { Enabled: true, NextAt: { } next, NextDelaySeconds: var delay } =>
                    $"下次启动单机狗粮 {next:yyyy-MM-dd HH:mm:ss}，累计延后 {delay} 秒。",
                { Enabled: true } => "当前暂无可安排的下次启动时间。",
                { Enabled: false } => "狗粮排程已停用。",
                _ when _recovery != null => $"「{_recovery.DisplayName}」包含失效的联机安排。修复会保留原定时、启停状态和其他任务，今天已触发的安排不会重跑。",
                _ when hasFlow => "狗粮排程正在刷新运行状态。",
                _ => App.IsCoopClient ? "尚未保存大号排程。" : "还没有生成自动化任务。"
            };
            SetLiveText(_status, status);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _open.IsEnabled = _clear.IsEnabled = false;
            SetLiveText(_status, "狗粮排程暂时无法读取。");
        }
    }

    private void UpdateJoinFields()
    {
        _beforeJoinRow.Visibility = JoinWhen == CoopMainOnlineJoinWhen.AfterTask ? Visibility.Visible : Visibility.Collapsed;
        _logRow.Visibility = JoinWhen == CoopMainOnlineJoinWhen.AfterLog ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateGenerateState() => _generate.IsEnabled = _loaded && !_busy &&
        (_recovery != null || _solo.SelectedItem is ActionOption { Available: true, Value.Kind: CoopMainOnlineActionKind.Group });

    private void Generate()
    {
        if (_busy || _target is not { } target) return;
        if (_recovery is { } source)
        {
            Pending = ChangeAsync(target, async () =>
            {
                await CoopMainOnlineRuntime.RecoverAsync(target.Key, target.AccountId, source);
                if (_target == target) LoadSettings(target);
                return "已恢复独立联机排程，原流程中的其他任务已保留。";
            });
            return;
        }
        if (!PlcSchedule.TryReadClock(_time.Text, out var time))
        {
            Invalid(_time, "时间请填写 HH:mm 或 HH:mm:ss。");
            return;
        }
        if (!int.TryParse(_step.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int step))
        {
            Invalid(_step, "每天增加的延后秒数必须是非负整数。");
            return;
        }
        if (!int.TryParse(_reset.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int reset) || reset > 999)
        {
            Invalid(_reset, "重置天数请填写 0 到 999 之间的整数。");
            return;
        }

        RefreshActions();
        if (_solo.SelectedItem is not ActionOption { Available: true, Value.Kind: CoopMainOnlineActionKind.Group } solo)
        {
            Invalid(_solo, "请选择当前会话中可用的单机狗粮配置组。");
            return;
        }
        bool soloValid = true;
        VerifyDetectedSolo(solo.Value.Name, ref soloValid);
        if (!soloValid)
        {
            Invalid(_solo, "一条龙的配置已变更，请重新选择单机狗粮配置组。");
            return;
        }
        var before = ReadAction(_beforeJoin);
        var keyword = _logPattern.Text.Trim();
        if (JoinWhen == CoopMainOnlineJoinWhen.AfterLog && keyword.Length == 0)
        {
            Invalid(_logPattern, "请填写新日志需要包含的文字。");
            return;
        }

        foreach (var picker in new[] { _soloDragon, _beforeJoin, _whileWaiting, _afterHostedRide, _onHostedRideFailure, _onRouteB })
        {
            if (picker.IsVisible && picker.SelectedItem is ActionOption { Available: false })
            {
                Invalid(picker, "任务已经从此会话的 BetterGI 配置中移除，请重新选择。");
                return;
            }
        }

        var settings = new CoopMainOnlineSettings(_enabled.IsChecked == true, TimeOnly.FromTimeSpan(time), step, reset)
        {
            SoloGroup = solo.Value.Name,
            SoloDragon = ReadAction(_soloDragon).Name,
            JoinWhen = JoinWhen,
            BeforeJoin = before,
            JoinLogPattern = keyword,
            WhileWaiting = ReadAction(_whileWaiting),
            AfterHostedRide = ReadAction(_afterHostedRide),
            OnHostedRideFailure = ReadAction(_onHostedRideFailure),
            OnRouteB = ReadAction(_onRouteB)
        };
        Pending = ChangeAsync(target, async () =>
        {
            var flow = await CoopMainOnlineRuntime.GenerateAsync(target.Key, target.AccountId, settings);
            return App.IsCoopClient ? "大号排程已保存。" : $"自动化任务「{flow.DisplayName}」已保存。";
        });
    }

    private void ClearDelay()
    {
        if (_busy || _target is not { } target) return;
        Pending = ChangeAsync(target, async () => await CoopMainOnlineRuntime.ClearDelayAsync(target.Key)
            ? "已清空累计延后。" : "当前没有累计延后。");
    }

    private void ToggleAutomaticRun()
    {
        if (_busy || _target is not { } target || CoopMainOnlineRuntime.FindFlow(target.Key) is not { } flow || flow.AccountId != target.AccountId) return;
        bool enabled = _enabled.IsChecked == true;
        Pending = ChangeAsync(target, async () =>
        {
            await FlowRunner.SetAutomaticRunAsync(App.Config, flow.Id, target.AccountId, enabled);
            return enabled ? "已启用每日狗粮排程。" : "已停用每日狗粮排程。";
        });
    }

    private async Task ChangeAsync(Target target, Func<Task<string>> change)
    {
        _busy = true;
        SetFeedback("");
        RefreshStatus();
        try
        {
            string feedback = await change();
            if (_target == target) SetFeedback(feedback);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is ArgumentException or InvalidOperationException)
        {
            if (_target == target)
                SetFeedback(IsStorageError(ex) ? "狗粮排程暂时无法保存。" : ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private void OpenFlow()
    {
        if (_target is not { } target || Window.GetWindow(this) is not { } owner) return;
        try
        {
            var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(account => account.Id == target.AccountId);
            if (account == null || CoopMainOnlineRuntime.FindFlow(target.Key) is not { } flow || flow.AccountId != account.Id)
                SetFeedback("此会话的自动化任务已变化，请重新生成。");
            else if (owner is MainWindow window)
                window.EditOverviewFlow(flow, account);
            else if (App.IsCoopClient && owner is CoopClientWindow && App.CoopClientAuthorized && CoopMainOnlineRuntime.FlowAvailable(flow))
            {
                if (!CoopMainOnlinePlan.IsStandaloneSupported(flow)) SetFeedback(CoopMainOnlinePlan.StandaloneUnsupported);
                else
                {
                    new FlowEditorWindow(flow, account, App.Config) { Owner = owner }.ShowDialog();
                    if (_target == target) LoadSettings(target);
                }
            }
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is InvalidOperationException) { SetFeedback("狗粮排程暂时无法打开。"); }
        RefreshStatus();
    }

    private void Invalid(Control input, string message)
    {
        SetFeedback(message);
        input.Focus();
    }

    private void SetFeedback(string message)
    {
        _feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetLiveText(_feedback, message);
    }

    private static void SetLiveText(TextBlock block, string message)
    {
        if (block.Text == message) return;
        block.Text = message;
        UIElementAutomationPeer.FromElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException;

    private static ComboBox ActionPicker() => new() { MinWidth = 220, MaxWidth = 430, DisplayMemberPath = nameof(ActionOption.Label) };

    private static CoopMainOnlineAction ReadAction(ComboBox picker) => (picker.SelectedItem as ActionOption)?.Value ?? CoopMainOnlineAction.None;

    private static ActionOption[] ReadActions(string userName)
    {
        var data = BgiDataCenter.Get(userName);
        return [new("无动作", CoopMainOnlineAction.None, true),
            .. data.OneDragonConfigs.Where(CoopRideLaunch.ValidGroupName).Select(name =>
                new ActionOption("一条龙 · " + name, new(CoopMainOnlineActionKind.OneDragon, name), true)),
            .. data.ScriptGroups.Where(CoopRideLaunch.ValidGroupName).Select(name =>
                new ActionOption("配置组 · " + name, new(CoopMainOnlineActionKind.Group, name), true))];
    }

    private void LoadSoloGroups(ActionOption[] actions, string selected)
    {
        var groups = actions.Where(option => option.Value.Kind == CoopMainOnlineActionKind.Group).ToArray();
        var prompt = new ActionOption(groups.Length == 0 ? "当前会话没有可用配置组" : "请选择单机狗粮配置组",
            CoopMainOnlineAction.None, false);
        var preferred = groups.FirstOrDefault(option => string.Equals(option.Value.Name, selected, StringComparison.OrdinalIgnoreCase));
        LoadActions(_solo, [prompt, .. groups], preferred?.Value ?? (selected.Length == 0
            ? CoopMainOnlineAction.None : new(CoopMainOnlineActionKind.Group, selected)));
    }

    private void LoadSoloDragons(ActionOption[] actions, string selected)
    {
        var direct = new ActionOption("直接运行配置组", CoopMainOnlineAction.None, true);
#if COOP_DOGFOOD_MODULE
        _soloDragon.SelectionChanged -= DetectSoloGroup;
        try
        {
#endif
            LoadActions(_soloDragon, [direct, .. actions.Where(option => option.Value.Kind == CoopMainOnlineActionKind.OneDragon)],
                selected.Length == 0 ? CoopMainOnlineAction.None : new(CoopMainOnlineActionKind.OneDragon, selected));
#if COOP_DOGFOOD_MODULE
        }
        finally { _soloDragon.SelectionChanged += DetectSoloGroup; }
#endif
    }

    private static void LoadActions(ComboBox picker, ActionOption[] options, CoopMainOnlineAction selected)
    {
        var desired = options.FirstOrDefault(option => option.Value == selected);
        if (desired == null)
        {
            desired = new($"{selected.Name}（已不可用）", selected, false);
            options = [.. options, desired];
        }
        picker.ItemsSource = options;
        picker.SelectedItem = desired;
    }

    private static TextBlock Heading(string title)
    {
        var heading = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new(0, 12, 0, 5), TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return heading;
    }

    private static WrapPanel Field(string caption, Control input)
    {
        var label = new Label { Content = caption, Target = input, MinWidth = 225, Padding = new(0, 3, 8, 3) };
        label.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(input, label);
        var row = new WrapPanel { Margin = new(0, 0, 0, 5) };
        row.Children.Add(label);
        row.Children.Add(input);
        return row;
    }
}
