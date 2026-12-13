using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Plugins.BgiAnomaly;

internal sealed class BgiAnomalyView : ScrollViewer
{
    private sealed record ActionChoice(AnomalyActionKind Kind, string Name);
    private static readonly ActionChoice[] ActionChoices =
    [
        new(AnomalyActionKind.LeftClick, "左键"), new(AnomalyActionKind.RightClick, "右键"),
        new(AnomalyActionKind.MiddleClick, "中键"), new(AnomalyActionKind.DoubleClick, "左键双击"),
        new(AnomalyActionKind.KeyPress, "按键或组合键"), new(AnomalyActionKind.Delay, "等待")
    ];

    private readonly BgiAnomalyPlugin _plugin;
    private readonly ListBox _rules = new() { DisplayMemberPath = nameof(AnomalyRule.Name), MinHeight = 64, MaxHeight = 132 };
    private readonly TextBox _name = Field("规则名称");
    private readonly ComboBox _target = new() { DisplayMemberPath = "Label" };
    private readonly CheckBox _enabled = new() { Content = "启用此规则" };
    private readonly TextBox _threshold = Field("匹配阈值（%）");
    private readonly TextBox _cooldown = Field("冷却时间（秒）");
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, MaxWidth = 340, MaxHeight = 156, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _imageLabel = Note("");
    private readonly TextBlock _status = Note("");
    private readonly TextBlock _feedback = Note("");
    private readonly StackPanel _editor = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _actionRows = new();
    private readonly StackPanel _root = new() { Margin = new Thickness(20, 12, 20, 20), MaxWidth = 860 };
    private readonly List<ActionRow> _actions = [];
    private AnomalyRule? _draft;
    private byte[]? _imported;
    private bool _active;
    private bool _refreshing;

    private sealed record AccountChoice(ModuleMessaging.AnomalyTarget Target)
    {
        public string Label => $"{Target.Name} · {Target.User}";
    }

    internal BgiAnomalyView(BgiAnomalyPlugin plugin)
    {
        _plugin = plugin;
        Focusable = false;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Content = _root;
        _root.Children.Add(Heading("异常识别"));
        _root.Children.Add(Note("选择一张 16:9 的原神完整截图，识别界面并给出处理建议。图片只在本机分析，不会操作游戏。轻量执行器遇到异常时自动咨询本模块。"));
        _root.Children.Add(Button("分析异常截图", AnalyzeScreenshot));
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _root.Children.Add(_status);
        _root.Children.Add(Heading("自定义识别规则"));
        _root.Children.Add(Note("按原像素匹配所选会话画面。「试测」只识别。「执行已保存规则一次」会核对两帧、执行动作并复核，不循环。"));
        AutomationProperties.SetName(_rules, "识别规则列表");
        _root.Children.Add(_rules);
        _root.Children.Add(Row(Button("新增规则", AddRule), Button("刷新会话", RefreshTargets)));
        _rules.SelectionChanged += (_, _) =>
        {
            if (!_refreshing && _rules.SelectedItem is AnomalyRule rule) LoadRule(rule);
        };

        _root.Children.Add(_editor);
        _editor.Children.Add(_enabled);
        _name.MaxLength = 64;
        AddField(_editor, "规则名称", _name);
        AddField(_editor, "目标会话", _target);
        _editor.Children.Add(Row(Button("导入模板图", ImportTemplate), Button("试测会话", () => _ = TestAsync()),
            Button("用图片试测", TestImage)));
        _editor.Children.Add(_imageLabel);
        _editor.Children.Add(_preview);
        AddField(_editor, "匹配阈值（%）", _threshold);
        AddField(_editor, "冷却时间（秒）", _cooldown);
        _editor.Children.Add(Heading("命中后依次执行"));
        _editor.Children.Add(Note("鼠标偏移相对匹配中心，以像素为单位。组合键示例为 Ctrl+A。规则可留空动作，仅记录命中。"));
        _editor.Children.Add(_actionRows);
        _editor.Children.Add(Button("添加动作", () => AddAction(new AnomalyAction())));
        _editor.Children.Add(Row(Button("保存规则", SaveRule), Button("执行已保存规则一次", HandleOnce), Button("删除规则", DeleteRule)));
        AutomationProperties.SetLiveSetting(_feedback, AutomationLiveSetting.Polite);
        _root.Children.Add(_feedback);
        Unloaded += (_, _) => SetActive(false);
    }

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (!active)
        {
            _plugin.StatusChanged -= OnStatusChanged;
            return;
        }
        _plugin.StatusChanged += OnStatusChanged;
        OnStatusChanged();
        if (_plugin.StartError is { } error)
        {
            _root.IsEnabled = false;
            _status.Text = error;
            return;
        }
        _root.IsEnabled = true;
        RefreshRules(_draft?.Id);
        RefreshTargets();
    }

    private void OnStatusChanged()
    {
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.InvokeAsync(() => { if (_active) _status.Text = _plugin.StartError ?? _plugin.Status; });
    }

    private void RefreshRules(string? select)
    {
        _refreshing = true;
        var rules = _plugin.Config.Rules;
        _rules.ItemsSource = rules;
        _rules.SelectedItem = rules.FirstOrDefault(rule => rule.Id == select);
        _refreshing = false;
    }

    private void RefreshTargets()
    {
        var selected = (_target.SelectedItem as AccountChoice)?.Target;
        var choices = ModuleMessaging.AnomalyTargets().Select(target => new AccountChoice(target)).ToArray();
        _target.ItemsSource = choices;
        var effective = selected ?? (_draft == null ? null :
            new ModuleMessaging.AnomalyTarget(_draft.AccountId, "", "", _draft.TargetBinding));
        _target.SelectedItem = choices.FirstOrDefault(choice =>
            effective != null && choice.Target.Id == effective.Id && choice.Target.Binding == effective.Binding);
    }

    private void LoadRule(AnomalyRule rule)
    {
        _draft = rule;
        _imported = null;
        _editor.Visibility = Visibility.Visible;
        _name.Text = rule.Name;
        _threshold.Text = (rule.Threshold * 100).ToString("0.##", CultureInfo.CurrentCulture);
        _cooldown.Text = rule.CooldownSeconds.ToString(CultureInfo.CurrentCulture);
        _enabled.IsChecked = rule.Enabled;
        _target.SelectedItem = null;
        RefreshTargets();
        _actions.Clear();
        foreach (var action in rule.Actions) _actions.Add(new(action));
        RebuildActions();
        ShowPreview(null);
        _feedback.Text = "";
        if (AnomalyStore.IsTemplateName(rule.TemplateFile))
            Try(() => ShowPreview(_plugin.ReadTemplate(rule.TemplateFile)));
    }

    private void AddRule()
    {
        if (_plugin.Config.Rules.Count >= BgiAnomalyPlugin.MaxRules)
        {
            _feedback.Text = "最多可保存 16 条规则。";
            return;
        }
        _rules.SelectedIndex = -1;
        LoadRule(new());
        _name.Focus();
    }

    private async void AnalyzeScreenshot()
    {
        try
        {
            var dialog = ImageDialog();
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            _status.Text = "正在分析游戏界面…";
            _status.Text = await _plugin.AnalyzeAsync(AnomalyStore.ReadImageFile(dialog.FileName));
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async void HandleOnce()
    {
        try
        {
            var saved = _plugin.Config.Rules.SingleOrDefault(rule => rule.Id == _draft?.Id);
            if (saved == null || _target.SelectedItem is not AccountChoice choice || choice.Target.Id != saved.AccountId ||
                choice.Target.Binding != saved.TargetBinding || _imported != null ||
                !System.Text.Json.JsonSerializer.Serialize(saved).Equals(System.Text.Json.JsonSerializer.Serialize(ReadRule()), StringComparison.Ordinal))
                throw new InvalidDataException("请先保存规则并确认会话。");
            _feedback.Text = "正在核对目标会话…";
            _feedback.Text = await _plugin.HandleOnceAsync(saved.Id);
        }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }

    private AnomalyRule ReadRule(bool readActions = true)
    {
        if (_target.SelectedItem is not AccountChoice choice || _draft == null)
            throw new InvalidDataException("请选择目标会话。");
        if (!double.TryParse(_threshold.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double threshold))
            throw new InvalidDataException("请输入数字匹配阈值。");
        return _draft with
        {
            Name = _name.Text.Trim(),
            AccountId = choice.Target.Id,
            TargetBinding = choice.Target.Binding,
            Enabled = _enabled.IsChecked == true,
            Threshold = threshold / 100,
            CooldownSeconds = Integer(_cooldown, "冷却时间"),
            Actions = readActions ? _actions.Select(action => action.Read()).ToArray() : []
        };
    }

    private void SaveRule() => Try(() =>
    {
        var rule = ReadRule();
        var config = _plugin.Config;
        bool existing = config.Rules.Any(item => item.Id == rule.Id);
        AnomalyRule[] rules = existing ? config.Rules.Select(item => item.Id == rule.Id ? rule : item).ToArray() : [.. config.Rules, rule];
        _plugin.Save(config with { Rules = rules }, _imported, rule.Id);
        RefreshRules(rule.Id);
        LoadRule(_plugin.Config.Rules.First(item => item.Id == rule.Id));
        _feedback.Text = "规则已保存。";
    });

    private void DeleteRule() => Try(() =>
    {
        if (_draft is not { } draft) return;
        var config = _plugin.Config;
        if (config.Rules.Any(item => item.Id == draft.Id))
        {
            if (MessageBox.Show(Window.GetWindow(this), $"删除规则「{draft.Name}」？", "异常识别",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            _plugin.Save(config with { Rules = config.Rules.Where(item => item.Id != draft.Id).ToArray() });
        }
        _draft = null;
        _imported = null;
        _preview.Source = null;
        _editor.Visibility = Visibility.Collapsed;
        RefreshRules(null);
        _feedback.Text = "规则已移除。";
    });

    private static OpenFileDialog ImageDialog() => new()
    {
        Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
        CheckFileExists = true
    };

    private void ImportTemplate() => Try(() =>
    {
        var dialog = ImageDialog();
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var bytes = AnomalyStore.ReadImageFile(dialog.FileName);
        _ = BgiAnomalyPlugin.Prepare(bytes);
        ShowPreview(bytes);
        _imported = bytes;
        _feedback.Text = "已导入模板，保存规则后生效。";
    });

    private void ShowPreview(byte[]? bytes)
    {
        var image = bytes == null ? null : AnomalyStore.Decode(bytes);
        _preview.Source = image;
        _imageLabel.Text = image == null ? "尚未导入模板" : $"模板尺寸 {image.PixelWidth} × {image.PixelHeight}";
    }

    private async Task TestAsync()
    {
        try
        {
            var rule = ReadRule(readActions: false);
            var run = _plugin.TestAsync(rule, _imported);
            _feedback.Text = "正在检查目标会话画面…";
            var result = await run;
            if (_draft?.Id == rule.Id) ShowResult(result);
        }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }

    private async void TestImage()
    {
        try
        {
            if (_draft is not { } rule) return;
            var dialog = ImageDialog();
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (!double.TryParse(_threshold.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double threshold) ||
                !double.IsFinite(threshold) || threshold is < 50 or > 100)
                throw new InvalidDataException("匹配阈值应为 50% 到 100%。");
            var template = _imported ?? _plugin.ReadTemplate(rule.TemplateFile);
            var file = AnomalyStore.ReadImageFile(dialog.FileName);
            _feedback.Text = "正在检查所选图片…";
            var result = await _plugin.TestImageAsync(template, file, threshold / 100);
            if (_draft?.Id == rule.Id) ShowResult(result);
        }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }

    private void ShowResult(BgiAnomalyPlugin.Trial result)
    {
        _feedback.Text = result.Match is { } match
            ? $"试测命中 · 相似度 {match.Score:P1} · 中心 ({match.CenterX}, {match.CenterY}) · 画面 {result.Width} × {result.Height}"
            : $"试测未达到阈值 · 画面 {result.Width} × {result.Height}";
    }

    private void AddAction(AnomalyAction action)
    {
        if (_actions.Count >= BgiAnomalyPlugin.MaxActions)
        {
            _feedback.Text = "每条规则最多 16 项动作。";
            return;
        }
        var row = new ActionRow(action);
        _actions.Add(row);
        RebuildActions();
        row.Kind.Focus();
    }

    private void RebuildActions()
    {
        _actionRows.Children.Clear();
        for (int index = 0; index < _actions.Count; index++)
        {
            var action = _actions[index];
            action.Buttons.Children.Clear();
            action.Buttons.Children.Add(Button("上移", () => MoveAction(action, -1), index > 0));
            action.Buttons.Children.Add(Button("下移", () => MoveAction(action, 1), index + 1 < _actions.Count));
            action.Buttons.Children.Add(Button("移除", () =>
            {
                _actions.Remove(action);
                RebuildActions();
            }));
            _actionRows.Children.Add(action.Panel);
        }
    }

    private void MoveAction(ActionRow action, int offset)
    {
        int index = _actions.IndexOf(action);
        (_actions[index], _actions[index + offset]) = (_actions[index + offset], _actions[index]);
        RebuildActions();
        action.Kind.Focus();
    }

    private sealed class ActionRow
    {
        private readonly TextBox _key = Field("按键");
        private readonly TextBox _x = Field("水平偏移", 76);
        private readonly TextBox _y = Field("垂直偏移", 76);
        private readonly TextBox _delay = Field("等待（毫秒）", 105);
        private readonly FrameworkElement _coordinates;
        private readonly FrameworkElement _keys;
        private readonly FrameworkElement _wait;
        internal ComboBox Kind { get; } = new() { ItemsSource = ActionChoices, DisplayMemberPath = nameof(ActionChoice.Name), MinWidth = 132 };
        internal StackPanel Panel { get; } = new() { Margin = new Thickness(0, 2, 0, 8) };
        internal WrapPanel Buttons { get; } = new();

        internal ActionRow(AnomalyAction action)
        {
            _key.Text = action.Key;
            _x.Text = action.OffsetX.ToString(CultureInfo.CurrentCulture);
            _y.Text = action.OffsetY.ToString(CultureInfo.CurrentCulture);
            _delay.Text = action.DelayMs.ToString(CultureInfo.CurrentCulture);
            var horizontal = new StackPanel();
            var vertical = new StackPanel();
            AddField(horizontal, "水平偏移", _x);
            AddField(vertical, "垂直偏移", _y);
            _coordinates = Row(horizontal, vertical);
            var keys = new StackPanel();
            AddField(keys, "按键", _key);
            _keys = keys;
            var wait = new StackPanel();
            AddField(wait, "等待（毫秒）", _delay);
            _wait = wait;
            AutomationProperties.SetName(Kind, "动作类型");
            Panel.Children.Add(Row(Kind, _coordinates, _keys, _wait, Buttons));
            Kind.SelectionChanged += (_, _) =>
            {
                var kind = SelectedKind();
                _keys.Visibility = kind == AnomalyActionKind.KeyPress ? Visibility.Visible : Visibility.Collapsed;
                _wait.Visibility = kind == AnomalyActionKind.Delay ? Visibility.Visible : Visibility.Collapsed;
                _coordinates.Visibility = kind is AnomalyActionKind.KeyPress or AnomalyActionKind.Delay
                    ? Visibility.Collapsed : Visibility.Visible;
            };
            Kind.SelectedItem = ActionChoices.First(choice => choice.Kind == action.Kind);
        }

        private AnomalyActionKind SelectedKind() => ((ActionChoice)Kind.SelectedItem).Kind;

        internal AnomalyAction Read() => SelectedKind() switch
        {
            AnomalyActionKind.KeyPress => new() { Kind = AnomalyActionKind.KeyPress, Key = _key.Text.Trim() },
            AnomalyActionKind.Delay => new() { Kind = AnomalyActionKind.Delay, DelayMs = Integer(_delay, "等待时间") },
            var kind => new() { Kind = kind, OffsetX = Integer(_x, "水平偏移"), OffsetY = Integer(_y, "垂直偏移") }
        };
    }

    private void Try(Action callback)
    {
        try { callback(); }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }

    private static int Integer(TextBox box, string field) => int.TryParse(box.Text, out int value)
        ? value : throw new InvalidDataException($"「{field}」必须为整数。");

    private static TextBox Field(string name, double width = 148)
    {
        var field = new TextBox { MinWidth = width };
        AutomationProperties.SetName(field, name);
        return field;
    }

    private static void AddField(Panel panel, string name, Control control)
    {
        panel.Children.Add(new Label { Content = name, Target = control, Padding = new Thickness(0, 4, 0, 2) });
        AutomationProperties.SetName(control, name);
        control.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(control);
    }

    private static Button Button(string title, Action action, bool enabled = true)
    {
        var button = new Button { Content = title, IsEnabled = enabled, Margin = new Thickness(0, 4, 0, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    private static WrapPanel Row(params UIElement[] controls)
    {
        var row = new WrapPanel();
        foreach (var control in controls)
        {
            if (control is FrameworkElement element)
            {
                element.Margin = new Thickness(0, 4, 8, 4);
                element.VerticalAlignment = VerticalAlignment.Center;
            }
            row.Children.Add(control);
        }
        return row;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6)
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4)
    };
}
