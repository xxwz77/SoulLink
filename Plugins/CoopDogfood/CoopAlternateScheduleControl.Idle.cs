using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopAlternateScheduleControl
{
    private readonly CoopLaunchSettings _launchSettings;
    private readonly TextBox _minutes = new() { Width = 115, MaxLength = 4 };
    private readonly StackPanel _idleFields = new();
    private string? _accountId;

    partial void AddIdleFields()
    {
        _idleFields.Children.Add(Field("小号待机空闲（分钟）", _minutes));
        var hint = new TextBlock
        {
            Text = "服务端确认连续候车到时后关闭原神和空闲的 BetterGI，保留候车资格。0 为停用，发车优先。",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _idleFields.Children.Add(hint);
        Children.Add(_idleFields);
    }

    internal void SetAccount(string? accountId)
    {
        _closeAdmittedBgi.Visibility = accountId != null && !_launchSettings.IndependentGuest(accountId)
            ? Visibility.Visible : Visibility.Collapsed;
        if (_accountId == accountId) return;
        _accountId = accountId;
        if (accountId != null) _minutes.Text = _launchSettings.IdleCloseMinutes(accountId).ToString(CultureInfo.InvariantCulture);
    }

    partial void PrepareIdleSave(ref bool valid, ref Action? saveIdle)
    {
        if (_accountId is not { } id) return;
        if (!int.TryParse(_minutes.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes > CoopLaunchSettings.MaxIdleCloseMinutes)
        {
            valid = false;
            ShowStatus($"待机空闲请填写 0 到 {CoopLaunchSettings.MaxIdleCloseMinutes} 之间的整数分钟。", _minutes);
            return;
        }
        if (minutes != _launchSettings.IdleCloseMinutes(id))
            saveIdle = () => _launchSettings.SaveIdleClose(id, minutes);
    }
}
