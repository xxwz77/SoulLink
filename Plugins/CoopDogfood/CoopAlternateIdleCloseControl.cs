using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopAlternateIdleCloseControl : StackPanel
{
    private readonly CoopLaunchSettings _settings;
    private readonly TextBox _minutes = new() { Width = 115, MaxLength = 4 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private string? _accountId;

    internal CoopAlternateIdleCloseControl(CoopLaunchSettings settings)
    {
        _settings = settings;
        Focusable = false;
        Visibility = Visibility.Collapsed;
        Margin = new(0, 14, 0, 0);
        const string caption = "BetterGI 空闲多少分钟后关闭 BetterGI 和原神";
        var label = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLabeledBy(_minutes, label);
        var hint = new TextBlock
        {
            Text = "全天生效，0 为关闭此功能。联机发车或占位期间不计时。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 4, 0, 4)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var save = new Button { Content = "保存空闲关闭", Margin = new(8, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "GhostButton");
        save.Click += (_, _) => Save();
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(label);
        Children.Add(hint);
        Children.Add(new WrapPanel { Children = { _minutes, save } });
        Children.Add(_status);
    }

    internal void SetAccount(string? accountId)
    {
        Visibility = accountId != null ? Visibility.Visible : Visibility.Collapsed;
        if (_accountId == accountId) return;
        _accountId = accountId;
        _status.Text = "";
        if (accountId != null) _minutes.Text = _settings.IdleCloseMinutes(accountId).ToString(CultureInfo.InvariantCulture);
    }

    private void Save()
    {
        if (_accountId == null) return;
        if (!int.TryParse(_minutes.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes > CoopLaunchSettings.MaxIdleCloseMinutes)
        {
            _status.Text = $"请输入 0 到 {CoopLaunchSettings.MaxIdleCloseMinutes} 之间的整数分钟。";
            _minutes.Focus();
            return;
        }
        try
        {
            _settings.SaveIdleClose(_accountId, minutes);
            _status.Text = minutes == 0 ? "已停用此会话的空闲关闭。" : "已保存此会话的空闲关闭设置。";
        }
        catch (System.Exception ex) when (ex is IOException or System.UnauthorizedAccessException)
        {
            _status.Text = "暂时无法保存空闲关闭设置。";
        }
    }
}
