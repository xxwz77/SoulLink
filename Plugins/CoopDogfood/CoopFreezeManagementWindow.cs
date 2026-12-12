using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using SoulLink.Views;
using FrozenUser = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.FrozenUser;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopFreezeManagementWindow : CoopAdminWindow
{
    private sealed record Row(FrozenUser Account, string Name, string Details);
    private readonly ListBox _frozen = new();
    private readonly Button _refresh = Button("刷新");
    private readonly Button _unfreeze = Button("解冻所选账号", "PrimaryButton");

    internal CoopFreezeManagementWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
        : base(api, session, authorized, viewToken, "联机冻结管理", 720, 530)
    {
        _frozen.SetResourceReference(StyleProperty, "GlassListBox");
        _frozen.ItemTemplate = RowTemplate();
        AutomationProperties.SetName(_frozen, "已冻结的联机账号");
        var hint = new TextBlock
        {
            Text = "北京时间当日累计 3 次炸车会冻结联机资格。同一车的多份举报只计一次。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(hint, Dock.Top);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(new WrapPanel { Children = { _refresh, _unfreeze } });
        footer.Children.Add(Status);
        DockPanel.SetDock(footer, Dock.Bottom);
        SetBody(Card(new DockPanel { Children = { hint, footer, _frozen } }));
        _refresh.Click += (_, _) => Refresh();
        _unfreeze.Click += (_, _) => Unfreeze();
        _frozen.SelectionChanged += (_, _) => UpdateControls();
        Loaded += FirstLoad;
        UpdateControls();
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        Refresh();
    }

    private void Refresh() => Run(RefreshAsync, "正在读取冻结列表…");

    private async Task RefreshAsync()
    {
        var accounts = await Api.ReadFrozenAsync(Session, Token);
        if (!Current()) return;
        var previous = (_frozen.SelectedItem as Row)?.Account.OwnerId;
        var rows = accounts.Select(account =>
        {
            string name = account.OwnerLabel ?? $"账号 {account.OwnerId[..8]}";
            string expiration = account.FrozenUntil is { } until
                ? until.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "（北京时间）"
                : "管理员解冻后恢复";
            return new Row(account, name, account.Reason == "ride-failures"
                ? $"当日累计炸车 {account.Failures} 次 · 解冻时间 {expiration}"
                : $"管理员冻结 · {expiration}");
        }).OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _frozen.ItemsSource = rows;
        _frozen.SelectedItem = rows.FirstOrDefault(row => StringComparer.OrdinalIgnoreCase.Equals(row.Account.OwnerId, previous));
        Status.Text = rows.Length == 0 ? "当前没有冻结的联机账号。" : $"共 {rows.Length} 个冻结账号。";
        UpdateControls();
    }

    private void Unfreeze()
    {
        if (IsBusy || !Current() || _frozen.SelectedItem is not Row row ||
            !ThemedMessage.Confirm(this, "解除联机冻结", $"允许「{row.Name}」重新上线联机？") ||
            !Current() || !ReferenceEquals(_frozen.SelectedItem, row)) return;
        Run(async () =>
        {
            await Api.SetFrozenAsync(Session, row.Account.OwnerId, frozen: false, target: null, Token);
            await RefreshAsync();
            if (Current()) Status.Text = $"已解除「{row.Name}」的联机冻结。";
        }, "正在解除联机冻结…", writing: true);
    }

    protected override void UpdateControls()
    {
        _refresh.IsEnabled = _frozen.IsEnabled = !IsBusy && Current();
        _unfreeze.IsEnabled = _refresh.IsEnabled && _frozen.SelectedItem is Row;
    }

    private static DataTemplate RowTemplate()
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Name)));
        label.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        panel.AppendChild(label);
        var details = new FrameworkElementFactory(typeof(TextBlock));
        details.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Details)));
        details.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        details.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        details.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
        panel.AppendChild(details);
        return new DataTemplate { VisualTree = panel };
    }
}
