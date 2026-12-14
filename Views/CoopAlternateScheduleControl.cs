using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Services;

#if COOP_DOGFOOD_MODULE
using SoulLink.Views;
namespace SoulLink.Plugins.CoopDogfood;
#else
namespace SoulLink.Views;
#endif

internal sealed partial class CoopAlternateScheduleControl : StackPanel
{
    private readonly CheckBox _enabled = new() { Content = "每日定时上线", Margin = new(0, 0, 0, 6) };
    private readonly TextBox _start = new() { Width = 115, MaxLength = 8 };
    private readonly CheckBox _requeue = new() { Content = "发车结束并释放席位后继续上线", Margin = new(0, 2, 0, 6) };
    private readonly TextBox _cutoff = new() { Width = 115, MaxLength = 8 };
    private readonly TextBox _idle = new() { Width = 115, MaxLength = 4 };
    private readonly CheckBox _closeGame = new() { Content = "确认下线后关闭原神", Margin = new(0, 4, 0, 6) };
    private readonly CheckBox _closeAdmittedBgi = new() { Content = "占位成功后关闭 BetterGI", Margin = new(0, 4, 0, 6) };
    private readonly CheckBox _logoff = new() { Content = "确认下线后注销本会话", Margin = new(0, 0, 0, 6) };
    private readonly Button _save = new() { Content = "保存小号排程", Margin = new(0, 0, 8, 4) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private CoopSelection? _selection;
    private CoopPresenceAccess? _access;
    private bool _busy;
    private bool _validSeat;
    internal Task Pending { get; private set; } = Task.CompletedTask;

#if COOP_DOGFOOD_MODULE
    internal CoopAlternateScheduleControl(CoopLaunchSettings settings)
    {
        _launchSettings = settings;
#else
    internal CoopAlternateScheduleControl()
    {
#endif
        Focusable = false;
        Visibility = Visibility.Collapsed;
        Children.Add(_enabled);
        Children.Add(Field("每日上线时间（时:分:秒）", _start));
        Children.Add(_requeue);
        Children.Add(Field("定时上线的停止候车时间（可空）", _cutoff));
        Children.Add(Field("等车超时分钟数（0 为不限时）", _idle));
        AddIdleFields();
        Children.Add(_closeAdmittedBgi);
        var holdingTimeout = new TextBlock
        {
#if COOP_DOGFOOD_MODULE
            Text = "轻量节能占位每分钟检查一次。支持逐席超时的房间按历史平均踢人时间加 8 分钟，2P、3P、4P 分别为 22 分 54 秒、30 分 07 秒、42 分 40 秒。到期后按通知离队。房主本车继续运行，北京时间次日零点恢复上线资格。",
#else
            Text = "轻量节能占位每分钟检查一次。2P、3P、4P 分别限时 20、35、50 分钟。超时由联机服务通知离队，房主冻结至次日零点。",
#endif
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 0, 0, 6)
        };
        holdingTimeout.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Children.Add(holdingTimeout);
        Children.Add(_closeGame);
        if (!App.IsCoopClient) Children.Add(_logoff);
        _save.SetResourceReference(StyleProperty, "GhostButton");
        var buttons = new WrapPanel { Margin = new(0, 5, 0, 5) };
        buttons.Children.Add(_save);
        Children.Add(buttons);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(_status);
        _save.Click += (_, _) => Save();
    }

    internal void SetSeat(CoopPresenceAccess? access, CoopSelection? selection)
    {
        Visibility = access != null && selection.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (_access == access && _selection == selection) { UpdateButtons(); return; }
        _access = access;
        _selection = selection;
        _validSeat = false;
        UpdateButtons();
        if (access == null || selection is not { } seat) return;
        try
        {
            var settings = access.ReadAlternateSchedule(seat);
            _validSeat = settings != null;
            if (settings == null) return;
            _enabled.IsChecked = settings.Enabled;
            _start.Text = settings.Start.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            _requeue.IsChecked = settings.Requeue;
            _cutoff.Text = settings.Cutoff?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
            _idle.Text = settings.IdleMinutes.ToString(CultureInfo.InvariantCulture);
            _closeGame.IsChecked = settings.CloseGame;
            _closeAdmittedBgi.IsChecked = settings.CloseBgiOnAdmission;
            _logoff.IsChecked = settings.Logoff;
            UpdateButtons();
            ShowStatus("");
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowStatus("小号排程暂时无法读取。");
        }
    }

    // The host keeps the original constructor for already installed modules.
    partial void AddIdleFields();
    partial void PrepareIdleSave(ref bool valid, ref Action? saveIdle);

    private void Save()
    {
        if (_busy || _access is not { } access || _selection is not { } seat) return;
        if (!PlcSchedule.TryReadClock(_start.Text, out var startClock))
        {
            ShowStatus("上线时间请填写 HH:mm 或 HH:mm:ss。", _start);
            return;
        }
        var start = TimeOnly.FromTimeSpan(startClock);
        TimeOnly? cutoff = null;
        if (!string.IsNullOrWhiteSpace(_cutoff.Text))
        {
            if (!PlcSchedule.TryReadClock(_cutoff.Text, out var stopClock))
            {
                ShowStatus("停止候车时间请填写 HH:mm 或 HH:mm:ss。", _cutoff);
                return;
            }
            cutoff = TimeOnly.FromTimeSpan(stopClock);
        }
        if (_enabled.IsChecked == true && start == cutoff)
        {
            ShowStatus("停止候车时间必须与上线时间不同。", _cutoff);
            return;
        }
        if (!int.TryParse(_idle.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int idle) || idle > 1440)
        {
            ShowStatus("等车超时请填写 0 到 1440 之间的整数分钟。", _idle);
            return;
        }

        bool valid = true;
        Action? saveIdle = null;
        PrepareIdleSave(ref valid, ref saveIdle);
        if (!valid) return;
        var settings = new CoopAlternateScheduleSettings(_enabled.IsChecked == true, start, _requeue.IsChecked == true,
            cutoff, idle, _closeGame.IsChecked == true, !App.IsCoopClient && _logoff.IsChecked == true, _closeAdmittedBgi.IsChecked == true);
        Pending = ChangeAsync(seat, async () =>
        {
            await access.SaveAlternateScheduleAsync(seat, settings);
            try { saveIdle?.Invoke(); }
            catch (Exception ex) when (IsStorageError(ex))
            {
                return "小号排程已保存，但空闲关闭设置写入失败，请重试。";
            }
            return settings.Enabled ? "小号排程已保存，定时上线已启用。" : "小号排程已保存，定时上线已停用。";
        });
    }

    private async Task ChangeAsync(CoopSelection seat, Func<Task<string>> change)
    {
        _busy = true;
        IsEnabled = false;
        try
        {
            var message = await change();
            if (_selection == seat) ShowStatus(message);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is ArgumentException or InvalidOperationException)
        {
            if (_selection == seat) ShowStatus(IsStorageError(ex) ? "小号计划暂时无法保存。" : ex.Message);
        }
        finally
        {
            _busy = false;
            IsEnabled = true;
            UpdateButtons();
        }
    }

    internal void UpdateButtons() => _save.IsEnabled = !_busy && _validSeat;

    private void ShowStatus(string message, Control? invalid = null)
    {
        _status.Text = message;
        UIElementAutomationPeer.FromElement(_status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        invalid?.Focus();
    }

    private static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException;

    private static WrapPanel Field(string name, Control input)
    {
        var label = new Label { Content = name, Target = input, MinWidth = 225, Padding = new(0, 3, 8, 3) };
        label.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(input, label);
        var row = new WrapPanel { Margin = new(0, 0, 0, 5) };
        row.Children.Add(label);
        row.Children.Add(input);
        return row;
    }
}
