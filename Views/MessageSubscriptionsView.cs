using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed class MessageSubscriptionsView : UserControl
{
    private readonly ComboBox _topics = new() { DisplayMemberPath = "Label" };
    private readonly CheckBox _enabled = new() { Content = "在 Android 通知栏提醒" };
    private readonly TextBox _account = new();
    private readonly TextBox _keyword = new();
    private readonly TextBox _amount = new();
    private readonly TextBox _cooldown = new();
    private readonly FrameworkElement _amountRow;
    private readonly TextBlock _status = new();

    internal MessageSubscriptionsView()
    {
        var panel = new StackPanel { MaxWidth = 580, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(16) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AddField(panel, "通知事件", _topics);
        panel.Children.Add(_enabled);
        AddField(panel, "Windows 账号（留空表示全部）", _account);
        AddField(panel, "包含关键词（可选）", _keyword);
        _amountRow = AddField(panel, "最低摩拉收益", _amount);
        AddField(panel, "同一账号的最短提醒间隔（秒）", _cooldown);
        var save = new Button { Content = "保存订阅", HorizontalAlignment = HorizontalAlignment.Left };
        save.SetResourceReference(StyleProperty, "GhostButton");
        save.Click += (_, _) => Save();
        panel.Children.Add(save);
        panel.Children.Add(_status);
        _topics.SelectionChanged += (_, _) => LoadRule();
    }

    private static FrameworkElement AddField(Panel panel, string label, Control input)
    {
        var row = new StackPanel { Margin = new Thickness(0, 4, 0, 10), MinWidth = 300 };
        row.Children.Add(new Label { Content = label, Target = input });
        row.Children.Add(input);
        panel.Children.Add(row);
        return row;
    }

    internal void SetActive(bool active)
    {
        if (active) RefreshTopics();
    }

    internal void RefreshTopics()
    {
        var available = MessageSubscriptions.Topics.Where(MessageSubscriptions.Available).ToArray();
        if (_topics.Items.OfType<MessageSubscriptions.Topic>().SequenceEqual(available)) return;
        var previous = _topics.SelectedItem;
        _topics.ItemsSource = available;
        _topics.SelectedItem = previous;
        if (_topics.SelectedIndex < 0) _topics.SelectedIndex = 0;
    }

    private void LoadRule()
    {
        if (_topics.SelectedItem is not MessageSubscriptions.Topic topic) return;
        if (!MessageSubscriptions.ReadRules().TryGetValue(topic.Id, out var rule)) rule = new();
        _enabled.IsChecked = rule.Enabled;
        _account.Text = rule.Account;
        _keyword.Text = rule.Contains;
        _cooldown.Text = rule.CooldownSeconds.ToString();
        _amount.Text = rule.MinMora.ToString();
        _amountRow.Visibility = topic.Id == "dogfood" ? Visibility.Visible : Visibility.Collapsed;
        _status.Text = "";
    }

    private void Save()
    {
        if (_topics.SelectedItem is not MessageSubscriptions.Topic topic) return;
        long amount = 0;
        if (!int.TryParse(_cooldown.Text, out int seconds) || seconds is < 0 or > 86400 ||
            (topic.Id == "dogfood" && (!long.TryParse(_amount.Text, out amount) || amount < 0)))
        {
            _status.Text = "提醒间隔可填 0 至 86400 秒，最低摩拉须为非负整数。";
            return;
        }
        try
        {
            MessageSubscriptions.SetRule(topic.Id, new(_enabled.IsChecked == true, _account.Text, _keyword.Text, amount, seconds));
            _status.Text = "订阅已保存";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }
}
