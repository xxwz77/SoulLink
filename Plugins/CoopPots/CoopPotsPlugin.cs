using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopPots;

public sealed partial class CoopPotsPlugin : IDesktopSidebarModule, IDesktopDataSource, IDesktopModuleUpdateGuard
{
    public string Id => "coop-pots";
    private readonly object gate = new();
    private bool paused = true;
    private CancellationTokenSource? running;
    private Task? pending;
    private static string Folder => ExecutorFiles.Folder(AppIdentity.DataDir, "联机罐子", "路线文件");
    private static string SlFolder => ExecutorFiles.Folder(AppIdentity.DataDir, "联机罐子", "SL路线文件");
    public void Start()
    {
        Seed(Folder, SlFolder);
        lock (gate) paused = false;
    }
    internal static void Seed(string legacy, string current)
    {
        var assembly = typeof(CoopPotsPlugin).Assembly;
        foreach (var key in assembly.GetManifestResourceNames().Where(k => k.StartsWith("Route/", StringComparison.Ordinal)))
        {
            var name = key[6..];
            var id = name[..2];
            byte[] Asset(string resource, string hash)
            {
                using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException();
                var data = new byte[checked((int)stream.Length)];
                stream.ReadExactly(data);
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) != hash)
                    throw new InvalidDataException("联机路线资源与发布版本不符。");
                return data;
            }
            var next = Asset(key, PotRoutes.Hashes[id]);
            var original = PotRoutes.LegacyHashes.TryGetValue(id, out var hash)
                ? Asset("Legacy/" + id + ".json", hash) : next;
            // Leave v1 usable after rollback. Carry user edits forward once,
            // without overwriting either editable copy on later activations.
            var previous = ExecutorFiles.Read(ExecutorFiles.Route(legacy, name, original));
            ExecutorFiles.Route(current, name, previous.AsSpan().SequenceEqual(original) ? next : previous);
        }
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
            return ExecutorFiles.RouteSnapshot(GetType().Assembly, operation switch
            {
                "pot-routes-v1" => Folder,
                PotRoutes.SnapshotV2 => SlFolder,
                _ => throw new NotSupportedException()
            });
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
        panel.Children.Add(Label("单人调试只运行当前会话。四人联机以当前会话为房主，按房主选择的路线执行。至少一人须填写枫原万叶。组队前按各自配置切换队伍和出战角色，留空的项目跳过。"));
        panel.Children.Add(form);
        form.Children.Add(Label("当前会话"));
        form.Children.Add(target);
        var uid = Field("四人联机 UID（单人调试无需填写）", 10);
        var template = new PotImageEditor(editUid: false);
        form.Children.Add(template);
        void BindTemplate()
        {
            if (target.SelectedValue is string account)
                template.Bind(profile, account, uid.Text.Trim(), key => SharedNickname(account, key));
        }
        uid.TextChanged += (_, _) => BindTemplate();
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
        panel.Children.Add(Label("SL 路线文件夹\n" + SlFolder + "\n旧版执行器路线文件夹\n" + Folder));

        target.SelectionChanged += (_,_) =>
        {
            if (target.SelectedValue is not string id) return;
            try
            {
                var config = GameSettings.Read(profile)[id];
                uid.Text = config.SoloUid;
                BindTemplate();
                avatar.Text = config.Avatar;
                team.Text = config.TeamName;
                foreach (var (name,box) in routes) box.IsChecked = config.Routes?.Contains(name) ?? true;
                foreach (var (key,box) in party) { box.IsChecked = false; box.IsEnabled = key != id; }
                actions.IsEnabled = true;
                status.Text = "";
            }
            catch (Exception ex) { actions.IsEnabled = false; status.Text = ex.Message; }
        };
        string Save(bool single = false)
        {
            if (target.SelectedValue is not string id) throw new InvalidDataException("请选择会话。");
            var plan = routes.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
            var test = new Job("", 0, "", "", "", [], avatar.Text.Trim(), plan, null, Solo:true, TeamName:team.Text.Trim());
            if (!PotRoutes.ValidJob(test)) throw new InvalidDataException("请核对角色、队伍和路线。");
            GameSettings.Update(profile, values => values[id] = values[id] with
                { SoloUid = single ? values[id].SoloUid : uid.Text.Trim(), TeamName = test.TeamName, Avatar = test.Avatar, Routes = plan });
            return id;
        }
        async Task RunAsync(bool single, CancellationTokenSource cancel)
        {
            try
            {
                var id = Save(single);
                string[] keys = single ? [id] : [id, .. party.Where(p => p.Value.IsChecked == true).Select(p => p.Key)];
                if (!single && keys.Length != 4) throw new InvalidDataException("请选择三名队员。");
                var data = GameSettings.Read(profile);
                string[] members = single ? [] : keys.Select(k => data[k].SoloUid).ToArray();
                var jobs = keys.ToDictionary(k => k, k => new Job("",0,"",single ? "" : data[k].SoloUid, single ? "" : data[id].SoloUid,
                    members, data[k].Avatar, data[id].Routes!, null, Solo:single, TeamName:data[k].TeamName));
                if (!single && !PotRoutes.HasKazuha(jobs.Values))
                    throw new InvalidDataException("四人联机需要至少一名枫原万叶。请在对应会话的出战角色中填写「万叶」或「枫原万叶」并保存。");
                if (!PotRoutes.ValidGroup(jobs)) throw new InvalidDataException(single ? "请核对当前会话的角色、队伍和路线。" : "请核对四名队员的配置，联机 UID 必须有效且不能重复。");
                if (!single)
                {
                    var byUid = keys.ToDictionary(k => data[k].SoloUid);
                    var images = new PotRoleImages(profile, key => SharedNickname(byUid[key], key));
                    foreach (var key in keys) jobs[key] = images.Attach(jobs[key]);
                }
                form.IsEnabled = false;
                stop.IsEnabled = true;
                status.Text = "正在启动…";
                bool Current() => !cancel.IsCancellationRequested && profile == ModuleMessaging.ProfileKey &&
                    keys.All(key => AccountScope.Accounts().Any(a => a.Id == key));
                void Progress(string text) => status.Dispatcher.InvokeAsync(() =>
                {
                    if (running == cancel && Current()) status.Text = text;
                });
                bool hasTemplates = jobs.Values.Any(job => job.PotRoleImages != null);
                try
                {
                    await ModuleMessaging.RunModuleTaskAsync("game-automation", id, hasTemplates ? "local-pots-images-v1" : "local-pots-v1",
                        JsonSerializer.Serialize(jobs), Progress, Current, cancel.Token);
                }
                catch (NotSupportedException) when (hasTemplates)
                {
                    throw new NotSupportedException(PotRoleImages.UpdateRequired);
                }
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
    private static byte[]? SharedNickname(string account, string uid)
    {
        try
        {
            var png = ModuleMessaging.ModuleData("coop-dogfood", PotRoleImages.SharedOperation + uid, account);
            return png.Length == 0 ? null : CoopRoleImage.NormalizePng(png) ?? throw new InvalidDataException("联机狗粮昵称截图无效。");
        }
        catch (NotSupportedException) { return null; } // Optional module absent or predates nickname export.
    }

    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
}
