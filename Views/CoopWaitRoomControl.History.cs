using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private sealed record RideOutcomeFilter(string Label, string Value);
    private sealed record ReportTarget(Guid Seat, string Label);

    private readonly TabControl _rideTabs = new();
    private readonly ComboBox _rideRange = new()
    {
        MinWidth = 130, ItemsSource = new[] { "自己的发车记录", "全部发车记录" }, SelectedIndex = 0
    };
    private readonly TextBox _rideSearch = new() { Width = 210, MaxLength = CoopPresenceAccess.RideHistorySearchLimit };
    private readonly ComboBox _rideOutcome = new()
    {
        MinWidth = 110, DisplayMemberPath = nameof(RideOutcomeFilter.Label), SelectedValuePath = nameof(RideOutcomeFilter.Value),
        ItemsSource = new RideOutcomeFilter[] { new("全部", ""), new("成功", "succeeded"), new("炸车", "failed"), new("待核实", "unknown") },
        SelectedIndex = 0
    };
    private readonly Button _searchRides = new() { Content = "搜索" };
    private readonly Button _refreshRides = new() { Content = "刷新记录" };
    private readonly Button _moreRides = new() { Content = "加载更早记录", HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
    private readonly StackPanel _rideItems = new() { Focusable = false };
    private readonly TextBlock _rideStatus = Text("", "TextSecondary");
    private readonly TextBlock _localRideStatus = Text("", "TextSecondary");
    private CoopOwnerHistoryScope? _rideScope;
    private CancellationTokenSource? _rideRead;
    private Task _readRides = Task.CompletedTask;
    private Task _rideReportPending = Task.CompletedTask;
    private bool _trackingRideHistory;
    private int _rideOwnerRefreshPosted;
    private string _rideSearchTerm = "";
    private string? _rideNextBefore;

    private FrameworkElement BuildRideWorkspace()
    {
        var filters = new WrapPanel { Margin = new(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Top };
        _rideSearch.ToolTip = "输入车号、日期、昵称、UID 或 SoulLink 账号";
        AutomationProperties.SetHelpText(_rideSearch, "输入车号、日期、昵称、UID 或 SoulLink 账号。按 Enter 搜索。");
        Field(filters, "记录范围", _rideRange);
        Field(filters, "搜索车次", _rideSearch);
        Field(filters, "结果", _rideOutcome);
        foreach (var button in new[] { _searchRides, _refreshRides, _moreRides })
        {
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Padding = new(12, 4, 12, 4);
            button.MinHeight = 30;
            button.VerticalAlignment = VerticalAlignment.Bottom;
            button.Margin = new(5, 0, 0, 6);
        }
        filters.Children.Add(_searchRides);
        filters.Children.Add(_refreshRides);
        AutomationProperties.SetLiveSetting(_rideStatus, AutomationLiveSetting.Polite);

        _searchRides.Click += (_, _) => SearchRideHistory();
        _rideSearch.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SearchRideHistory();
        };
        _rideOutcome.SelectionChanged += (_, _) => RequestRideHistory(append: false);
        _rideRange.SelectionChanged += (_, _) => RequestRideHistory(append: false);
        _refreshRides.Click += (_, _) => RequestRideHistory(append: false);
        _moreRides.Click += (_, _) => RequestRideHistory(append: true);

        _rideTabs.Items.Add(new TabItem { Header = "发车记录", Content = Section(filters, _rideStatus, _rideItems, _moreRides) });
        _rideTabs.Items.Add(new TabItem { Header = "炸弹榜", Content = BuildRideLeaderboards("bomb") });
        _rideTabs.Items.Add(new TabItem { Header = "妈妈榜", Content = BuildRideLeaderboards("mama") });
        _rideTabs.Items.Add(new TabItem { Header = "收益榜", Content = BuildRideLeaderboards("gain") });
        _rideTabs.SelectedIndex = 0;
        _rideTabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, _rideTabs)) return;
            UpdateRideHistorySubscription();
        };
        return _rideTabs;
    }

    private void UpdateRideHistorySubscription()
    {
        bool track = _activity != null && !_showPots && _sections.SelectedIndex == RidesPage && _rideTabs.SelectedIndex == 0;
        if (track == _trackingRideHistory) return;
        _trackingRideHistory = track;
        if (track)
        {
            RemoteLink.Changed += RideOwnerChanged;
            RenderRides();
        }
        else
        {
            RemoteLink.Changed -= RideOwnerChanged;
            CancelRideHistoryRead();
            _rideScope = null;
            _rideNextBefore = null;
            _rideSearchTerm = "";
            _rideSearch.Clear();
            _rideOutcome.SelectedIndex = 0;
            _rideRange.SelectedIndex = 0;
            _rideItems.Children.Clear();
            SetRideStatus("");
        }
    }

    private void RideOwnerChanged()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _rideOwnerRefreshPosted, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _rideOwnerRefreshPosted, 0);
            if (_trackingRideHistory) RenderRides();
        }, DispatcherPriority.DataBind);
    }

    private void RenderRides()
    {
        if (!_trackingRideHistory) return;
        var scope = CoopPresenceAccess.CurrentOwnerHistoryScope();
        if (scope != _rideScope)
        {
            CancelRideHistoryRead();
            if (_rideScope != null)
            {
                _rideScope = null;
                _rideSearchTerm = "";
                _rideSearch.Clear();
                _rideRange.SelectedIndex = 0;
            }
            _rideScope = scope;
            _rideNextBefore = null;
            _rideItems.Children.Clear();
            if (scope != null) RequestRideHistory(append: false);
        }
        SetRideQueryControls();
        if (scope == null) RenderLocalRides();
    }

    private void RenderLocalRides()
    {
        SetRideStatus("登录 SoulLink 账号后可查询近七天的车号、锁定名单和结果。");
        if (_getAccess() is not CoopPresenceAccess access) return;
        var beijing = TimeSpan.FromHours(8);
        var firstDay = new DateTimeOffset(DateTimeOffset.UtcNow.ToOffset(beijing).Date.AddDays(-6), beijing);
        var rides = RolesForSession().Select(role => (Role: role, Status: access.ReadRoleStatus(role.Selection)))
            .Where(item => item.Status?.Ride is { } ride && ride.StartedAt >= firstDay).OrderByDescending(item => item.Status!.Ride!.StartedAt)
            .Select(item => $"{Local(item.Status!.Ride!.StartedAt)} · {item.Role.Label}\n配置组 {item.Status.Ride.GroupName} · " +
                $"{LaunchText(item.Status.LaunchState)}\n{StageText(item.Status)}").ToArray();
        _localRideStatus.Text = rides.Length == 0 ? "本会话暂无本机发车记录。" : string.Join("\n\n", rides);
        if (!_rideItems.Children.Contains(_localRideStatus)) _rideItems.Children.Add(_localRideStatus);
    }

    private void SearchRideHistory()
    {
        if (!_trackingRideHistory || _rideScope == null) return;
        string query = _rideSearch.Text.Trim();
        if (query.Length > CoopPresenceAccess.RideHistorySearchLimit || query.Any(char.IsControl))
        {
            SetRideStatus("搜索词最多 80 个字符，请使用单行文字。");
            _rideSearch.Focus();
            return;
        }
        _rideSearchTerm = query;
        RequestRideHistory(append: false);
    }

    private void RequestRideHistory(bool append)
    {
        if (!_trackingRideHistory || _activity is not { } activity || _rideScope is not { } scope ||
            _getAccess() is not CoopPresenceAccess access || append && (_rideRead != null || _rideNextBefore == null)) return;
        if (scope != CoopPresenceAccess.CurrentOwnerHistoryScope())
        {
            RenderRides();
            return;
        }
        CancelRideHistoryRead();
        string? before = append ? _rideNextBefore : null;
        if (!append)
        {
            _rideNextBefore = null;
            _rideItems.Children.Clear();
        }
        var request = CancellationTokenSource.CreateLinkedTokenSource(activity.Token);
        _rideRead = request;
        SetRideStatus(append ? "正在加载更早记录…" : "正在读取近七天的发车记录…");
        SetRideQueryControls();
        var operation = ShowRideHistoryAsync(access, scope, _rideSearchTerm, _rideOutcome.SelectedValue as string ?? "",
            before, _rideRange.SelectedIndex == 1, request);
        _readRides = _readRides.IsCompleted ? operation : Task.WhenAll(_readRides, operation);
    }

    private async Task ShowRideHistoryAsync(CoopPresenceAccess access, CoopOwnerHistoryScope scope, string search, string outcome,
        string? before, bool allRecords, CancellationTokenSource request)
    {
        bool Current() => !request.IsCancellationRequested && ReferenceEquals(_rideRead, request) && _trackingRideHistory &&
            scope == CoopPresenceAccess.CurrentOwnerHistoryScope();
        try
        {
            var page = await access.ReadOwnerRideHistoryAsync(scope, search, outcome, before, allRecords, request.Token);
            if (!Current() || page == null) return;
            var owned = page.Rides.SelectMany(ride => ride.Members.Where(member => member.IsMine)).Select(member => member.Seat).ToHashSet();
            var local = new Dictionary<Guid, CoopRoleStatus>();
            foreach (var seat in access.AuthorizedSeats().Where(item => owned.Contains(item.Selection.Seat)))
                if (access.ReadRoleStatus(seat.Selection) is { Ride: not null } status) local.Add(seat.Selection.Seat, status);
            foreach (var ride in page.Rides) _rideItems.Children.Add(RideCard(ride, local));
            _rideNextBefore = page.NextBefore;
            SetRideStatus(_rideItems.Children.Count == 0 ? "没有匹配的发车记录。" : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException or ArgumentException)
        {
            if (Current())
            {
                SetRideStatus("暂时无法读取发车记录，请刷新后重试。");
                ApplicationLog.Write("app", $"feature=coop_presence phase=owner_history result=unconfirmed error={ex.GetType().Name}");
            }
        }
        finally
        {
            if (ReferenceEquals(_rideRead, request))
            {
                _rideRead = null;
                SetRideQueryControls();
            }
            request.Dispose();
        }
    }

    private void CancelRideHistoryRead()
    {
        if (_rideRead is not { } request) return;
        _rideRead = null;
        request.Cancel();
    }

    private void SetRideQueryControls()
    {
        bool signedIn = _rideScope != null;
        _rideSearch.IsEnabled = _searchRides.IsEnabled = _rideOutcome.IsEnabled = _rideRange.IsEnabled = signedIn;
        _refreshRides.IsEnabled = signedIn && _rideRead == null;
        _moreRides.IsEnabled = _rideRead == null;
        _moreRides.Visibility = signedIn && _rideNextBefore != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetRideStatus(string value)
    {
        if (_rideStatus.Text == value) return;
        _rideStatus.Text = value;
        _rideStatus.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UIElementAutomationPeer.FromElement(_rideStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private FrameworkElement RideCard(CoopRideHistoryItem ride, IReadOnlyDictionary<Guid, CoopRoleStatus> local)
    {
        var content = new StackPanel();
        var title = Text(ride.RideNumber, "TextPrimary");
        title.FontWeight = FontWeights.SemiBold;
        title.FontSize = 15;
        content.Children.Add(title);
        Guid? responsible = ride is { Outcome: "failed", OutcomeReason: "explicit-player-failure" or "coop-prohibited" } &&
            ride.Members.Any(member => member.Seat == ride.ResponsibleSeat) ? ride.ResponsibleSeat : null;
        string result = ride.Outcome switch { "succeeded" => "成功", "failed" => "炸车", _ => "待核实" };
        string reason = ReasonText(ride.OutcomeReason);
        if (ride.OutcomeReason == "host-offline" && ride.Members.FirstOrDefault(m => m.Role == "main") is { } main &&
            Observed(main) == 1)
            reason = Reports(main).Contains("host-stopped")
                ? "房主上报 BetterGI 任务中断，本车已释放"
                : "房主下线或在线凭据到期，未收到任务停止回报";
        string outcome = $"{ride.DepartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} · {result}";
        if (ride.RoomName is { } room) outcome += $" · {room}";
        if (reason.Length != 0) outcome += " · " + reason;
        if (ride.Outcome == "failed" && responsible == null && ride.OutcomeReason != "host-offline")
            outcome += " · 责任待核实";
        content.Children.Add(Text(outcome, ride.Outcome == "failed" ? "RoseBrush" : "TextSecondary"));
        // Older hosts do not expose optional position evidence. Never infer it from dispatch order.
        static int? Observed(CoopRideHistoryMember m) =>
            m.GetType().GetProperty("ObservedPosition")?.GetValue(m) as int?;
        static string[] Reports(CoopRideHistoryMember m) =>
            m.GetType().GetProperty("JoinReports")?.GetValue(m) as string[] ?? [];
        if (ride.Outcome == "failed")
        {
            var missing = ride.Members.Where(m => m.Role != "main" && Observed(m) == 0 &&
                !Reports(m).Contains("guest-entered")).Select(m => m.Name).ToArray();
            if (missing.Length > 0)
                content.Children.Add(Text($"未确认入场（{missing.Length}/3） · {string.Join("、", missing)}", "RoseBrush"));
        }
        foreach (var member in ride.Members.OrderBy(m => Observed(m) is > 0 and var pos ? pos : 5))
        {
            string account = string.IsNullOrWhiteSpace(member.OwnerLabel) ? "账号未提供" : member.OwnerLabel;
            string label = $"{account} · {member.Name} · {member.Uid} · {(member.Role == "main" ? "大号" : "小号")}";
            if (Observed(member) is > 0 and var position) label = $"{position}P · " + label;
            if (ride.Outcome == "failed" && Observed(member) == 0)
            {
                var reports = Reports(member).Select(code => code switch
                {
                    "guest-not-found" => "未搜到房主",
                    "guest-entry-denied" => "游戏拒绝进入",
                    "guest-name-mismatch" => "名字模板不匹配",
                    "guest-join-waiting" => "申请后等待放行",
                    "guest-entered" => "已进世界，未确认占位",
                    "guest-join-timeout" => "申请超时",
                    "guest-start-failed" or "guest-executor-failed" or "guest-route-failed" or "guest-template-unavailable" => ReasonText(code),
                    _ => ""
                }).Where(value => value.Length > 0).Distinct().ToArray();
                label += reports.Length == 0 ? " · 无入场回报" : " · 小号曾上报 " + string.Join("、", reports);
            }
            if (member.IsMine) label += " · 我的角色";
            if (member.Seat == responsible) label += " · 责任人";
            var memberLine = Text(label, member.IsMine ? "DesktopAccent" : "TextPrimary");
            if (member.IsMine || member.Seat == responsible) memberLine.FontWeight = FontWeights.SemiBold;
            content.Children.Add(memberLine);
            if (member.IsMine && local.TryGetValue(member.Seat, out var status) && status.Ride is { } ownRide && ownRide.Ride == ride.RideId)
                content.Children.Add(Text($"配置组 {ownRide.GroupName} · {LaunchText(status.LaunchState)}\n{StageText(status)}", "TextSecondary"));
        }
        AddReportControls(content, ride);
        return Card(content, new(0, 0, 0, 8));
    }

    private static bool CanReport(CoopRideHistoryItem ride) =>
        ride.Outcome != "succeeded" && ride.OutcomeReason != "coop-prohibited" && ride.Members.Any(member => member.IsMine) &&
        ride.DepartedAt > DateTimeOffset.UtcNow.AddHours(-24);

    private void AddReportControls(StackPanel card, CoopRideHistoryItem ride)
    {
        if (!CanReport(ride) || _rideScope is not { } scope) return;
        var candidates = ride.Members.Where(member => !member.IsMine).OrderBy(member => member.Position)
            .Select(member => new ReportTarget(member.Seat, $"{member.Name} · {member.Uid}")).ToArray();
        if (candidates.Length == 0) return;
        var targets = new ComboBox
        {
            MinWidth = 160, ItemsSource = candidates, DisplayMemberPath = nameof(ReportTarget.Label),
            Margin = new Thickness(0, 0, 6, 5)
        };
        AutomationProperties.SetName(targets, "选择本车被举报成员");
        var submit = new Button { Content = "提交举报", IsEnabled = false, Margin = new Thickness(0, 0, 0, 5) };
        submit.SetResourceReference(StyleProperty, "GhostButton");
        targets.SelectionChanged += (_, _) => submit.IsEnabled = targets.SelectedItem is ReportTarget && _rideReportPending.IsCompleted;
        var feedback = Text("", "TextSecondary");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var form = new StackPanel
        {
            Children = { new WrapPanel { Children = { targets, submit } }, feedback }
        };
        var report = new Expander
        {
            Header = "举报本车炸车", Content = form, Margin = new Thickness(0, 6, 0, 0)
        };
        card.Children.Add(report);
        submit.Click += (_, _) =>
        {
            if (_activity is not { } activity || targets.SelectedItem is not ReportTarget target ||
                !_rideReportPending.IsCompleted || !ReportScopeCurrent(scope) || !CanReport(ride)) return;
            if (!ThemedMessage.Confirm(Window.GetWindow(this), "确认举报本车炸车",
                $"确认「{target.Label}」导致 {ride.RideNumber} 炸车？请核对车次和成员。") ||
                !ReportScopeCurrent(scope) || !CanReport(ride)) return;
            _rideReportPending = ReportRideAsync(scope, ride, target, targets, submit, feedback, activity.Token);
        };
    }

    private bool ReportScopeCurrent(CoopOwnerHistoryScope scope) =>
        _trackingRideHistory && _rideScope == scope && CoopPresenceAccess.CurrentOwnerHistoryScope() == scope;

    private async Task ReportRideAsync(CoopOwnerHistoryScope scope, CoopRideHistoryItem ride, ReportTarget target,
        ComboBox targets, Button submit, TextBlock feedback, CancellationToken ct)
    {
        targets.IsEnabled = submit.IsEnabled = false;
        feedback.Text = "正在提交同车举报…";
        try
        {
            await _roomSettingsApi.ReportRideAsync(scope.SessionIdentity, ride.RideId, target.Seat, ct);
            if (ReportScopeCurrent(scope)) feedback.Text = "举报已受理，同一车的多份举报只计一次。";
            CoopModuleActivity.Write(SelectedAccountId, null, "同车举报", "已受理");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (!ReportScopeCurrent(scope)) return;
            feedback.Text = e switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Conflict } => "车次状态已变化，请刷新发车记录。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => "无法确认当前账号有本车举报资格。",
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "联机后台尚未提供举报功能，或车次已过期。",
                _ => "暂未核对举报是否受理，可以重试。"
            };
            targets.IsEnabled = submit.IsEnabled = true;
        }
    }

    private static string ReasonText(string? reason) => reason switch
    {
        "group-completed" => "配置组已完成",
        "group-failed" => "配置组执行失败",
        "coop-prohibited" => "检测到角色禁止联机，本车已结束，报错角色已冻结",
        "host-offline" => "房主离线或中断，本车已取消，小号席位已释放",
        "placeholder-timeout" => "小号占位超时，记为房主炸车",
        "script-failed" => "脚本执行失败",
        "explicit-player-failure" => "已核实成员导致本车失败",
        "join-timeout" => "入场等待超时",
        "guest-start-failed" => "小号启动失败",
        "guest-route-failed" => "小号已入场，执行占位失败",
        "guest-executor-failed" => "小号入场前执行失败",
        "guest-template-unavailable" => "小号未能取得房主昵称截图",
        "readiness-timeout" => "房主等待队员到齐超时，已取消本车",
        "roster-unverified" => "队伍名单待核实",
        "release-unverified" => "释放状态待核实",
        "required-route-missing" => "缺少所需路线",
        null or "" => "",
        _ => "原因代码 " + reason
    };
}
