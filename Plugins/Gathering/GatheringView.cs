using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Plugins.Gathering;

internal sealed class GatheringView : ScrollViewer
{
    private sealed record Row(GatheringPlan Plan, string Label);
    private sealed record Choice<T>(T Value, string Label);

    private readonly GatheringPlugin plugin;
    private readonly ComboBox account = new() { DisplayMemberPath = nameof(MessagingTarget.Name), MinWidth = 220 };
    private readonly ListBox tasks = new() { DisplayMemberPath = nameof(Row.Label), MinHeight = 100, MaxHeight = 230 };
    private readonly TextBox name = new() { MaxLength = 80, MinWidth = 220 };
    private readonly TextBox uid = new() { MaxLength = 10, MinWidth = 135 };
    private readonly TextBox route = new() { IsReadOnly = true, MinWidth = 240 };
    private readonly TextBox cooldown = new() { MaxLength = 12, MinWidth = 120 };
    private readonly ComboBox combat = Choices(new Choice<GatheringCombat>(GatheringCombat.Route, "保留路线动作"),
        new Choice<GatheringCombat>(GatheringCombat.FillEmptyTargets, "空白目标点补一次普通攻击和战技"));
    private readonly ComboBox pickup = Choices(new Choice<GatheringPickup>(GatheringPickup.Route, "保留路线动作"),
        new Choice<GatheringPickup>(GatheringPickup.InteractAtTargets, "在目标点多按一次拾取键 F"));
    private readonly ComboBox travel = Choices(new Choice<GatheringTravel>(GatheringTravel.Route, "保留路线速度"),
        new Choice<GatheringTravel>(GatheringTravel.Walk, "无动作地面路点步行"), new Choice<GatheringTravel>(GatheringTravel.Run, "无动作地面路点跑步"),
        new Choice<GatheringTravel>(GatheringTravel.Dash, "无动作地面路点冲刺"));
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly Button run, runDue, cancel;
    private readonly Dictionary<string, string> sessionStatus = new(StringComparer.OrdinalIgnoreCase);
    private GatheringStore? store;
    private string? profile;
    private CancellationToken accountLife;
    private Guid editing;
    private bool syncing, active;

    internal GatheringView(GatheringPlugin owner)
    {
        plugin = owner;
        Focusable = false;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var layout = new StackPanel { Margin = new Thickness(16) };
        Content = layout;
        layout.Children.Add(new TextBlock { Text = "独立采集 CD", FontSize = 19, FontWeight = FontWeights.SemiBold });
        layout.Children.Add(Field("Windows 会话", account));
        account.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            status.Text = Target is { } selected && sessionStatus.TryGetValue(GatheringPlugin.Session(selected), out var message) ? message : "";
            Reload(resetEditor: true);
        };
        AutomationProperties.SetName(tasks, "采集任务");
        tasks.SetResourceReference(StyleProperty, "GlassListBox");
        tasks.SelectionChanged += (_, _) => { if (!syncing) Fill((tasks.SelectedItem as Row)?.Plan); };
        layout.Children.Add(tasks);
        run = ButtonFor("运行所选任务", async () => await StartAsync(due: false));
        runDue = ButtonFor("运行本会话已到期任务", async () => await StartAsync(due: true));
        cancel = ButtonFor("停止本会话", async () => await StopSelectedAsync());
        cancel.IsEnabled = false;
        layout.Children.Add(new WrapPanel { Children = { run, runDue, cancel, ButtonFor("刷新", Refresh) } });
        layout.Children.Add(Field("任务名称", name));
        layout.Children.Add(Field("游戏 UID", uid));
        layout.Children.Add(Field("BetterGI 路线", route, ButtonFor("选择 JSON", PickRoute)));
        layout.Children.Add(Field("冷却时间（小时）", cooldown));
        layout.Children.Add(Field("战斗", combat));
        layout.Children.Add(Field("拾取", pickup));
        layout.Children.Add(Field("赶路", travel));
        layout.Children.Add(new WrapPanel { Children = { ButtonFor("新建任务", () => { tasks.SelectedItem = null; Fill(null); }),
            ButtonFor("保存任务", Save), ButtonFor("批量添加路线", async () => await AddRoutesAsync()), ButtonFor("删除任务", Remove) } });
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        layout.Children.Add(status);
        layout.Children.Add(new TextBlock
        {
            Text = "路线完成后开始计时。通用战斗和拾取选项按路线目标点执行，完成时间不代表已取得物品。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        Fill(null);
    }

    private MessagingTarget? Target => account.SelectedItem as MessagingTarget;

    internal void SetActive(bool value)
    {
        if (active != value)
        {
            active = value;
            if (value) plugin.RunChanged += RefreshRunButtons;
            else plugin.RunChanged -= RefreshRunButtons;
        }
        if (value) Refresh();
    }

    internal void Refresh()
    {
        try
        {
            string key = ModuleMessaging.ProfileKey;
            var currentLife = ModuleMessaging.AccountLifetime;
            string? old = Target?.Id;
            if (profile != key || accountLife != currentLife)
            {
                Fill(null);
                sessionStatus.Clear();
                status.Text = "";
            }
            profile = key;
            accountLife = currentLife;
            store = null;
            var permitted = AccountScope.Accounts().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var targets = ModuleMessaging.Targets().Where(item => permitted.Contains(item.Id)).ToArray();
            syncing = true;
            account.ItemsSource = targets;
            account.SelectedItem = targets.FirstOrDefault(target => target.Id == old) ?? targets.FirstOrDefault();
            syncing = false;
            Reload(resetEditor: true);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        {
            syncing = true;
            account.ItemsSource = null;
            tasks.ItemsSource = null;
            syncing = false;
            profile = null;
            store = null;
            sessionStatus.Clear();
            Fill(null);
            status.Text = "暂时无法读取采集任务，请核对登录状态和配置目录。";
            RefreshRunButtons();
        }
    }

    private void Reload(bool resetEditor)
    {
        try
        {
            var selected = Target;
            store = null;
            if (selected != null && profile != null) store = GatheringPlugin.Store(profile, selected.Id);
            var list = selected == null ? [] : (store?.Read() ?? []).Where(plan => plan.AccountId == selected.Id).ToArray();
            var now = DateTimeOffset.UtcNow;
            var rows = list.Select(plan => new Row(plan, plan.Name + " · " + (plan.IsDue(now) ? "可运行" :
                "可运行时间 " + plan.AvailableAt!.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture)))).ToArray();
            syncing = true;
            tasks.ItemsSource = rows;
            tasks.SelectedItem = rows.FirstOrDefault(row => row.Plan.Id == editing);
            syncing = false;
            if (resetEditor) Fill((tasks.SelectedItem as Row)?.Plan);
            RefreshRunButtons();
        }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        {
            syncing = false;
            status.Text = "采集任务配置无法读取，请检查配置文件后重试。";
        }
    }

    private void Fill(GatheringPlan? plan)
    {
        editing = plan?.Id ?? Guid.Empty;
        name.Text = plan?.Name ?? "";
        uid.Text = plan?.Uid ?? "";
        route.Text = plan?.RoutePath ?? "";
        cooldown.Text = (plan?.CooldownHours ?? 24).ToString(CultureInfo.CurrentCulture);
        combat.SelectedValue = plan?.Combat ?? GatheringCombat.Route;
        pickup.SelectedValue = plan?.Pickup ?? GatheringPickup.Route;
        travel.SelectedValue = plan?.Travel ?? GatheringTravel.Route;
    }

    private void PickRoute()
    {
        var picker = new OpenFileDialog { Filter = "BetterGI 路线 (*.json)|*.json", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        route.Text = picker.FileName;
        string fileName = Path.GetFileNameWithoutExtension(picker.FileName);
        if (name.Text.Length == 0) name.Text = fileName[..Math.Min(80, fileName.Length)];
    }

    private async Task AddRoutesAsync()
    {
        try
        {
            if (CurrentStore() is not { } current || Target is not { } target)
                throw new InvalidOperationException("请先选择 Windows 会话。");
            string gameUid = uid.Text.Trim();
            if (gameUid.Length is not (9 or 10) || gameUid[0] == '0' || !gameUid.All(char.IsAsciiDigit))
                throw new InvalidDataException("请先填写这些路线使用的游戏 UID。");
            if (!GatheringPlan.TryCooldown(cooldown.Text, out decimal hours))
                throw new InvalidDataException("冷却时间应为 0 到 720 小时，可填写小数。");
            var picker = new OpenFileDialog { Filter = "BetterGI 路线 (*.json)|*.json", CheckFileExists = true, Multiselect = true };
            var life = accountLife;
            if (picker.ShowDialog(Window.GetWindow(this)) != true || life.IsCancellationRequested) return;
            var paths = picker.FileNames;
            var result = await Task.Run(() => current.AddRoutes(target.Id, gameUid, hours, paths), life);
            if (life.IsCancellationRequested || accountLife != life || Target?.Id != target.Id) return;
            Reload(resetEditor: false);
            status.Text = $"已添加 {result.Added} 项，跳过 {result.Skipped} 项重复路线。新任务保留原路线设置。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
        { status.Text = error is InvalidDataException or InvalidOperationException ? error.Message : "未能批量保存路线。"; }
    }

    private void Save()
    {
        try
        {
            if (CurrentStore() is not { } current || Target is not { } target)
                throw new InvalidOperationException("请先选择 Windows 会话。");
            if (!GatheringPlan.TryCooldown(cooldown.Text, out decimal hours))
                throw new InvalidDataException("冷却时间应为 0 到 720 小时，可填写小数。");
            var plan = new GatheringPlan(editing == Guid.Empty ? Guid.NewGuid() : editing, name.Text.Trim(), target.Id,
                uid.Text.Trim(), route.Text, hours, (GatheringCombat)combat.SelectedValue, (GatheringPickup)pickup.SelectedValue,
                (GatheringTravel)travel.SelectedValue);
            editing = current.Save(plan).Id;
            Reload(resetEditor: true);
            status.Text = "任务设置已保存。";
        }
        catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        { status.Text = error is InvalidOperationException or InvalidDataException ? error.Message : "未能保存采集任务，请检查配置目录。"; }
    }

    private void Remove()
    {
        try
        {
            if (editing == Guid.Empty || CurrentStore() is not { } current) return;
            if (MessageBox.Show(Window.GetWindow(this), "删除所选采集任务和对应的冷却记录？", "删除采集任务",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (current.Remove(editing)) status.Text = "任务已删除。";
            Reload(resetEditor: true);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
        { status.Text = "未能删除任务，请检查配置目录。"; }
    }

    private async Task StartAsync(bool due)
    {
        if (Target is not { } target || profile is not { } key || accountLife.IsCancellationRequested) return;
        var life = accountLife;
        string session = GatheringPlugin.Session(target);
        if (plugin.RunState(target, key, life).Busy) return;
        try
        {
            if (CurrentStore() is not { } current) return;
            var now = DateTimeOffset.UtcNow;
            Guid[] ids = due ? current.Read().Where(plan => plan.AccountId == target.Id && plan.IsDue(now)).Select(plan => plan.Id).ToArray() :
                tasks.SelectedItem is Row row ? [row.Plan.Id] : [];
            if (ids.Length == 0)
            {
                status.Text = due ? "所选会话暂无已到期任务。" : "请选择已保存的任务。";
                return;
            }
            Report(session, key, life, "正在请求执行器…");
            await plugin.RunAsync(target, ids, message => Report(session, key, life, message));
        }
        catch (OperationCanceledException) { Report(session, key, life, "采集任务已停止。"); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        { Report(session, key, life, error is InvalidOperationException ? error.Message : "无法启动所选采集任务。"); }
        finally
        {
            if (!life.IsCancellationRequested && profile == key && accountLife == life && Target?.Id == target.Id)
                Reload(resetEditor: false);
            else RefreshRunButtons();
        }
    }

    private async Task StopSelectedAsync()
    {
        try { if (Target is { } target && CurrentStore() != null) await plugin.CancelAsync(target); }
        catch (InvalidOperationException) { Refresh(); }
        catch (AggregateException) { status.Text = "部分停止操作未确认，正在等待会话退出。"; }
    }

    private void RefreshRunButtons()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshRunButtons);
            return;
        }
        var selected = Target;
        var state = selected != null && profile is { } key && !accountLife.IsCancellationRequested
            ? plugin.RunState(selected, key, accountLife) : (Busy: false, CanStop: false);
        run.IsEnabled = runDue.IsEnabled = !state.Busy && !accountLife.IsCancellationRequested && selected?.Online == true;
        cancel.IsEnabled = state.CanStop;
    }

    private void Report(string session, string key, CancellationToken life, string message)
    {
        if (Dispatcher.CheckAccess()) Apply();
        else if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(Apply);

        void Apply()
        {
            if (life.IsCancellationRequested || profile != key || accountLife != life) return;
            sessionStatus[session] = message;
            if (Target is { } selected && StringComparer.OrdinalIgnoreCase.Equals(session, GatheringPlugin.Session(selected)))
                status.Text = message;
        }
    }

    private GatheringStore? CurrentStore() => !accountLife.IsCancellationRequested && accountLife == ModuleMessaging.AccountLifetime &&
        profile == ModuleMessaging.ProfileKey ? store : null;

    private static ComboBox Choices<T>(params Choice<T>[] items) => new()
    {
        ItemsSource = items, DisplayMemberPath = nameof(Choice<T>.Label), SelectedValuePath = nameof(Choice<T>.Value), MinWidth = 220,
    };

    private static FrameworkElement Field(string title, Control input, Button? extra = null)
    {
        var label = new Label { Content = title, Target = input, MinWidth = 145, VerticalAlignment = VerticalAlignment.Center };
        var row = new WrapPanel { Margin = new Thickness(0, 5, 0, 0), Children = { label, input } };
        AutomationProperties.SetLabeledBy(input, label);
        if (input is TextBox) input.SetResourceReference(StyleProperty, "GlassTextBox");
        if (extra != null) row.Children.Add(extra);
        return row;
    }

    private static Button ButtonFor(string label, Action click)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 6, 8, 0) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        button.Click += (_, _) => click();
        return button;
    }
}
