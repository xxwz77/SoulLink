using System;
using System.Collections.Generic;
using System.IO;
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
    internal const string ScreenshotsUnavailable = "当前轻量化BGI执行器不支持保存截图，请更新执行器。";
    private const string ScreenshotHelp = @"截图只保存在目标游戏会话的本地 %TEMP%\SoulLink\DebugShots，画面可能包含 UID。";
    private bool screenshotPathsSupported;
    private string? screenshotFolder;
    private readonly bool guest;
    private Page page;
    private RouteRole? role;
    private readonly StackPanel form = new(), setup = new(), routeSection = new(), management = new();
    private readonly WrapPanel identity = new(), controls = new(), fields = new();
    private readonly PotImageEditor? template;
    private readonly TextBlock hint = Label(""), status = Label("");
    private readonly TextBox avatar = Field("", "出战角色", 144), team = Field("", "队伍名", 168);
    private readonly Button start = ButtonFor("开始调试"), stop = ButtonFor("停止调试");
    private readonly Button exitProbe = ButtonFor("验证退出联机");
    private readonly CheckBox saveScreenshots = new() { Content = "保存截图", Margin = new(0, 5, 10, 0), IsEnabled = false };
    private readonly TextBlock screenshotHint = Label(ScreenshotHelp);
    private readonly StackPanel screenshotOptions = new();
    private readonly WrapPanel fileOptions = new();
    private readonly TextBlock fileName = Label("");
    private readonly Button useBuiltIn = ButtonFor("使用内置路线");
    private string? routeFile;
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

    private readonly string? preferenceDirectory;
    private bool screenshotRequested;

    private string? PreferencePath()
    {
        if (preferenceDirectory == null || role == null) return null;
        string key = System.Text.Json.JsonSerializer.Serialize(new[] { role.Id, role.Session, role.Uid });
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        string legacy = Path.Combine(preferenceDirectory, hash + (guest ? ".seat.json" : ".pots.json"));
        if (!Path.GetFileName(preferenceDirectory).Equals("coop-debug", StringComparison.OrdinalIgnoreCase)) return legacy;
        var folder = ExecutorFiles.Folder(Path.GetDirectoryName(preferenceDirectory)!, guest ? "联机狗粮" : "联机罐子", "配置文件");
        var path = Path.Combine(folder, hash + "-调试.json");
        if (!File.Exists(path) && File.Exists(legacy))
        {
            ExecutorFiles.Local(preferenceDirectory);
            ExecutorFiles.Write(path, ExecutorFiles.Read(legacy, 1024));
        }
        return path;
    }

    private sealed record DebugSelection(string[] Routes, bool Screenshots);

    private void RestoreDebugSelection()
    {
        singlePlan = [(string)routes[0].Tag];
        screenshotRequested = false;
        try
        {
            if (PreferencePath() is { } path && File.Exists(path))
            {
                if (new FileInfo(path).Length <= 1024 &&
                    System.Text.Json.JsonSerializer.Deserialize<DebugSelection>(ExecutorFiles.Read(path, 1024)) is { Routes: { } ids } saved &&
                    ids.All(id => routes.Any(r => (string)r.Tag == id)))
                {
                    singlePlan = ids;
                    screenshotRequested = saved.Screenshots;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            ApplicationLog.Write("app", $"feature=coop_dogfood task=debug_selection read={error.GetType().Name}");
        }
        if (Single) SelectRoutes(singlePlan);
        saveScreenshots.IsChecked = screenshotRequested && saveScreenshots.IsEnabled;
    }

    private void SaveDebugSelection()
    {
        if (!Single || Busy) return;
        singlePlan = Plan();
        if (saveScreenshots.IsEnabled) screenshotRequested = saveScreenshots.IsChecked == true;
        try
        {
            if (PreferencePath() is not { } path) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ExecutorFiles.Write(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new DebugSelection(singlePlan, screenshotRequested), ExecutorFiles.Json), true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            status.Text = "本次勾选已生效，无法保存到本地。";
            ApplicationLog.Write("app", $"feature=coop_dogfood task=debug_selection write={error.GetType().Name}");
        }
    }

    private readonly Button repeat = ButtonFor("连测 10 轮");
    internal RoutePanel(bool guest, string? preferenceDirectory = null)
    {
        this.preferenceDirectory = preferenceDirectory;
        this.guest = guest;
        page = guest ? Page.Solo : Page.Match;
        Children.Add(form);
        if (!guest) BuildRooms();
        form.Children.Add(setup);
        if (!guest) setup.Children.Add(Heading("当前角色"));
        setup.Children.Add(identity);
        if (!guest)
        {
            foreach (var (title, field) in new[] { ("队伍名（可选）", team), ("出战角色（可选）", avatar) })
            {
                AutomationProperties.SetName(field, title);
                var caption = Label(title);
                caption.VerticalAlignment = VerticalAlignment.Center;
                fields.Children.Add(new WrapPanel { Margin = new(0, 0, 16, 0), Children = { caption, field } });
            }
            setup.Children.Add(fields);
            template = new PotImageEditor(editUid: true);
            setup.Children.Add(template);
        }
        setup.Children.Add(hint);
        string[] names = guest ? ["2P 度假村", "3P 智障厅", "4P 踏鞴砂"]
            : ["07 城西", "08 城东", "09 城东北", "10 城西南"];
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
        all.Click += (_, _) => { SelectRoutes(ids); SaveDebugSelection(); };
        clear.Click += (_, _) => { SelectRoutes([]); SaveDebugSelection(); };
        foreach (var route in routes) route.Click += (_, _) => SaveDebugSelection();
        saveScreenshots.Click += (_, _) => SaveDebugSelection();
        choices.Children.Add(all);
        choices.Children.Add(clear);
        routeChoices = choices;
        form.Children.Add(routeSection);
        if (!guest) routeSection.Children.Add(Heading("执行路线"));
        routeSection.Children.Add(choices);
        if (!guest)
        {
            var select = ButtonFor("选择 BGI 路线");
            select.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 BGI 地图追踪文件", Filter = "BGI 路线 (*.json)|*.json",
                    CheckFileExists = true, Multiselect = false
                };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true) SelectFile(dialog.FileName);
            };
            useBuiltIn.Click += (_, _) => SelectFile(null);
            fileOptions.Children.Add(select);
            fileOptions.Children.Add(useBuiltIn);
            fileOptions.Children.Add(fileName);
            routeSection.Children.Add(fileOptions);
        }
        if (guest) routeSection.Children.Add(Label("按 2P → 3P → 4P 顺序核对占位终点，不申请联机、不等车。每组仅执行最后一份终点路线。"));
        AutomationProperties.SetHelpText(saveScreenshots, ScreenshotHelp);
        screenshotOptions.Children.Add(saveScreenshots);
        screenshotOptions.Children.Add(screenshotHint);
        routeSection.Children.Add(screenshotOptions);
        stop.IsEnabled = false;
        controls.Margin = new(0, 12, 0, 0);
        start.SetResourceReference(StyleProperty, "PrimaryButton");
        controls.Children.Add(start);
        if (!guest) controls.Children.Add(save);
        controls.Children.Add(stop);
        if (guest)
        {
            repeat.ToolTip = "连续执行所选占位路线 10 轮，失败或手动停止时结束。";
            AutomationProperties.SetHelpText(repeat, (string)repeat.ToolTip);
            repeat.Click += (_, _) => { if (!Busy) Pending = RunAsync(rounds: 10); };
            controls.Children.Add(repeat);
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

    internal void SetScreenshotSupport(bool supported, bool pathsSupported = false)
    {
        saveScreenshots.IsEnabled = supported;
        saveScreenshots.IsChecked = supported && screenshotRequested;
        screenshotPathsSupported = pathsSupported;
        RefreshScreenshotHint();
    }

    private void RefreshScreenshotHint()
    {
        string text = screenshotFolder is { } actual ? $"本轮截图保存在 {actual}，画面可能包含 UID。"
            : screenshotPathsSupported && DebugScreenshotPath.PreferredFor(role?.Session) is { } preferred
                ? $"截图保存在 {preferred} 下的本轮子目录，画面可能包含 UID。"
                : ScreenshotHelp;
        screenshotHint.Text = saveScreenshots.IsEnabled ? text : $"{ScreenshotsUnavailable} {ScreenshotHelp}";
        AutomationProperties.SetHelpText(saveScreenshots, screenshotHint.Text);
    }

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

    internal void SelectFile(string? path)
    {
        if (Busy || guest || !Single) return;
        routeFile = path;
        fileName.Text = Path.GetFileName(path) ?? "";
        status.Text = "";
        Render();
    }

    internal void SetRole(RouteRole? current)
    {
        if (Busy) return;
        bool changed = role?.Id != current?.Id || role?.Uid != current?.Uid || role?.Session != current?.Session;
        role = current;
        if (changed)
        {
            routeFile = null;
            fileName.Text = "";
            status.Text = "";
            screenshotFolder = null;
            team.Text = current?.TeamName ?? "";
            avatar.Text = current?.Avatar ?? "";
            if (!guest) ResetRooms(current);
            RestoreDebugSelection();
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
        RefreshScreenshotHint();
        Render();
    }

    private bool _maintenance;
    internal void SetMaintenance(bool active)
    {
        if (_maintenance == active) return;
        _maintenance = active;
        if (!Busy && page == Page.Match) Render();
    }

    private void Render()
    {
        bool available = role != null;
        bool manage = page == Page.Rooms;
        bool matching = page == Page.Match;
        UpdateRoomRole();
        controls.HorizontalAlignment = matching ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        bool configure = page == Page.Configuration;
        roomPanel.Visibility = available && (matching || manage) ? Visibility.Visible : Visibility.Collapsed;
        management.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        fields.Visibility = available && configure ? Visibility.Visible : Visibility.Collapsed;
        if (template != null)
        {
            template.Visibility = fields.Visibility;
            template.IsEnabled = !Busy;
        }
        setup.Visibility = !available || configure || Single ? Visibility.Visible : Visibility.Collapsed;
        identity.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        team.IsEnabled = avatar.IsEnabled = available;
        routeSection.Visibility = available && (configure || Single) ? Visibility.Visible : Visibility.Collapsed;
        fileOptions.Visibility = Single && !guest ? Visibility.Visible : Visibility.Collapsed;
        useBuiltIn.IsEnabled = routeFile != null;
        routeChoices.IsEnabled = Single ? routeFile == null : SelectedRoom == null;
        screenshotOptions.Visibility = Single ? Visibility.Visible : Visibility.Collapsed;
        start.Visibility = available && (matching || Single) && !Busy ? Visibility.Visible : Visibility.Collapsed;
        save.Visibility = available && configure && !Busy ? Visibility.Visible : Visibility.Collapsed;
        stop.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
        start.Content = Single ? guest ? "开始占位调试" : "开始调试" : "手动上线";
        if (!Busy) stop.Content = Single ? "停止调试" : "手动下线";
        start.IsEnabled = exitProbe.IsEnabled = available && !Busy && (matching && !_maintenance || Single);
        save.IsEnabled = available && !Busy && configure;
        repeat.Visibility = exitProbe.Visibility = available && !Busy ? Visibility.Visible : Visibility.Collapsed;
        hint.Text = !available ? "请先在「联机狗粮 → 角色与配置组」为当前会话绑定唯一角色。"
            : guest ? "先退出已有联机，房主退回单人会让队员离开。世界权限统一设为「确认后可加入」。"
            : Single ? routeFile == null ? "仅调试当前会话，可选择内置或本地 BGI 路线，按路线顺序匹配队内可用角色。"
                : "使用当前出战角色。每次开始时重新读取文件，运行中修改下次生效。仅支持已有地图和可识别的动作，单人模式不等联机同步。"
            : configure ? "队伍名与出战角色可分别留空，留空时跳过对应步骤。所有联机队伍至少需要一名万叶。"
            : "所有联机队伍至少需要一名万叶。";
    }

    internal void BindPotImages(string profile, Func<string, byte[]?> shared)
    {
        if (page == Page.Configuration && role is { } current)
            template?.Bind(profile, current.Id, current.Uid, shared);
    }

    private static string? UserMessage(Exception error) =>
        error.Data["SoulLink.GameAutomation.UserMessage"] is string message &&
            message.Length is > 0 and <= 80 && !message.Any(char.IsControl) ? message : null;

    private async Task RunAsync(bool exitOnly = false, int rounds = 1)
    {
        bool single = Single;
        if (!single && _maintenance) return;
        if (role is not { } selected || page is Page.Rooms or Page.Configuration || (single ? Run : Match) is not { } execute) return;
        var plan = exitOnly ? Array.Empty<string>() : Plan();
        var jobs = Jobs(selected, plan, single, exitOnly);
        if (single && !guest && !exitOnly && routeFile is string path)
        {
            try
            {
                using var input = File.OpenRead(path);
                if (input.Length is <= 0 or > Job.FileLimit)
                {
                    status.Text = "请选择非空且不超过 4 MB 的 BGI 路线文件。";
                    return;
                }
                var bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                jobs[selected.Id] = jobs[selected.Id] with
                    { Routes = ["BGI"], FileRoute = bytes, Avatar = "", TeamName = "" };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status.Text = "无法读取 BGI 路线，请核对文件是否存在且可读。";
                return;
            }
        }
        if (!single && !CheckPlan(jobs)) return;
        if (single ? !PotRoutes.ValidGroup(jobs) : !PotRoutes.ValidQueue(jobs))
        {
            status.Text = !exitOnly && plan.Length == 0 ? "请至少选择一条路线。" :
                single ? "请检查角色绑定和 UID。" : "请选择至少一条 07 至 10 路线。";
            return;
        }
        bool capture = jobs[selected.Id].SaveScreenshots;
        if (capture)
        {
            screenshotFolder = null;
            RefreshScreenshotHint();
        }
        using var source = new CancellationTokenSource();
        ActiveAccounts = jobs.Keys.ToArray();
        cancellation = source;
        form.IsEnabled = start.IsEnabled = exitProbe.IsEnabled = false;
        stop.IsEnabled = true;
        Render();
        status.Text = exitOnly ? $"正在验证 {selected.Name} 退出联机，不跑路线。" :
            single ? $"正在调试 {selected.Name}，请保持原神在前台。" : $"{selected.Name} 已请求匹配，请保持原神在前台。";
        int round = 1;
        string Prefix() => rounds > 1 ? $"第 {round}/{rounds} 轮 · " : "";
        string? exitResult = null;
        void Progress(string id, string text)
        {
            if (exitOnly && id == selected.Id && text is PotRoutes.Exited or PotRoutes.AlreadySolo)
                exitResult = text;
            void Show()
            {
                if (cancellation != source || id != selected.Id) return;
                if (capture && DebugScreenshotPath.FromNotice(text) is { } location)
                {
                    var root = location.Shared ? DebugScreenshotPath.ForAccount(selected.Session) ?? DebugScreenshotPath.PreferredRoot
                        : DebugScreenshotPath.TempRoot;
                    screenshotFolder = Path.Combine(root, location.Run);
                    RefreshScreenshotHint();
                    return;
                }
                status.Text = Prefix() + (text switch { "ready" => "等待组队", "party" => "已核对队伍", _ => text });
            }
            if (Dispatcher.CheckAccess()) Show(); else Dispatcher.InvokeAsync(Show);
        }
        try
        {
            for (; round <= rounds; round++)
            {
                source.Token.ThrowIfCancellationRequested();
                if (rounds > 1) status.Text = Prefix() + "开始占位调试";
                await execute(jobs, Progress, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (rounds > 1)
                    ApplicationLog.Write("app", $"feature=coop_dogfood task=seat_test session={selected.Session} round={round}/{rounds} result=completed");
            }
            status.Text = exitOnly ? (exitResult ?? "未收到退出验证结果") + "。" :
                rounds > 1 ? $"已完成 {rounds} 轮占位调试，所选终点均已核对。" :
                guest ? "已核对所选占位路线终点，调试结束。" : "所选路线已完成。";
        }
        catch (Exception error)
        {
            // Worker failures contain a short, validated stage message. Other exceptions may include private paths.
            status.Text = Prefix() + (source.IsCancellationRequested ? "已停止。"
                : error is RouteConflictException conflict ? conflict.Message
                : UserMessage(error) ?? (error is NotSupportedException ? "请更新轻量化BGI执行器后再试。"
                    : "任务中断，请检查角色绑定、执行器与会话进度。"));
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
