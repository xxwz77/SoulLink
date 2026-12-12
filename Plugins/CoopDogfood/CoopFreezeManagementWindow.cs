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
    private readonly Button _unfreeze = Button("解冻所选角色", "PrimaryButton");

    internal CoopFreezeManagementWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
        : base(api, session, authorized, viewToken, "联机冻结管理", 720, 530)
    {
        _frozen.SetResourceReference(StyleProperty, "GlassListBox");
        _frozen.ItemTemplate = RowTemplate();
        AutomationProperties.SetName(_frozen, "联机冻结列表");
        var hint = new TextBlock
        {
            Text = "按游戏 UID 计次，同车只记一次。北京时间当日累计 3 次炸车或检测到禁止联机时冻结该角色。解冻不清除炸弹榜记录。",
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
        var previous = (_frozen.SelectedItem as Row)?.Account;
        var rows = accounts.Select(account =>
        {
            string name = account.Uid is { } uid
                ? $"角色 UID {uid}" + (account.OwnerLabel is { } label ? $" · {label}" : "")
                : $"账号 {account.OwnerLabel ?? account.OwnerId![..8]}";
            string expiration = account.FrozenUntil is { } until
                ? until.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "（北京时间）"
                : "管理员解冻后恢复";
            return new Row(account, name, account.Reason switch
            {
                "manual" => $"管理员手动冻结账号 · {expiration}",
                "coop-prohibited" => $"禁止联机 · 角色解冻时间 {expiration}",
                _ when account.Uid == null => $"旧版记录缺少角色 UID，无法单独解冻 · {expiration}",
                _ => $"本角色当日累计炸车 {account.Failures} 次 · 解冻时间 {expiration}"
            });
        }).OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _frozen.ItemsSource = rows;
        _frozen.SelectedItem = rows.FirstOrDefault(row => previous != null && row.Account.Uid == previous.Uid &&
            StringComparer.OrdinalIgnoreCase.Equals(row.Account.OwnerId, previous.OwnerId));
        Status.Text = rows.Length == 0 ? "当前没有联机冻结记录。" : $"共 {rows.Length} 条冻结记录。";
        UpdateControls();
    }

    private void Unfreeze()
    {
        if (IsBusy || !Current() || _frozen.SelectedItem is not Row row || !row.Account.CanUnfreeze) return;
        string prompt = row.Account.Uid is { } uid
            ? $"仅解除角色 UID {uid} 的联机冻结并重置该角色计次？其他角色和账号限制不变。"
            : $"解除「{row.Name}」的管理员手动冻结？各角色的炸车冻结不变。";
        if (!ThemedMessage.Confirm(this, "解除联机冻结", prompt) ||
            !Current() || !ReferenceEquals(_frozen.SelectedItem, row)) return;
        Run(async () =>
        {
            if (row.Account.Uid is { } roleUid)
                await Api.UnfreezeRoleAsync(Session, roleUid, Token);
            else if (row.Account.Reason == "manual" && row.Account.OwnerId is { } ownerId)
                await Api.SetFrozenAsync(Session, ownerId, frozen: false, target: null, Token);
            await RefreshAsync();
            if (Current()) Status.Text = $"已解除「{row.Name}」的联机冻结。";
        }, "正在解除联机冻结…", writing: true);
    }

    protected override void UpdateControls()
    {
        _refresh.IsEnabled = _frozen.IsEnabled = !IsBusy && Current();
        var selected = (_frozen.SelectedItem as Row)?.Account;
        _unfreeze.Content = selected?.Reason == "manual" ? "解除账号手动冻结" : "解冻所选角色";
        _unfreeze.IsEnabled = _refresh.IsEnabled && selected?.CanUnfreeze == true;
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
