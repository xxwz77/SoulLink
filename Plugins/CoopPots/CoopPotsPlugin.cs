using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopPots;

public sealed class CoopPotsPlugin : IDesktopSidebarModule, IDesktopDataSource, IDesktopModuleUpdateGuard
{
    public string Id => "coop-pots";
    private readonly object gate = new();
    private bool paused = true;
    private CancellationTokenSource? running;
    private Task? pending;
    private static string Folder => ExecutorFiles.Folder(AppIdentity.DataDir, "联机罐子", "路线文件");
    public void Start()
    {
        ExecutorFiles.SeedRoutes(GetType().Assembly, Folder);
        lock (gate) paused = false;
    }
    public bool TrySuspendForUpdate()
    {
        lock (gate)
        {
            if (running != null) return false;
            return paused = true;
        }
    }
    public void ResumeAfterFailedUpdate() { lock (gate) paused = false; }
    public async Task StopAsync()
    {
        Task? task;
        lock (gate) { paused = true; running?.Cancel(); task = pending; }
        if (task != null) await task;
    }
    public byte[] Snapshot(string operation, string accountId)
    {
        lock (gate)
        {
            if (paused) throw new OperationCanceledException();
            if (operation != "pot-routes-v1") throw new NotSupportedException();
            return ExecutorFiles.RouteSnapshot(GetType().Assembly, Folder);
        }
    }

    public FrameworkElement CreateLobbyView()
    {
        var profile = ModuleMessaging.ProfileKey;
        var accounts = AccountScope.Accounts().ToArray();
        var panel = new StackPanel { Margin = new Thickness(24), MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left };
        var form = new StackPanel();
        var target = new ComboBox { ItemsSource = accounts, DisplayMemberPath = "UserName", SelectedValuePath = "Id", MinWidth = 200 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,0) };
        var actions = new WrapPanel();
        static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,6) };
        TextBox Field(string title, int max)
        {
            form.Children.Add(Label(title));
            var box = new TextBox { MaxLength = max };
            System.Windows.Automation.AutomationProperties.SetName(box, title);
            form.Children.Add(box);
            return box;
        }
        panel.Children.Add(new TextBlock { Text = "联机罐子", FontSize = 22, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Label("选择本机会话并保存角色配置。单人调试只运行当前会话，四人联机以当前会话为房主，按房主选择的路线顺序执行。"));
        panel.Children.Add(form);
        form.Children.Add(Label("当前会话"));
        form.Children.Add(target);
        var uid = Field("游戏 UID", 10);
        var avatar = Field("出战角色（可留空）", 32);
        var team = Field("队伍名（可留空）", 32);
        form.Children.Add(Label("执行路线"));
        var choices = new WrapPanel();
        form.Children.Add(choices);
        CheckBox Choice(string name, Panel parent)
        {
            var box = new CheckBox { Content = name, Margin = new Thickness(0,4,16,8) };
            parent.Children.Add(box);
            return box;
        }
        var routes = PotRoutes.Hashes.Keys.ToDictionary(id => id, id => Choice(id, choices));
        form.Children.Add(Label("联机队员（选择另外三个已保存的会话）"));
        var group = new WrapPanel();
        form.Children.Add(group);
        var party = accounts.ToDictionary(a => a.Id, a => Choice(a.UserName, group));
        Button ActionButton(string text, Panel parent)
        {
            var button = new Button { Content = text, Margin = new Thickness(0,10,10,0), HorizontalAlignment = HorizontalAlignment.Left };
            parent.Children.Add(button);
            return button;
        }
        form.Children.Add(actions);
        var save = ActionButton("保存配置", actions);
        var solo = ActionButton("单人调试", actions);
        var start = ActionButton("开始四人联机", actions);
        var stop = ActionButton("停止", panel);
        stop.IsEnabled = false;
        panel.Children.Add(status);
        panel.Children.Add(Label("路线文件夹\n" + Folder));

        target.SelectionChanged += (_,_) =>
        {
            if (target.SelectedValue is not string id) return;
            try
            {
                var config = GameSettings.Read(profile)[id];
                uid.Text = config.SoloUid;
                avatar.Text = config.Avatar;
                team.Text = config.TeamName;
                foreach (var (name,box) in routes) box.IsChecked = config.Routes?.Contains(name) ?? true;
                foreach (var (key,box) in party) { box.IsChecked = false; box.IsEnabled = key != id; }
                actions.IsEnabled = true;
                status.Text = "";
            }
            catch (Exception ex) { actions.IsEnabled = false; status.Text = ex.Message; }
        };
        string Save()
        {
            if (target.SelectedValue is not string id) throw new InvalidDataException("请选择会话。");
            var plan = routes.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
            var test = new Job("", 0, "", uid.Text.Trim(), "", [], avatar.Text.Trim(), plan, null, Solo:true, TeamName:team.Text.Trim());
            if (!PotRoutes.ValidJob(test)) throw new InvalidDataException("请核对 UID、角色、队伍和路线。");
            GameSettings.Update(profile, values => values[id] = values[id] with
                { SoloUid = test.Self, TeamName = test.TeamName, Avatar = test.Avatar, Routes = plan });
            return id;
        }
        async Task RunAsync(bool single, CancellationTokenSource cancel)
        {
            try
            {
                var id = Save();
                string[] keys = single ? [id] : [id, .. party.Where(p => p.Value.IsChecked == true).Select(p => p.Key)];
                if (!single && keys.Length != 4) throw new InvalidDataException("请选择三名队员。");
                var data = GameSettings.Read(profile);
                string[] members = single ? [] : keys.Select(k => data[k].SoloUid).ToArray();
                var jobs = keys.ToDictionary(k => k, k => new Job("",0,"",data[k].SoloUid, single ? "" : data[id].SoloUid,
                    members, data[k].Avatar, data[id].Routes!, null, Solo:single, TeamName:data[k].TeamName));
                if (!PotRoutes.ValidGroup(jobs)) throw new InvalidDataException("请分别核对队员配置，UID 不能重复。");
                form.IsEnabled = false;
                stop.IsEnabled = true;
                status.Text = "正在启动…";
                bool Current() => !cancel.IsCancellationRequested && profile == ModuleMessaging.ProfileKey &&
                    keys.All(key => AccountScope.Accounts().Any(a => a.Id == key));
                void Progress(string text) => status.Dispatcher.InvokeAsync(() =>
                {
                    if (running == cancel && Current()) status.Text = text;
                });
                await ModuleMessaging.RunModuleTaskAsync("game-automation", id, "local-pots-v1",
                    JsonSerializer.Serialize(jobs), Progress, Current, cancel.Token);
                status.Text = "运行完成。";
            }
            catch (OperationCanceledException) { status.Text = "已停止。"; }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                form.IsEnabled = true;
                stop.IsEnabled = false;
                lock (gate) { running = null; cancel.Dispose(); }
            }
        }
        void Begin(bool single)
        {
            lock (gate)
            {
                if (paused || running != null) return;
                running = new();
                pending = RunAsync(single, running);
            }
        }
        save.Click += (_,_) => { try { Save(); status.Text = "已保存。"; } catch (Exception ex) { status.Text = ex.Message; } };
        solo.Click += (_,_) => Begin(true);
        start.Click += (_,_) => Begin(false);
        stop.Click += (_,_) => { lock (gate) running?.Cancel(); };
        target.SelectedIndex = 0;
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
}
