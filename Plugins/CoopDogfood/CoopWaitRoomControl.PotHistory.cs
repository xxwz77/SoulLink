using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private const int PotHistoryPage = 5;
    private sealed record PotHistoryBinding(object Owner, string Account, Guid Seat, string Uid);

    private readonly Button _refreshPotHistory = new()
    {
        Content = "刷新记录", IsEnabled = false, Padding = new(12, 4, 12, 4), Margin = new(12, 0, 0, 0)
    };
    private readonly TextBlock _potHistoryStatus = Text("", "TextSecondary");
    private readonly ListBox _potHistoryRows = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new(0, 8, 0, 0),
        Visibility = Visibility.Collapsed
    };
    private FrameworkElement? _potHistoryWorkspace;
    private CancellationTokenSource? _potHistoryRead;
    private PotHistoryBinding? _potHistoryBinding;
    private bool _trackingPotHistory;
    private int _potHistoryRefreshPosted;
    private bool ViewingPotHistory => _activity != null && _showPots && _potSections.SelectedIndex == PotHistoryPage;

    private FrameworkElement BuildPotHistoryWorkspace()
    {
        _refreshPotHistory.SetResourceReference(StyleProperty, "GhostButton");
        _refreshPotHistory.Click += (_, _) =>
        {
            UpdatePotHistoryScope(ViewingPotHistory);
            if (_potHistoryBinding is { } binding) RequestPotHistory(binding);
        };
        _potHistoryRows.SetResourceReference(StyleProperty, "ModuleListBox");
        AutomationProperties.SetName(_potHistoryRows, "本会话的联机盗罐发车记录");
        AutomationProperties.SetLiveSetting(_potHistoryStatus, AutomationLiveSetting.Polite);
        var title = Text("发车记录", "TextPrimary");
        title.FontSize = 17;
        title.FontWeight = FontWeights.SemiBold;
        var toolbar = new WrapPanel { Children = { title, _refreshPotHistory } };
        var header = new StackPanel { Focusable = false, Children = { toolbar, _potHistoryStatus } };
        var content = new Grid { Focusable = false };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(header);
        Grid.SetRow(_potHistoryRows, 1);
        content.Children.Add(_potHistoryRows);
        return Card(content, new Thickness());
    }

    private PotHistoryBinding? ReadPotHistoryBinding()
    {
        if (!ViewingPotHistory || RemoteLink.CoopOwnerSession is not { } owner || SelectedAccountId is not { } account ||
            BoundRole is not { } bound || _getAccess() is not CoopPresenceAccess access ||
            !access.IsAuthorized(bound.Selection) || access.ReadRoleSettings(bound.Selection) is not { } role ||
            role.LocalAccountId != account || string.IsNullOrWhiteSpace(role.Uid)) return null;
        return new(owner, account, bound.Selection.Seat, role.Uid);
    }

    private static bool SamePotHistoryBinding(PotHistoryBinding? left, PotHistoryBinding? right) =>
        left == null ? right == null : right != null && ReferenceEquals(left.Owner, right.Owner) &&
            left.Account == right.Account && left.Seat == right.Seat && left.Uid == right.Uid;

    private void UpdatePotHistoryScope(bool visible)
    {
        if (_trackingPotHistory != visible)
        {
            _trackingPotHistory = visible;
            if (visible) RemoteLink.Changed += PotHistoryOwnerChanged;
            else RemoteLink.Changed -= PotHistoryOwnerChanged;
        }

        var binding = visible ? ReadPotHistoryBinding() : null;
        if (!SamePotHistoryBinding(_potHistoryBinding, binding))
        {
            var previous = _potHistoryRead;
            _potHistoryRead = null;
            previous?.Cancel();
            _potHistoryBinding = binding;
            _potHistoryRows.Items.Clear();
            _potHistoryRows.Visibility = Visibility.Collapsed;
            if (binding != null) RequestPotHistory(binding);
        }
        _refreshPotHistory.IsEnabled = binding != null;
        if (binding == null) SetPotHistoryStatus(!visible ? "" :
            SelectedAccountId == null ? "请先选择本机 Windows 会话。" :
            RemoteLink.CoopOwnerSession == null ? "请登录 SoulLink 账号查看发车记录。" :
            BindingConflict ? "请先为本会话保留一个已授权角色。" : "本会话没有可查询的已绑定角色。");
    }

    private void PotHistoryOwnerChanged()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _potHistoryRefreshPosted, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _potHistoryRefreshPosted, 0);
            if (_trackingPotHistory) UpdatePotHistoryScope(ViewingPotHistory);
        }, DispatcherPriority.DataBind);
    }

    private void RequestPotHistory(PotHistoryBinding binding)
    {
        if (_potHistoryRead != null || _activity is not { } activity ||
            !SamePotHistoryBinding(binding, ReadPotHistoryBinding())) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(activity.Token);
        _potHistoryRead = request;
        SetPotHistoryStatus("正在读取发车记录…");
        var operation = ShowPotHistoryAsync(binding, request);
        _readRides = _readRides.IsCompleted ? operation : Task.WhenAll(_readRides, operation);
    }

    private async Task ShowPotHistoryAsync(PotHistoryBinding binding, CancellationTokenSource request)
    {
        bool Current() => !request.IsCancellationRequested && ReferenceEquals(_potHistoryRead, request) &&
            SamePotHistoryBinding(binding, ReadPotHistoryBinding());
        try
        {
            var rides = await _roomSettingsApi.ReadPotHistoryAsync(binding.Owner, binding.Uid, request.Token);
            if (!Current()) return;
            _potHistoryRows.Items.Clear();
            foreach (var ride in rides.OfType<CoopRoomSettingsApi.Ride>().OrderByDescending(ride => ride.StartedAt))
                _potHistoryRows.Items.Add(PotHistoryRow(ride));
            bool empty = _potHistoryRows.Items.Count == 0;
            _potHistoryRows.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            SetPotHistoryStatus(empty ? "本会话暂无盗罐发车记录。" : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
            OperationCanceledException or InvalidOperationException or ArgumentException)
        {
            if (Current())
            {
                SetPotHistoryStatus(error.Data["SoulLink.GameAutomation.UserMessage"] as string ??
                    "暂时无法读取盗罐发车记录，请刷新后重试。");
                ApplicationLog.Write("app", $"feature=coop_dogfood phase=pot_history error={CoopRoomSettingsApi.PotDiagnostic(error)}");
            }
        }
        finally
        {
            if (ReferenceEquals(_potHistoryRead, request)) _potHistoryRead = null;
            request.Dispose();
        }
    }

    private void SetPotHistoryStatus(string value)
    {
        if (_potHistoryStatus.Text == value) return;
        _potHistoryStatus.Text = value;
        _potHistoryStatus.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UIElementAutomationPeer.FromElement(_potHistoryStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static ListBoxItem PotHistoryRow(CoopRoomSettingsApi.Ride ride)
    {
        string state = ride.State switch
        {
            "running" => "进行中", "done" => "已完成", "failed" => "已失败", _ => "状态待核实"
        };
        string team = PotHistoryText(ride.Team);
        string title = team.Length == 0 ? state : $"{state} · 车号 {team}";
        var lines = new List<string>();
        string started = ride.StartedAt == 0 ? "未记录" : PotHistoryTime(ride.StartedAt);
        string ended = PotHistoryTime(ride.EndedAt);
        lines.Add(ended.Length == 0 ? $"开始 {started}" : $"开始 {started} · 结束 {ended}");
        if (ride.State == "failed" && ride.Reason != "login-retry")
            lines.Add($"终止原因 · {PotHistoryIncident(ride.FailedRound, ride.FailedSeat, ride.Reason)}");

        foreach (var world in (ride.Worlds ?? []).OfType<CoopRoomSettingsApi.RideWorld>().OrderBy(world => world.Round))
        {
            string host = PotHistoryText(world.Host);
            var items = (world.Items ?? []).OfType<CoopRoomSettingsApi.RideItem>()
                .Select(item => (Name: PotHistoryText(item.Name), item.Count))
                .Where(item => item.Count > 0 && item.Name.Length > 0)
                .Select(item => $"{item.Name} ×{item.Count}").ToArray();
            string loot = items.Length == 0 ? "暂无拾取记录" : string.Join("、", items);
            string place = world.Round > 0 ? $"第 {world.Round} 轮" : "轮次未记录";
            lines.Add($"{place}{(host.Length == 0 ? "" : $" · 房主 {host}")} · 我的拾取 · {loot}");
        }

        foreach (var incident in (ride.Incidents ?? []).OfType<CoopRoomSettingsApi.RideIncident>())
        {
            if (ride.State == "failed" && ride.Reason != "login-retry" &&
                incident.Round == ride.FailedRound && incident.Seat == ride.FailedSeat &&
                incident.Reason == ride.Reason) continue;
            lines.Add($"异常 · {PotHistoryIncident(incident.Round, incident.Seat, incident.Reason)}");
        }

        var heading = Text(title, "TextPrimary");
        heading.FontWeight = FontWeights.SemiBold;
        var details = new StackPanel { Focusable = false, Children = { heading } };
        foreach (string line in lines) details.Children.Add(Text(line, "TextSecondary"));
        var row = new ListBoxItem { Content = details, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(row, $"{title}。{string.Join("。", lines)}");
        return row;
    }

    private static string PotHistoryIncident(int round, int seat, string? reason)
    {
        var details = new List<string>();
        if (round > 0) details.Add($"第 {round} 轮");
        if (seat > 0) details.Add($"匹配席位 {seat}");
        details.Add(reason switch
        {
            "login-retry" => "登录异常，已发起重试",
            "login-repeat" => "登录重试后再次异常",
            "login-failed" => "登录失败",
            "execution" => "执行失败",
            "cancelled" => "已取消",
            "network" => "网络中断",
            "left" => "成员离开",
            "timeout" => "等待超时",
            "room-closed" => "房间已关闭",
            "admin-offline" => "管理员已让角色下线",
            "frozen" => "账号已被冻结",
            "role-unavailable" => "角色不可用",
            "protocol" => "匹配状态校验失败",
            _ => "原因未记录"
        });
        return string.Join(" · ", details);
    }

    private static string PotHistoryTime(long seconds) => seconds is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : seconds == 0 ? "" : "未记录";

    private static string PotHistoryText(string? value) => value == null ? "" :
        new string(value.Where(character => !char.IsControl(character)).Take(80).ToArray()).Trim();
}
