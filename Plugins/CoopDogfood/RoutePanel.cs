using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed record RouteRole(string Id, string Session, string Name, string Uid, BitmapSource? Image, string Avatar, string TeamName = "", string[]? Routes = null, string Room = "");

internal sealed class RouteConflictException() : InvalidOperationException("所选会话已有任务，请在原会话停止后再试。");

// The identity comes only from the co-op roster.
internal sealed partial class RoutePanel : StackPanel
{
    internal enum Page { Match, Rooms, Configuration, Solo }
    private readonly bool guest;
    private Page page;
    private RouteRole? role;
    private readonly StackPanel form = new(), setup = new(), routeSection = new(), management = new();
    private readonly WrapPanel identity = new(), controls = new(), fields = new();
    private readonly TextBlock hint = Label(""), status = Label("");
    private readonly TextBox avatar = Field("", "出战角色", 144), team = Field("", "队伍名", 168);
    private readonly Button start = ButtonFor("开始调试"), stop = ButtonFor("停止调试");
    private readonly Button exitProbe = ButtonFor("验证退出联机");
    private readonly CheckBox[] routes;
    private string[] singlePlan, teamPlan;
    private bool Single => page == Page.Solo;
    private CancellationTokenSource? cancellation;
    internal Task Pending { get; private set; } = Task.CompletedTask;
    internal bool Busy => cancellation != null;
    internal IReadOnlyCollection<string> ActiveAccounts { get; private set; } = [];
    internal Func<Dictionary<string, Job>, Action<string, string>, CancellationToken, Task>? Run { get; set; }
    internal Func<Dictionary<string, Job>, Action<string, string>, CancellationToken, Task>? Match { get; set; }
    internal Action? Finished { get; set; }
    internal void Cancel() => cancellation?.Cancel();

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 10, 5) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return label;
    }
    private static Button ButtonFor(string title)
    {
        var button = new Button { Content = title, Margin = new(0, 5, 10, 5), Padding = new(12, 5, 12, 5) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        return button;
    }

    private static TextBlock Heading(string text)
    {
        var title = Label(text);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new(0, 12, 10, 4);
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return title;
    }

    internal RoutePanel(bool guest)
    {
        this.guest = guest;
        page = guest ? Page.Solo : Page.Match;
        Children.Add(form);
        if (!guest) BuildRooms();
        form.Children.Add(setup);
        if (!guest) setup.Children.Add(Heading("当前角色"));
        setup.Children.Add(identity);
        if (!guest)
        {
            foreach (var (title, field) in new[] { ("队伍名", team), ("出战角色", avatar) })
            {
                var caption = Label(title);
                caption.VerticalAlignment = VerticalAlignment.Center;
                fields.Children.Add(new WrapPanel { Margin = new(0, 0, 16, 0), Children = { caption, field } });
            }
            setup.Children.Add(fields);
        }
        setup.Children.Add(hint);
        string[] names = guest ? ["2P 度假村 · 3 段", "3P 智障厅 · 1 段", "4P 踏鞴砂 · 1 段"]
            : ["07 城西", "08 城东", "09 城东北", "10 城西南", "99 明蕴镇神像"];
        string[] ids = guest ? PotRoutes.GuestGroups : PotRoutes.Hashes.Keys.ToArray();
        singlePlan = [ids[0]];
        teamPlan = ids;
        var choices = new WrapPanel { Margin = new(0, 6, 0, 4) };
        routes = ids.Select((id, i) => new CheckBox { Content = names[i], Tag = id, IsChecked = i == 0,
            Margin = new(0, 5, 16, 5), VerticalAlignment = VerticalAlignment.Center }).ToArray();
        foreach (var route in routes) choices.Children.Add(route);
        if (!guest) SelectRoutes(teamPlan);
        var all = ButtonFor("全选路线");
        var clear = ButtonFor("清空");
        AutomationProperties.SetName(clear, "清空路线选择");
        all.Click += (_, _) => SelectRoutes(ids);
        clear.Click += (_, _) => SelectRoutes([]);
        choices.Children.Add(all);
        choices.Children.Add(clear);
        routeChoices = choices;
        form.Children.Add(routeSection);
        if (!guest) routeSection.Children.Add(Heading("执行路线"));
        routeSection.Children.Add(choices);
        if (guest) routeSection.Children.Add(Label("按 2P → 3P → 4P 顺序跑所选路线，每组结束核对终点，不申请联机、不等车。"));
        stop.IsEnabled = false;
        controls.Margin = new(0, 12, 0, 0);
        start.SetResourceReference(StyleProperty, "PrimaryButton");
        controls.Children.Add(start);
        if (!guest) controls.Children.Add(save);
        controls.Children.Add(stop);
        if (guest)
        {
            controls.Children.Add(exitProbe);
            exitProbe.ToolTip = "仅在当前会话验证控制和退出，不跑路线。房主回到单人模式会让队员离开。";
            AutomationProperties.SetHelpText(exitProbe, (string)exitProbe.ToolTip);
            exitProbe.Click += (_, _) => { if (!Busy) Pending = RunAsync(true); };
        }
        Children.Add(controls);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Children.Add(status);
        stop.Click += (_, _) => Cancel();
        start.Click += (_, _) => { if (!Busy) Pending = RunAsync(); };
        Render();
    }

    private string[] Plan() => routes.Where(r => r.IsChecked == true).Select(r => (string)r.Tag).ToArray();
    private void SelectRoutes(string[] selected)
    {
        foreach (var route in routes) route.IsChecked = selected.Contains((string)route.Tag);
    }

    internal void SelectPage(Page next)
    {
        if (guest || page == next) return;
        if (Single != (next == Page.Solo))
        {
            if (Single) singlePlan = Plan(); else teamPlan = Plan();
            SelectRoutes(next == Page.Solo ? singlePlan : teamPlan);
        }
        page = next;
        if (!Busy) status.Text = "";
        Render();
    }

    internal void SetRole(RouteRole? current)
    {
        if (Busy) return;
        bool changed = role?.Id != current?.Id || role?.Uid != current?.Uid;
        role = current;
        if (changed)
        {
            status.Text = "";
            team.Text = current?.TeamName ?? "";
            avatar.Text = current?.Avatar ?? "";
            if (!guest) ResetRooms(current);
        }
        identity.Children.Clear();
        if (current != null)
        {
            string name = $"{current.Session} · {current.Name}";
            identity.Children.Add(Label(name));
            if (current.Image != null)
            {
                var image = new Image { Source = current.Image, MaxWidth = 120, Height = 26, Margin = new(0, 0, 14, 0) };
                AutomationProperties.SetName(image, name + " 昵称截图");
                identity.Children.Add(image);
            }
            identity.Children.Add(Label("UID " + current.Uid));
        }
        Render();
    }

    private void Render()
    {
        bool available = role != null;
        bool manage = page == Page.Rooms;
        bool matching = page == Page.Match;
        bool configure = page == Page.Configuration;
        roomPanel.Visibility = available && (matching || manage) ? Visibility.Visible : Visibility.Collapsed;
        management.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        fields.Visibility = available && configure ? Visibility.Visible : Visibility.Collapsed;
        setup.Visibility = !available || configure || Single ? Visibility.Visible : Visibility.Collapsed;
        identity.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        team.IsEnabled = avatar.IsEnabled = available;
        routeSection.Visibility = available && (configure || Single) ? Visibility.Visible : Visibility.Collapsed;
        routeChoices.IsEnabled = Single || SelectedRoom == null;
        start.Visibility = available && (matching || Single) && !Busy ? Visibility.Visible : Visibility.Collapsed;
        save.Visibility = available && configure && !Busy ? Visibility.Visible : Visibility.Collapsed;
        stop.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
        start.Content = Single ? guest ? "开始占位调试" : "开始调试" : "手动上线";
        if (!Busy) stop.Content = Single ? "停止调试" : "手动下线";
        start.IsEnabled = exitProbe.IsEnabled = available && !Busy && (matching || Single);
        save.IsEnabled = available && !Busy && configure;
        exitProbe.Visibility = available && !Busy ? Visibility.Visible : Visibility.Collapsed;
        hint.Text = !available ? "请先在「联机狗粮 → 角色与配置组」为当前会话绑定唯一角色。"
            : guest ? "先退出已有联机，房主退回单人会让队员离开。世界权限统一设为「确认后可加入」。"
            : Single ? "仅调试当前会话。07 需要万叶，可单选 99 测试传送。"
            : SelectedRoom != null ? "出战角色请放在队伍首位。路线由所选房间指定。"
            : "出战角色请放在队伍首位。四人队或选择 07 时，队内需要一名万叶。";
    }

    private static string? UserMessage(Exception error) =>
        error.Data["SoulLink.GameAutomation.UserMessage"] is string message &&
            message.Length is > 0 and <= 80 && !message.Any(char.IsControl) ? message : null;

    private async Task RunAsync(bool exitOnly = false)
    {
        bool single = Single;
        if (role is not { } selected || page is Page.Rooms or Page.Configuration || (single ? Run : Match) is not { } execute) return;
        var plan = exitOnly ? Array.Empty<string>() : Plan();
        var jobs = Jobs(selected, plan, single, exitOnly);
        if (!single && !CheckPlan(jobs)) return;
        if (single ? !PotRoutes.ValidGroup(jobs) : !PotRoutes.ValidQueue(jobs))
        {
            status.Text = !exitOnly && plan.Length == 0 ? "请至少选择一条路线。" :
                single && plan.Contains("07") && !jobs.Values.Any(j => j.Avatar == "万叶") ? "07 需要万叶，请核对出战角色或取消该路线。" :
                single ? "请检查角色绑定和 UID。" : "请选择至少一条 07 至 10 路线。";
            return;
        }
        using var source = new CancellationTokenSource();
        ActiveAccounts = jobs.Keys.ToArray();
        cancellation = source;
        form.IsEnabled = start.IsEnabled = exitProbe.IsEnabled = false;
        stop.IsEnabled = true;
        Render();
        status.Text = exitOnly ? $"正在验证 {selected.Name} 退出联机，不跑路线。" :
            single ? $"正在调试 {selected.Name}，请保持原神在前台。" : $"{selected.Name} 已请求匹配，请保持原神在前台。";
        string? exitResult = null;
        void Progress(string id, string text)
        {
            if (exitOnly && id == selected.Id && text is PotRoutes.Exited or PotRoutes.AlreadySolo)
                exitResult = text;
            void Show()
            {
                if (cancellation == source && id == selected.Id)
                    status.Text = text switch
                    { "ready" => "等待组队", "party" => "已核对队伍", _ => text };
            }
            if (Dispatcher.CheckAccess()) Show(); else Dispatcher.InvokeAsync(Show);
        }
        try
        {
            await execute(jobs, Progress, source.Token);
            status.Text = exitOnly ? (exitResult ?? "未收到退出验证结果") + "。" :
                guest ? "已核对所选占位路线终点，调试结束。" : "所选路线已完成。";
        }
        catch (Exception error)
        {
            // Worker failures contain a short, validated stage message. Other exceptions may include private paths.
            status.Text = source.IsCancellationRequested ? "已停止。"
                : error is NotSupportedException ? "请更新轻量化BGI执行器后再试。"
                : error is RouteConflictException conflict ? conflict.Message
                : UserMessage(error) ?? "任务中断，请检查角色绑定、执行器与会话进度。";
            ApplicationLog.Write("app", $"feature=coop_dogfood task={(guest ? "seat_test" : "pots")} result={error.GetType().Name}");
        }
        finally
        {
            cancellation = null;
            ActiveAccounts = [];
            form.IsEnabled = true;
            stop.IsEnabled = false;
            Render();
            Finished?.Invoke();
        }
    }
}
