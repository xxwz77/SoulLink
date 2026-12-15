using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Views;
using State = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.MaintenanceState;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopMaintenanceWindow : CoopAdminWindow
{
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    private readonly TextBox _time = new() { MaxLength = 16, MinWidth = 195, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _schedule = Button("预约禁止联机", "PrimaryButton");
    private readonly Button _block = Button("立即禁止");
    private readonly Button _clear = Button("取消预约");
    private readonly Button _refresh = Button("刷新");
    private readonly Action<State> _publish;
    private State? _state;

    internal CoopMaintenanceWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized,
        CancellationToken viewToken, Action<State> publish)
        : base(api, session, authorized, viewToken, "禁止联机 · 狗粮与盗罐", 680, 415)
    {
        _publish = publish;
        _time.SetResourceReference(StyleProperty, "GlassTextBox");
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        var hint = new TextBlock
        {
            Text = "生效时，在线未发车的角色下线，已发车的队伍继续跑完。关闭窗口不影响预约。维护没有结束时间，需管理员手动解除。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 16)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var form = new StackPanel { Children = {
            _notice, hint, Field("开始时间（北京时间，格式为 yyyy-MM-dd HH:mm）", _time),
            new WrapPanel { Children = { _schedule, _block, _clear, _refresh } }, Status
        } };
        SetBody(Card(new ScrollViewer { Content = form, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }));
        _schedule.Click += (_, _) => Change("schedule");
        _block.Click += (_, _) => Change("block");
        _clear.Click += (_, _) => Change("clear");
        _refresh.Click += (_, _) => Refresh();
        Loaded += (_, _) => Refresh();
        UpdateControls();
    }

    private void Refresh() => Run(async () =>
    {
        _state = null;
        var next = await Api.MaintenanceAsync(Session, Token);
        if (Current()) Accept(next);
    }, "正在核对联机状态…");

    internal void Sync(State next)
    {
        if (!IsBusy && Current() && _state is { } old && next.Revision > old.Revision)
            Accept(next, publish: false);
    }

    private void Accept(State next, bool publish = true)
    {
        _state = next;
        _notice.Text = next.StartsAt == null ? "当前允许联机，尚未预约维护。" : next.Notice;
        _time.Text = State.Display(next.StartsAt ?? next.ServerNow + 3600);
        Status.Text = $"已核对 · 北京时间 {State.Display(next.ServerNow)}";
        UpdateControls();
        if (publish) _publish(next);
    }

    private void Change(string action)
    {
        if (!Current() || IsBusy || _state is not { } state) return;
        long? start = null;
        if (action == "schedule")
        {
            start = state.ParseFuture(_time.Text);
            if (!start.HasValue || start == state.StartsAt)
            {
                Status.Text = "请填写新的未来时间，例如 " + State.Display(state.EstimatedNow + 3600) + "。";
                return;
            }
        }
        string description = action switch
        {
            "clear" when state.Active => "解除狗粮和盗罐的联机限制？解除后允许重新上线和发车，原队列不会恢复。",
            "clear" => $"取消北京时间 {State.Display(state.StartsAt!.Value)} 的联机维护预约？",
            _ => (start.HasValue ? $"北京时间 {State.Display(start.Value)}" : "立即") +
                "将狗粮和盗罐在线未发车的角色下线，禁止新上线和新发车，直到管理员手动解除。已发车的队伍继续跑完。确认执行？"
        };
        if (!ThemedMessage.Confirm(this, "确认联机维护设置", description, danger: true) || !Current() ||
            !ReferenceEquals(state, _state)) return;
        Run(async () =>
        {
            _state = null;
            var next = await Api.MaintenanceAsync(Session, Token, state, action, start);
            if (Current()) Accept(next);
        }, "正在保存联机维护设置…", writing: true);
    }

    protected override void UpdateControls()
    {
        _refresh.IsEnabled = Current() && !IsBusy;
        _schedule.IsEnabled = _time.IsEnabled = _block.IsEnabled = _refresh.IsEnabled && _state is { Active: false };
        _clear.IsEnabled = _refresh.IsEnabled && _state?.StartsAt != null;
        _schedule.Content = _state is { StartsAt: not null, Active: false } ? "修改预约" : "预约禁止联机";
        _clear.Content = _state?.Active == true ? "解除禁止联机" : "取消预约";
    }
}
