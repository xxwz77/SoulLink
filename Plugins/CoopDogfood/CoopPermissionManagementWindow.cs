using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Views;
using CoopPermission = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.CoopPermission;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopPermissionManagementWindow : CoopAdminWindow
{
    private readonly ListBox _users = new() { DisplayMemberPath = nameof(CoopPermission.Label) };
    private readonly TextBox _search = new() { MaxLength = 128 };
    private readonly Button _refresh = Button("刷新");
    private readonly Button _toggle = Button("修改所选账号", "PrimaryButton");
    private CoopPermission[] _snapshot = [];
    private bool _loaded;

    internal CoopPermissionManagementWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
        : base(api, session, authorized, viewToken, "联机权限管理", 720, 530)
    {
        _users.SetResourceReference(StyleProperty, "GlassListBox");
        _search.SetResourceReference(StyleProperty, "GlassTextBox");
        AutomationProperties.SetName(_users, "普通账号的联机权限");
        var search = Field("按账号名称筛选", _search);
        DockPanel.SetDock(search, Dock.Top);
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(new WrapPanel { Children = { _refresh, _toggle } });
        footer.Children.Add(Status);
        DockPanel.SetDock(footer, Dock.Bottom);
        SetBody(Card(new DockPanel { Children = { search, footer, _users } }));
        _search.TextChanged += (_, _) => Filter();
        _users.SelectionChanged += (_, _) => UpdateControls();
        _refresh.Click += (_, _) => Refresh();
        _toggle.Click += (_, _) => Toggle();
        Loaded += FirstLoad;
        UpdateControls();
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        Refresh();
    }

    private void Refresh() => Run(RefreshAsync, "正在读取联机权限…");

    private async Task RefreshAsync()
    {
        var users = await Api.ReadPermissionsAsync(Session, Token);
        if (!Current()) return;
        _loaded = true;
        _snapshot = users.OrderBy(user => user.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Filter();
    }

    private void Filter()
    {
        if (!_loaded) return;
        string query = _search.Text.Trim();
        var previous = (_users.SelectedItem as CoopPermission)?.Id;
        var shown = query.Length == 0 ? _snapshot :
            _snapshot.Where(user => user.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        _users.ItemsSource = shown;
        _users.SelectedItem = shown.FirstOrDefault(user => StringComparer.OrdinalIgnoreCase.Equals(previous, user.Id));
        Status.Text = shown.Length == 0 ? "没有符合条件的普通账号。" : $"显示 {shown.Length} 个普通账号。";
    }

    private void Toggle()
    {
        if (IsBusy || !Current() || _users.SelectedItem is not CoopPermission user) return;
        bool enable = !user.Enabled;
        if (!enable && !ThemedMessage.Confirm(this, "停用联机权限",
            $"关闭「{user.Name}」的联机权限？此账号将无法继续参加联机。", danger: true)) return;
        if (!Current() || !ReferenceEquals(_users.SelectedItem, user)) return;
        Run(async () =>
        {
            await Api.SetPermissionAsync(Session, user.Id, enable, Token);
            await RefreshAsync();
            if (Current()) Status.Text = enable ? $"已开启「{user.Name}」的联机权限。" : $"已关闭「{user.Name}」的联机权限。";
        }, "正在更新联机权限…", writing: true);
    }

    protected override void UpdateControls()
    {
        _refresh.IsEnabled = !IsBusy && Current();
        _users.IsEnabled = _search.IsEnabled = _refresh.IsEnabled && _loaded;
        var user = _users.SelectedItem as CoopPermission;
        _toggle.IsEnabled = _users.IsEnabled && user != null;
        _toggle.Content = user == null ? "修改所选账号" : user.Enabled ? "关闭联机权限" : "开启联机权限";
    }
}
