using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopMainRoleWindowControl : StackPanel
{
    private sealed record Target(CoopMainOnlineKey Key, Account Account, string StandbyGroup);
    private static readonly CoopMainRoleWindow Default = new(new TimeOnly(4, 0), new TimeOnly(12, 0));
    private readonly CoopLaunchSettings _settings;
    private readonly ComboBox _mode = new()
    {
        MinWidth = 260, ItemsSource = new[] { "按单机结果上线", "单人狗粮完成后占位，定时转房主" }, SelectedIndex = 0
    };
    private readonly TextBox _start = new() { Width = 115, MaxLength = 8 };
    private readonly TextBox _switch = new() { Width = 115, MaxLength = 8 };
    private readonly StackPanel _clockFields = new() { Focusable = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 0) };
    private Target? _target;
    internal event Action? Saved;

    internal CoopMainRoleWindowControl(CoopLaunchSettings settings)
    {
        _settings = settings;
        Focusable = false;
        Visibility = Visibility.Collapsed;
        Margin = new(0, 8, 0, 10);
        Children.Add(Field("大号排程模式", _mode));
        _clockFields.Children.Add(Field("每日最早占位时间", _start));
        _clockFields.Children.Add(Field("切换为房主时间", _switch));
        var hint = new TextBlock
        {
            Text = "到达最早占位时间后，须等本账号完成当日单人狗粮才会以小号上线。完成记录每天 04:00 刷新，收尾 A、B 均有效。到切换时间仍未占位，本轮跳过。已在车上时，等席位释放后再转房主。手动下线后，下一轮恢复自动上线。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 2, 0, 6)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _clockFields.Children.Add(hint);
        Children.Add(_clockFields);
        var save = new Button { Content = "保存排程模式", HorizontalAlignment = HorizontalAlignment.Left };
        save.SetResourceReference(StyleProperty, "GhostButton");
        save.Click += (_, _) => Save();
        Children.Add(save);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(_status);
        _mode.SelectionChanged += (_, _) => ShowMode();
        ShowMode();
    }

    internal void SetSeat(CoopMainOnlineKey? key, Account? account, string? standbyGroup)
    {
        var target = key is { } valid && account != null
            ? new Target(valid, account, standbyGroup ?? "") : null;
        Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        if (target == _target) return;
        _target = target;
        _status.Text = "";
        if (target == null) return;
        var saved = _settings.RoleWindow(target.Key, target.Account.Id);
        _mode.SelectedIndex = saved == null ? 0 : 1;
        var window = saved ?? Default;
        _start.Text = window.Start.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _switch.Text = window.Switch.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        ShowMode();
    }

    private void ShowMode() => _clockFields.Visibility = _mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    private void Save()
    {
        if (_target is not { } target) return;
        CoopMainRoleWindow? window = null;
        if (_mode.SelectedIndex == 1)
        {
            if (!CoopRideLaunch.ValidGroupName(target.StandbyGroup) ||
                target.StandbyGroup != CoopRideRules.IndependentGuestGroup &&
                !CoopRideLaunch.ConfigGroups(target.Account).Contains(target.StandbyGroup, StringComparer.Ordinal))
            {
                _status.Text = "请先在「角色与配置组」为该大号绑定占位配置组。";
                return;
            }
            if (!PlcSchedule.TryReadClock(_start.Text, out var start) || !PlcSchedule.TryReadClock(_switch.Text, out var change))
            {
                _status.Text = "最早占位时间和切换时间请填写 HH:mm 或 HH:mm:ss。";
                return;
            }
            if (start == change)
            {
                _status.Text = "最早占位时间和切换时间必须不同。";
                return;
            }
            window = new(TimeOnly.FromTimeSpan(start), TimeOnly.FromTimeSpan(change));
        }

        try
        {
            if (!FlowRunner.TryEditIdleFlow(target.Key.FlowId, () => _settings.SaveRoleWindow(target.Key, target.Account.Id, window)))
            {
                _status.Text = "原自动化正在执行，请稍后再保存。";
                return;
            }
            _status.Text = window == null ? "已恢复按单机结果上线。" : "已保存。到点且单人狗粮完成后才会占位。";
            Saved?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "暂时无法保存排程模式。";
        }
    }

    private static FrameworkElement Field(string name, Control control)
    {
        var label = new Label { Content = name, Target = control, MinWidth = 210, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(Label.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(control, label);
        return new WrapPanel { Margin = new(0, 0, 0, 6), Children = { label, control } };
    }
}
