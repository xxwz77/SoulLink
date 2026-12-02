using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class BgiUpdatePage
{
    private Button BuildAfterUpdateButton(UserRowVm vm, bool hasValidPath)
    {
        var button = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = hasValidPath
        };
        vm.AfterUpdateButton = button;
        ShowAfterUpdateSummary(vm, button);
        button.Click += (_, _) => _ = EditAfterUpdateAsync(vm, button);
        return button;
    }

    private static void ShowAfterUpdateSummary(UserRowVm vm, Button button)
    {
        var setting = ExperimentalModule.EffectiveAction(App.Config.Settings, vm.UserName, vm.BgiPath);
        string choice = setting.Mode switch
        {
            BgiAfterUpdateMode.ResumeOriginal => "恢复原任务（实验性）",
            BgiAfterUpdateMode.StartOneDragon => "一条龙 · " + setting.TaskName,
            BgiAfterUpdateMode.StartGroup => "配置组 · " + setting.TaskName,
            _ => "不启动"
        };
        string summary = "更新后：" + choice;
        button.Content = new TextBlock
        {
            Text = summary, MaxWidth = 170, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis
        };
        button.ToolTip = summary;
        AutomationProperties.SetName(button, vm.UserName + " " + summary);
    }

    private async Task EditAfterUpdateAsync(UserRowVm vm, Button button)
    {
        if (_running) return;
        string path = BgiPathResolver.Normalize(vm.BgiPath);
        var current = ExperimentalModule.EffectiveAction(App.Config.Settings, vm.UserName, path);
        bool experimental = ExperimentalModule.Enabled;
        int namedTaskIndex = experimental ? 2 : 1;
        var mode = new ComboBox
        {
            ItemsSource = experimental ? new[] { "不启动", "恢复原任务（实验性）", "启动指定任务" } : new[] { "不启动", "启动指定任务" },
            SelectedIndex = current.Mode switch
            {
                BgiAfterUpdateMode.ResumeOriginal => 1,
                BgiAfterUpdateMode.StartOneDragon or BgiAfterUpdateMode.StartGroup => namedTaskIndex,
                _ => 0
            }
        };
        AutomationProperties.SetName(mode, "更新后操作");
        var kind = new ComboBox
        {
            ItemsSource = new[] { "一条龙", "配置组" },
            SelectedIndex = current.Mode == BgiAfterUpdateMode.StartGroup ? 1 : 0,
            Margin = new Thickness(0, 7, 0, 0)
        };
        AutomationProperties.SetName(kind, "任务类型");
        var name = new ComboBox { Margin = new Thickness(0, 7, 0, 0), MaxDropDownHeight = 220 };
        AutomationProperties.SetName(name, "任务名称");
        var status = new TextBlock
        {
            Style = (Style)FindResource("Caption"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var save = new Button
        {
            Content = "保存",
            Style = (Style)FindResource("PrimaryButton"),
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var content = new StackPanel { Width = 260 };
        KeyboardNavigation.SetTabNavigation(content, KeyboardNavigationMode.Cycle);
        content.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Label"), Text = vm.UserName + " · 更新后操作", Margin = new Thickness(0, 0, 0, 7)
        });
        content.Children.Add(mode);
        content.Children.Add(kind);
        content.Children.Add(name);
        content.Children.Add(status);
        content.Children.Add(save);
        var border = new Border
        {
            Child = content,
            Padding = new Thickness(11),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1)
        };
        border.SetResourceReference(Border.BackgroundProperty, "PopupBackground");
        border.SetResourceReference(Border.BorderBrushProperty, "StrokeMid");
        var popup = new Popup
        {
            PlacementTarget = button, Placement = PlacementMode.Bottom, VerticalOffset = 4,
            StaysOpen = false, AllowsTransparency = true, Child = border
        };
        bool loading = true;
        string bindingError = "";
        string[] dragons = [], groups = [];

        void Refresh()
        {
            bool chooseTask = mode.SelectedIndex == namedTaskIndex;
            kind.Visibility = name.Visibility = chooseTask ? Visibility.Visible : Visibility.Collapsed;
            bool hasNamedTask = name.SelectedItem is string;
            save.IsEnabled = mode.SelectedIndex == 0
                || (!loading && bindingError.Length == 0 && (!chooseTask || hasNamedTask));
            status.Text = mode.SelectedIndex == 0 ? "" : loading ? "正在读取该账号的 BGI 配置…" : bindingError;
            if (chooseTask && !loading && bindingError.Length == 0 && name.Items.Count == 0)
                status.Text = "该账号没有可选的配置。";
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        void LoadNames(string? selected = null)
        {
            name.ItemsSource = kind.SelectedIndex == 0 ? dragons : groups;
            name.SelectedItem = selected;
            Refresh();
        }

        name.SelectionChanged += (_, _) => Refresh();
        mode.SelectionChanged += (_, _) => Refresh();
        kind.SelectionChanged += (_, _) => LoadNames();
        save.Click += (_, _) =>
        {
            if (_running || !_rows.Contains(vm)
                || !string.Equals(path, BgiPathResolver.Normalize(BgiPathResolver.GetPath(vm.UserName)),
                    StringComparison.OrdinalIgnoreCase))
            {
                status.Text = "BGI 路径已变更，请关闭后重新设置。";
                status.Visibility = Visibility.Visible;
                return;
            }
            if (experimental != ExperimentalModule.Enabled)
            {
                popup.IsOpen = false;
                ShowAfterUpdateSummary(vm, button);
                return;
            }
            var action = mode.SelectedIndex switch
            {
                1 when experimental && ExperimentalModule.Enabled => new BgiAfterUpdateAction(path, BgiAfterUpdateMode.ResumeOriginal),
                int selected when selected == namedTaskIndex && name.SelectedItem is string task => new BgiAfterUpdateAction(path,
                    kind.SelectedIndex == 0 ? BgiAfterUpdateMode.StartOneDragon : BgiAfterUpdateMode.StartGroup, task),
                _ => new BgiAfterUpdateAction()
            };
            App.Config.Settings.SetBgiUpdateAction(vm.UserName, action);
            ConfigStore.Save(App.Config);
            ShowAfterUpdateSummary(vm, button);
            popup.IsOpen = false;
        };
        Refresh();
        popup.IsOpen = true;
        mode.Focus();

        try
        {
            (dragons, groups) = await Task.Run(() => BgiEditorRuntime.ReadUpdateTaskChoices(vm.UserName, path));
        }
        catch (Exception ex) when (ex is EditorFault or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            bindingError = "无法读取该账号的 BGI 配置：" + ex.Message;
        }
        if (!popup.IsOpen) return;
        loading = false;
        var selectedKind = kind.SelectedIndex == 0 ? BgiAfterUpdateMode.StartOneDragon : BgiAfterUpdateMode.StartGroup;
        LoadNames(current.Mode == selectedKind ? current.TaskName : null);
    }

}
