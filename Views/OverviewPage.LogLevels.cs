using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private static readonly (BgiLogLevel Level, string Label)[] LogLevelChoices =
    [
        (BgiLogLevel.Critical, "致命"),
        (BgiLogLevel.Error, "错误"),
        (BgiLogLevel.Warning, "警告"),
        (BgiLogLevel.Information, "信息与常规运行事件"),
        (BgiLogLevel.Debug, "调试"),
        (BgiLogLevel.Trace, "跟踪"),
        (BgiLogLevel.Unclassified, "未标注等级"),
    ];

    private BgiLogLevel _logLevels = BgiLogLevel.All;

    private void RestoreLogLevels(ConfigStore.UiState state)
    {
        _logLevels = (BgiLogLevel)(state.OverviewLogLevels ?? (int)BgiLogLevel.All) & BgiLogLevel.All;
        UpdateLogLevelButton();
    }

    private void UpdateLogLevelButton()
    {
        int selected = LogLevelChoices.Count(choice => (_logLevels & choice.Level) != 0);
        LogLevelFilterButton.Content = _logLevels == BgiLogLevel.All ? "日志等级" : $"日志等级 · {selected}/{LogLevelChoices.Length}";
        AutomationProperties.SetName(LogLevelFilterButton, $"筛选日志等级，已勾选 {selected} 项，共 {LogLevelChoices.Length} 项");
    }

    private void LogLevelFilter_Click(object sender, RoutedEventArgs e)
    {
        var menu = LogLevelFilterButton.ContextMenu ??= CreateLogLevelMenu();
        SyncLogLevelMenu(menu);
        menu.IsOpen = true;
        if (KeyboardFocusPresentation.Current.FromKeyboard && menu.Items[0] is MenuItem first)
            first.Focus();
    }

    private ContextMenu CreateLogLevelMenu()
    {
        var menu = new ContextMenu { PlacementTarget = LogLevelFilterButton, Placement = PlacementMode.Bottom };
        AutomationProperties.SetName(menu, "日志等级");
        menu.PreviewKeyDown += (_, key) =>
        {
            if (key.Key != Key.Tab) return;
            var items = menu.Items.OfType<MenuItem>().Where(item => item.IsEnabled).ToArray();
            int current = System.Array.FindIndex(items, item => item.IsKeyboardFocusWithin);
            bool back = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            int next = current < 0 ? back ? items.Length - 1 : 0 :
                (current + (back ? -1 : 1) + items.Length) % items.Length;
            if (next >= 0 && next < items.Length) key.Handled = items[next].Focus();
        };
        foreach (var (level, label) in LogLevelChoices)
        {
            var item = new MenuItem { Header = label, Tag = level, IsCheckable = true, StaysOpenOnClick = true };
            item.Click += (_, _) => SetLogLevels(item.IsChecked ? _logLevels | level : _logLevels & ~level, menu);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        AddPreset("显示全部等级", BgiLogLevel.All);
        AddPreset("仅警告及以上", BgiLogLevel.Critical | BgiLogLevel.Error | BgiLogLevel.Warning);
        return menu;

        void AddPreset(string label, BgiLogLevel levels)
        {
            var item = new MenuItem { Header = label, StaysOpenOnClick = true };
            item.Click += (_, _) => SetLogLevels(levels, menu);
            menu.Items.Add(item);
        }
    }

    private void SyncLogLevelMenu(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (item.Tag is BgiLogLevel level) item.IsChecked = (_logLevels & level) != 0;
    }

    private void SetLogLevels(BgiLogLevel levels, ContextMenu menu)
    {
        if (_logLevels == levels) return;
        _logLevels = levels;
        SyncLogLevelMenu(menu);
        UpdateLogLevelButton();
        var state = ConfigStore.LoadState();
        state.OverviewLogLevels = (int)levels;
        ConfigStore.SaveState(state);
        if (_liveLogAccountId != null)
            RefreshLiveLog();
        else if (_historySelection is { } history)
            StartHistoryLogRead(history, retainOffset: !_showRawLog || _rawRoute == null);
    }

    private string NoMatchingLogLevels => _logLevels == BgiLogLevel.None
        ? "请勾选要显示的日志等级。" : "没有符合所选等级的日志。";
}
