using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopManualHostTaskControl : StackPanel
{
    private sealed record Choice(string Label, CoopMainOnlineAction? Action);
    private readonly CoopManualHostTasks _tasks;
    private readonly ComboBox _choice = new() { DisplayMemberPath = nameof(Choice.Label), MinWidth = 220, MaxWidth = 420 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private CoopMainOnlineKey? _key;
    private Account? _account;

    internal CoopManualHostTaskControl(CoopManualHostTasks tasks)
    {
        _tasks = tasks;
        Visibility = Visibility.Collapsed;
        Margin = new(0, 10, 0, 10);
        const string caption = "大号手动上线后，本车完成并下线时运行";
        var label = new TextBlock { Text = caption, Margin = new(0, 0, 0, 4) };
        AutomationProperties.SetLabeledBy(_choice, label);
        var save = new Button { Content = "保存手动后续任务", Margin = new(8, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "GhostButton");
        save.Click += (_, _) => Save();
        _choice.DropDownOpened += (_, _) =>
        {
            if (_account != null) RefreshChoices((_choice.SelectedItem as Choice)?.Action);
        };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(label);
        Children.Add(new WrapPanel { Children = { _choice, save } });
        Children.Add(_status);
    }

    internal void SetSeat(CoopMainOnlineKey? key, Account? account)
    {
        bool visible = key.HasValue && account != null;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_key == key && _account?.Id == account?.Id && _account?.UserName == account?.UserName) return;
        _key = key;
        _account = account;
        _status.Text = "";
        if (visible) RefreshChoices(_tasks.Override(key!.Value, account!.Id));
    }

    private void RefreshChoices(CoopMainOnlineAction? selected)
    {
        if (_account == null) return;
        var choices = new List<Choice>
        {
            new("沿用每日排程的联机后续任务", null),
            new("不执行", CoopMainOnlineAction.None)
        };
        choices.AddRange(BgiDataCenter.ListConfigs(_account.UserName, "ScriptGroup")
            .Where(BgiEditorRuntime.SafeName)
            .Select(name => new Choice($"配置组 · {name}", new(CoopMainOnlineActionKind.Group, name))));
        choices.AddRange(BgiDataCenter.ListConfigs(_account.UserName, "OneDragon")
            .Where(BgiEditorRuntime.SafeName)
            .Select(name => new Choice($"一条龙 · {name}", new(CoopMainOnlineActionKind.OneDragon, name))));
        var match = choices.Find(choice => choice.Action == selected);
        if (match == null && selected != null)
        {
            match = new Choice($"已找不到 · {selected.Name}", selected);
            choices.Add(match);
        }
        _choice.ItemsSource = choices;
        _choice.SelectedItem = match;
    }

    private void Save()
    {
        if (_key is not { } key || _account is not { } account || _choice.SelectedItem is not Choice choice) return;
        try
        {
            _tasks.Save(key, account.Id, choice.Action);
            _status.Text = "已保存。手动上线的后续任务无需设置定时上线。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "暂时无法保存手动后续任务。";
        }
    }
}
