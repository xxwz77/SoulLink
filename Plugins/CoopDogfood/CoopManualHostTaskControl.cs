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
    private readonly ComboBox _choice = ActionPicker();
    private readonly ComboBox _failure = ActionPicker();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };
    private CoopMainOnlineKey? _key;
    private Account? _account;

    internal CoopManualHostTaskControl(CoopManualHostTasks tasks)
    {
        _tasks = tasks;
        Visibility = Visibility.Collapsed;
        Margin = new(0, 10, 0, 10);
        AddField("本车正常完成并下线后运行", _choice);
        AddField("炸车后等车或冻结时运行（可选）", _failure);
        const string recovery = "确认炸车后会自动补上线，不选任务也会补。仍在等车时运行一次，分车优先。若本车导致角色冻结，只离线运行一次。";
        var hint = new TextBlock { Text = recovery, TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 4) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Children.Add(hint);
        var save = new Button { Content = "保存联机后续任务", Margin = new(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        save.SetResourceReference(StyleProperty, "GhostButton");
        save.Click += (_, _) => Save();
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetHelpText(_failure, "适用于手动上线或定时转为房主的车次。" + recovery);
        Children.Add(save);
        Children.Add(_status);

        void AddField(string caption, ComboBox picker)
        {
            var label = new Label { Content = caption, Target = picker, Padding = new(0, 4, 0, 4) };
            label.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
            AutomationProperties.SetLabeledBy(picker, label);
            picker.DropDownOpened += (_, _) => RefreshChoices((_choice.SelectedItem as Choice)?.Action,
                (_failure.SelectedItem as Choice)?.Action ?? CoopMainOnlineAction.None);
            Children.Add(label);
            Children.Add(picker);
        }
    }

    internal void SetSeat(CoopMainOnlineKey? key, Account? account)
    {
        bool visible = key.HasValue && account != null;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_key == key && _account?.Id == account?.Id && _account?.UserName == account?.UserName) return;
        _key = key;
        _account = account;
        _status.Text = "";
        if (key is { } target && account != null)
            RefreshChoices(_tasks.Override(target, account.Id), _tasks.FailureAction(target, account.Id));
    }

    private static ComboBox ActionPicker() => new()
    {
        DisplayMemberPath = nameof(Choice.Label), MinWidth = 220, MaxWidth = 420,
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    private void RefreshChoices(CoopMainOnlineAction? success, CoopMainOnlineAction failure)
    {
        if (_account == null) return;
        var actions = new List<Choice> { new("不执行", CoopMainOnlineAction.None) };
        actions.AddRange(BgiDataCenter.ListConfigs(_account.UserName, "ScriptGroup")
            .Where(BgiEditorRuntime.SafeName)
            .Select(name => new Choice($"配置组 · {name}", new(CoopMainOnlineActionKind.Group, name))));
        actions.AddRange(BgiDataCenter.ListConfigs(_account.UserName, "OneDragon")
            .Where(BgiEditorRuntime.SafeName)
            .Select(name => new Choice($"一条龙 · {name}", new(CoopMainOnlineActionKind.OneDragon, name))));
        Select(_choice, [new("沿用每日排程的联机后续任务", null), .. actions], success);
        Select(_failure, actions, failure);
    }

    private static void Select(ComboBox picker, List<Choice> choices, CoopMainOnlineAction? selected)
    {
        var match = choices.Find(choice => choice.Action == selected);
        if (match == null && selected != null)
        {
            match = new Choice($"已找不到 · {selected.Name}", selected);
            choices.Add(match);
        }
        picker.ItemsSource = choices;
        picker.SelectedItem = match;
    }

    private void Save()
    {
        if (_key is not { } key || _account is not { } account || _choice.SelectedItem is not Choice choice ||
            _failure.SelectedItem is not Choice { Action: { } failure }) return;
        try
        {
            _tasks.Save(key, account.Id, choice.Action, failure);
            _status.Text = "已保存。适用于手动上线及按时转为房主后的车次。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "暂时无法保存联机后续任务。";
        }
    }
}
