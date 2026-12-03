using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SoulLink.Plugins.TimeCalibration;

internal sealed class TimeCalibrationView : UserControl
{
    private readonly TimeCalibrationPlugin _plugin;
    private readonly CheckBox _automatic = new() { Content = "启用自动校准" };
    private readonly ComboBox _source = new() { SelectedValuePath = nameof(ComboBoxItem.Tag) };
    private readonly ComboBox _mode = new() { SelectedValuePath = nameof(ComboBoxItem.Tag) };
    private readonly TextBox _daily = new() { MaxLength = 5 };
    private readonly TextBox _interval = new() { MaxLength = 6 };
    private readonly FrameworkElement _dailyField;
    private readonly FrameworkElement _intervalField;
    private readonly Button _save = new() { Content = "保存设置" };
    private readonly Button _run = new() { Content = "立即校准" };
    private readonly TextBlock _next = Text("正在读取时间校准设置…", secondary: true);
    private readonly TextBlock _last = Text("尚无校准记录", secondary: true);
    private readonly TextBlock _feedback = Text("", secondary: true);
    private long? _loadedSettingsRevision;
    private bool _active;
    private bool _busy;

    internal TimeCalibrationView(TimeCalibrationPlugin plugin)
    {
        _plugin = plugin;
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        var panel = new StackPanel { MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        Content = new ScrollViewer
        {
            Content = panel,
            Padding = new Thickness(12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        panel.Children.Add(Text("此设置适用于整台电脑。SoulLink 运行且模块启用时会执行自动校准。", secondary: true));
        foreach (var source in Enum.GetValues<TimeSyncSource>())
        {
            _source.Items.Add(new ComboBoxItem
            {
                Tag = source,
                Content = $"{SourceName(source)}（{TimeSyncEngine.GetHostName(source)}）"
            });
        }
        panel.Children.Add(Field("授时源", _source));

        _automatic.Margin = new Thickness(0, 14, 0, 0);
        _automatic.SetResourceReference(StyleProperty, "GlassCheckBox");
        panel.Children.Add(_automatic);
        _mode.Items.Add(new ComboBoxItem { Tag = TimeCalibrationMode.Daily, Content = "每天固定时间" });
        _mode.Items.Add(new ComboBoxItem { Tag = TimeCalibrationMode.Interval, Content = "按时间间隔" });
        panel.Children.Add(Field("执行频率", _mode));
        _dailyField = Field("每天校准时间（本地时间，24 小时制 HH:mm）", _daily);
        _intervalField = Field("校准间隔（分钟）", _interval);
        panel.Children.Add(_dailyField);
        panel.Children.Add(_intervalField);

        var actions = new WrapPanel { Margin = new Thickness(0, 14, 0, 6) };
        _save.Margin = new Thickness(0, 0, 8, 0);
        _save.SetResourceReference(StyleProperty, "PrimaryButton");
        actions.Children.Add(_save);
        _run.SetResourceReference(StyleProperty, "GhostButton");
        actions.Children.Add(_run);
        panel.Children.Add(actions);
        AutomationProperties.SetLiveSetting(_feedback, AutomationLiveSetting.Polite);
        panel.Children.Add(_feedback);
        panel.Children.Add(Field("下次自动校准", _next));
        panel.Children.Add(Field("最近校准结果", _last));

        _mode.SelectionChanged += (_, _) => UpdateScheduleVisibility();
        _save.Click += (_, _) => Save();
        _run.Click += (_, _) => RunNow();
        LoadFields(TimeCalibrationSettings.Default);
        UpdateButtons();
    }

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active)
        {
            _plugin.Changed += Refresh;
            Refresh();
        }
        else _plugin.Changed -= Refresh;
        UpdateButtons();
    }

    private void Refresh()
    {
        if (_plugin.Status is { } status)
        {
            if (_loadedSettingsRevision != status.State.SettingsRevision)
            {
                _loadedSettingsRevision = status.State.SettingsRevision;
                LoadFields(status.State.Settings);
            }
            _next.Text = status switch
            {
                { LegacyLeaseReady: false } => "正在等待旧版时间校准释放。",
                { AutomaticRunInProgress: true } => "正在执行本次校准。",
                { NextDue: { } due } => FormatLocal(due),
                _ => "已关闭"
            };
            _last.Text = status.State.LastResult is { } result
                ? $"{FormatLocal(result.CompletedAtUtc)} · {(result.Automatic ? "自动" : "手动")} · {SourceName(result.Source)}\n" +
                    $"{(result.Success ? "成功" : "失败")} · {result.Message}{FormatOffset(result.Offset)}"
                : "尚无校准记录";
        }
        if (_plugin.Error is { } error)
            _next.Text = error;
        UpdateButtons();
    }

    private void LoadFields(TimeCalibrationSettings settings)
    {
        _automatic.IsChecked = settings.Automatic;
        _source.SelectedValue = settings.Source;
        _mode.SelectedValue = settings.Mode;
        _daily.Text = settings.DailyTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        _interval.Text = settings.IntervalMinutes.ToString(CultureInfo.InvariantCulture);
        UpdateScheduleVisibility();
    }

    private void UpdateScheduleVisibility()
    {
        bool interval = _mode.SelectedValue is TimeCalibrationMode.Interval;
        _dailyField.Visibility = interval ? Visibility.Collapsed : Visibility.Visible;
        _intervalField.Visibility = interval ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save()
    {
        if (_plugin.Status is not { } status || _source.SelectedValue is not TimeSyncSource source ||
            _mode.SelectedValue is not TimeCalibrationMode mode) return;
        var previous = status.State.Settings;
        var daily = previous.DailyTime;
        int interval = previous.IntervalMinutes;
        if (mode == TimeCalibrationMode.Daily &&
            !TimeOnly.TryParseExact(_daily.Text.Trim().Replace('：', ':'), ["H:mm", "HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out daily))
        {
            _feedback.Text = "请输入有效的 24 小时制时间，例如 04:10。";
            _daily.Focus();
            return;
        }
        if (mode == TimeCalibrationMode.Interval &&
            (!int.TryParse(_interval.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out interval) ||
                interval is < 1 or > TimeCalibrationSettings.MaximumIntervalMinutes))
        {
            _feedback.Text = $"请输入 1 到 {TimeCalibrationSettings.MaximumIntervalMinutes} 分钟之间的整数。";
            _interval.Focus();
            return;
        }
        var settings = new TimeCalibrationSettings(source, _automatic.IsChecked == true, mode, daily, interval);
        _ = RunCommandAsync("正在保存设置…", () => _plugin.SaveAsync(settings, status.State.SettingsRevision));
    }

    private void RunNow()
    {
        if (_source.SelectedValue is TimeSyncSource source)
            _ = RunCommandAsync("正在校准系统时间…", () => _plugin.RunNowAsync(source));
    }

    private async Task RunCommandAsync(string working, Func<Task<string>> command)
    {
        _busy = true;
        _feedback.Text = working;
        UpdateButtons();
        try
        {
            string feedback = await command();
            if (_active) _feedback.Text = feedback;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        _run.IsEnabled = _save.IsEnabled = _active && !_busy && _plugin.Status != null;
    }

    private static TextBlock Text(string text, bool secondary = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, secondary ? "TextSecondary" : "TextPrimary");
        return block;
    }

    private static StackPanel Field(string title, FrameworkElement content)
    {
        var label = Text(title);
        label.FontWeight = FontWeights.SemiBold;
        label.Margin = new Thickness(0, 0, 0, 4);
        AutomationProperties.SetLabeledBy(content, label);
        var section = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        section.Children.Add(label);
        section.Children.Add(content);
        if (content is TextBox input)
            input.SetResourceReference(StyleProperty, "GlassTextBox");
        return section;
    }

    private static string FormatLocal(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string FormatOffset(TimeSpan? value)
        => value is { } offset ? $" · 测得偏差 {offset.TotalMilliseconds:+0;-0;0} ms" : "";

    private static string SourceName(TimeSyncSource source) => source switch
    {
        TimeSyncSource.AlibabaCloud => "阿里云",
        TimeSyncSource.NationalTimeServiceCenter => "国家授时中心",
        TimeSyncSource.Microsoft => "微软",
        _ => source.ToString()
    };
}
