using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class LegacyAutomationProfileWindow : Window
{
    private readonly AppConfig _config;
    private readonly AutomationProfile _profile;
    private bool _running;

    internal event Action? ProfileChanged;

    internal LegacyAutomationProfileWindow(AppConfig config, AutomationProfile profile)
    {
        InitializeComponent();
        _config = config;
        _profile = profile;
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 32, MinHeight, Height);

        ProfileName.Text = profile.Name;
        ScheduleEnabled.IsChecked = profile.Enabled;
        ScheduleTime.Text = profile.DailyTime;

        var accounts = new HashSet<string>(profile.AccountIds ?? []);
        foreach (var account in AccountScope.Accounts(config).OrderBy(account => account.SortOrder))
            AddChoice(AccountChoices, account.Caption + " · " + account.UserName, account.Id, accounts.Contains(account.Id));

        var actionIds = profile.ActionIds ?? [];
        var selected = new HashSet<string>(actionIds);
        var actions = config.Actions.ToLookup(action => action.Id);
        var ordered = actionIds.SelectMany(id => actions[id]).Concat(config.Actions).DistinctBy(action => action.Id);
        foreach (var action in ordered)
            AddChoice(ActionChoices, action.Name, action.Id, selected.Contains(action.Id));
    }

    private void AddChoice(ItemsControl control, string caption, string id, bool selected)
        => control.Items.Add(new CheckBox
        {
            Content = caption,
            Tag = id,
            IsChecked = selected,
            Style = (Style)FindResource("GlassCheckBox"),
            Margin = new Thickness(0, 4, 0, 4)
        });

    private static List<string> ReadSelection(ItemsControl control, IEnumerable<string> previous)
    {
        var choices = control.Items.OfType<CheckBox>().ToDictionary(choice => (string)choice.Tag, choice => choice.IsChecked == true);
        // Keep the stored order and any references the editor cannot show.
        return previous.Where(id => !choices.TryGetValue(id, out bool selected) || selected)
            .Concat(choices.Where(choice => choice.Value).Select(choice => choice.Key))
            .Distinct().ToList();
    }

    private bool HasCurrentProfile() => ReferenceEquals(_config, App.Config) && _config.AutomationProfiles.Contains(_profile);

    private bool Save()
    {
        if (!HasCurrentProfile())
        {
            StatusText.Text = "这条配置已不可用，请关闭编辑窗口。";
            return false;
        }
        string name = ProfileName.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "请填写配置组名称。";
            return false;
        }
        string time = ScheduleTime.Text.Trim();
        if (!TimeSpan.TryParseExact(time, @"hh\:mm", CultureInfo.InvariantCulture, out _))
        {
            StatusText.Text = "执行时间应为 HH:mm，例如 08:00。";
            return false;
        }

        _profile.Name = name;
        _profile.Enabled = ScheduleEnabled.IsChecked == true;
        _profile.DailyTime = time;
        _profile.AccountIds = ReadSelection(AccountChoices, _profile.AccountIds ?? []);
        _profile.ActionIds = ReadSelection(ActionChoices, _profile.ActionIds ?? []);
        ConfigStore.Save(_config);
        ProfileChanged?.Invoke();
        StatusText.Text = $"已保存「{name}」。";
        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_running || !Save()) return;
        if (!Dialogs.Confirm("将按顺序执行已选用户的动作，确认启动这条一条龙吗？", "启动一条龙")) return;
        SetRunning(true);
        StatusText.Text = "正在执行…";
        try
        {
            await AutomationRunner.RunAsync(_config, _profile, StatusText);
            ProfileChanged?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText.Text = "运行失败，请查看日志。";
            LogBus.Error("一条龙运行失败", ex.Message);
        }
        finally { SetRunning(false); }
    }

    private void SetRunning(bool running)
    {
        _running = running;
        CloseButton.IsEnabled = EditorFields.IsEnabled = DeleteButton.IsEnabled =
            SaveButton.IsEnabled = RunButton.IsEnabled = !running;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_running || !HasCurrentProfile()) return;
        if (!Dialogs.Confirm($"确定删除配置组「{_profile.Name}」吗？", "删除配置组", true)) return;
        _config.AutomationProfiles.Remove(_profile);
        ConfigStore.Save(_config);
        ProfileChanged?.Invoke();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running) e.Cancel = true;
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
