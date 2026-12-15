using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Views;
using ActionKind = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.PotAction;
using Row = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.PotAdminRow;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopPotManagementWindow : CoopAdminWindow
{
    private readonly ComboBox _mode = new() { Items = { "全部盗罐房间", "在线盗罐角色" }, SelectedIndex = 0, MinWidth = 175 };
    private readonly ListBox _rows = new();
    private readonly Button _refresh = Button("刷新");
    private readonly Button _previous = Button("上一页");
    private readonly Button _next = Button("下一页");
    private readonly Button _closeRoom = Button("解散所选房间");
    private readonly Button _offline = Button("下线所选角色");
    private readonly Button _freeze = Button("冻结所属账号");
    private readonly List<string?> _pages = [null];
    private string? _nextCursor;
    private bool Online => _mode.SelectedIndex == 1;

    internal CoopPotManagementWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
        : base(api, session, authorized, viewToken, "盗罐房间与在线角色", 780, 550)
    {
        _rows.SetResourceReference(StyleProperty, "GlassListBox");
        AutomationProperties.SetName(_rows, "盗罐管理列表");
        var scope = Field("管理范围", _mode);
        DockPanel.SetDock(scope, Dock.Top);
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(new WrapPanel { Children = { _refresh, _previous, _next, _closeRoom, _offline, _freeze } });
        footer.Children.Add(Status);
        DockPanel.SetDock(footer, Dock.Bottom);
        SetBody(Card(new DockPanel { Children = { scope, footer, _rows } }));
        _mode.SelectionChanged += (_, _) => LoadPage(0, reset: true);
        _rows.SelectionChanged += (_, _) => UpdateControls();
        _refresh.Click += (_, _) => LoadPage(0);
        _previous.Click += (_, _) => LoadPage(-1);
        _next.Click += (_, _) => LoadPage(1);
        _closeRoom.Click += (_, _) => Moderate(ActionKind.Close);
        _offline.Click += (_, _) => Moderate(ActionKind.Offline);
        _freeze.Click += (_, _) => Moderate(ActionKind.Freeze);
        Loaded += FirstLoad;
        UpdateControls();
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        LoadPage(0);
    }

    private void LoadPage(int step, bool reset = false)
    {
        if (IsBusy || !Current()) return;
        if (reset)
        {
            _pages.Clear();
            _pages.Add(null);
            _nextCursor = null;
        }
        if (step < 0 && _pages.Count < 2 || step > 0 && _nextCursor == null) return;
        Run(() => ReadPageAsync(step), "正在核对盗罐联机状态…");
    }

    private async Task ReadPageAsync(int step)
    {
        string? after = step > 0 ? _nextCursor : step < 0 ? _pages[^2] : _pages[^1];
        _rows.ItemsSource = null;
        var page = await Api.ReadPotAdminAsync(Session, Online, after, Token);
        if (!Current()) return;
        if (step > 0) _pages.Add(after);
        if (step < 0) _pages.RemoveAt(_pages.Count - 1);
        _nextCursor = page.Next;
        _rows.ItemsSource = page.Rows;
        Status.Text = $"第 {_pages.Count} 页 · 本页 {page.Rows.Length} 项";
    }

    private void Moderate(ActionKind action)
    {
        if (IsBusy || !Current() || _rows.SelectedItem is not Row row) return;
        string warning = action switch
        {
            ActionKind.Close => $"解散以下盗罐房间？正在进行的队伍也会结束。\n{row.Label}",
            ActionKind.Offline => $"让盗罐角色 {row.Uid} 下线？该角色所在的队伍可能中断。",
            _ => $"冻结角色 {row.Uid} 所属的整个 SoulLink 账号？这将中断该账号的狗粮和盗罐联机，可在「联机冻结管理」解冻。"
        };
        if (!ThemedMessage.Confirm(this, "确认联机管理操作", warning, danger: true) ||
            !Current() || !ReferenceEquals(row, _rows.SelectedItem)) return;
        Run(async () =>
        {
            _rows.ItemsSource = null;
            await Api.ModeratePotAsync(Session, row, action, Token);
            if (!Current()) return;
            await ReadPageAsync(0);
            if (Current()) Status.Text = "操作成功。 " + Status.Text;
        }, "正在核对并执行管理操作…", writing: true);
    }

    protected override void UpdateControls()
    {
        bool ready = !IsBusy && Current();
        _mode.IsEnabled = _rows.IsEnabled = _refresh.IsEnabled = ready;
        _previous.IsEnabled = ready && _pages.Count > 1;
        _next.IsEnabled = ready && _nextCursor != null;
        _closeRoom.Visibility = Online ? Visibility.Collapsed : Visibility.Visible;
        _offline.Visibility = _freeze.Visibility = Online ? Visibility.Visible : Visibility.Collapsed;
        _closeRoom.IsEnabled = ready && !Online && _rows.SelectedItem is Row { Id: not null };
        _offline.IsEnabled = _freeze.IsEnabled = ready && Online && _rows.SelectedItem is Row { Uid: not null };
    }
}
