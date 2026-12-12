using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

internal static class OfficialDataViewCheck
{
    private const string First = "official-ui-fixture-one";
    private const string Second = "official-ui-fixture-two";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is < 2 or > 3)
        {
            Console.Error.WriteLine("Pass the Miyoushe and HoYoLab module DLL paths, then optionally a PNG path under TEMP.");
            return 1;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try { await RunAsync(args); result = 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { app.Shutdown(result); }
        });
        return app.Run();
    }

    private static async Task RunAsync(string[] args)
    {
        // Already installed modules bind the exact signature even for optional parameters.
        const BindingFlags host = BindingFlags.Static | BindingFlags.NonPublic;
        Require(typeof(MiyousheService).GetMethod("LoginStatusAsync", host,
            [typeof(string), typeof(CancellationToken), typeof(string)]) != null &&
            typeof(MiyousheService).GetMethod("RunForAccountAsync", host,
            [typeof(string), typeof(bool), typeof(bool), typeof(CancellationToken), typeof(bool), typeof(string), typeof(string)]) != null,
            "兼容旧版官方模块依赖的宿主签名");
        string root = Directory.CreateTempSubdirectory("soullink-official-ui-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root, "config.json"));
        Require(AppIdentity.DataDir == root && Path.GetDirectoryName(ConfigStore.ConfigPath) == root, "隔离数据及配置");
        App.Config.Accounts =
        [
            new Account { Id = "fixture-one", UserName = First, DisplayName = "测试账号一" },
            new Account { Id = "fixture-two", UserName = Second, DisplayName = "测试账号二" }
        ];
        App.Config.Settings.OnlyAutomationAccounts = false;
        App.Config.Settings.MiyousheSignEnabled = true;
        App.Config.Settings.MiyousheSignTime = "07:15";
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml")
        });
        ThemeManager.Apply();
        KeyboardFocusPresentation.Install();

        using var activity = new CancellationTokenSource();
        var store = new MiyousheStore(() => Path.Combine(root, "official.db"));
        MiyousheStore.Shared = store;
        var taskClient = new OfflineTaskClient();
        int unexpectedRequests = 0;
        MiyousheService.RegionClientFactoryForTest = (_, _) =>
        {
            Interlocked.Increment(ref unexpectedRequests);
            throw new InvalidOperationException("This UI check is offline.");
        };
        MiyousheBatchService.ClientFactoryForTest = (_, _) => taskClient;
        MiyousheBatchService.PacingForTest = _ => Task.CompletedTask;
        var dialogs = new DialogReplies();
        var cn = CreateView(args[0], "cn", activity.Token, dialogs.Show);
        var os = CreateView(args[1], "os", activity.Token, dialogs.Show);
        var window = new Window
        {
            Width = 440, Height = 540, Content = cn, Background = (Brush)Application.Current.FindResource("WindowBackground"),
            Left = SystemParameters.VirtualScreenLeft - 2000, Top = SystemParameters.VirtualScreenTop,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false
        };
        bool activated = false;
        window.Activated += (_, _) => activated = true;
        try
        {
            await SaveCredentialAsync(First, "cn");
            await SaveCredentialAsync(Second, "cn");
            await SaveCredentialAsync(First, "os");
            await store.SetCredentialStateAsync(Second, "needs_login", "用例凭据已失效",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30000, region: "cn");
            window.Show();
            Activate(cn, true);
            await CheckDomesticAsync(cn, taskClient, dialogs);
            await CheckLifecycleAsync(cn, dialogs);
            CheckLayout(cn);
            if (args.Length == 3) await CaptureAsync(window, cn, args[2]);

            Activate(cn, false);
            window.Content = os;
            Activate(os, true);
            await UntilAsync(() => Field<Button>(os, "_sign").IsEnabled, "HoYoLAB 设置加载");
            Require(Visuals<CheckBox>(os).Any(x => (string)x.Content == "自动签到总开关") &&
                Field<Panel>(os, "_gameProjects").Children.Count != 0, "HoYoLAB 有自动签到与游戏项目");
            Require(!Visuals<TextBlock>(os).Any(x => x.IsVisible && x.Text.Contains("酒馆")) &&
                !Visuals<ComboBox>(os).Any(x => x.IsVisible && AutomationProperties.GetName(x) == "酒馆讨论区") &&
                !Visuals<CheckBox>(os).Any(x => x.IsVisible && ((string)x.Content).Contains("酒馆")) &&
                !Visuals<Button>(os).Any(x => x.IsVisible && ((string?)x.Content)?.Contains("酒馆") == true), "HoYoLAB 无国服酒馆任务及授权入口");
            CheckLayout(os);
            var osHistory = Field<Expander>(os, "_signHistory");
            osHistory.IsExpanded = true;
            await UntilAsync(() => Field<TextBlock>(os, "_signHistoryStatus").Text == "暂无签到执行记录。", "HoYoLAB 记录区服隔离");
            Require(unexpectedRequests == 0, $"业务网络接口未被调用（实际次数 {unexpectedRequests}）");
            Require(!activated && !window.IsActive, "离屏窗口全程未激活");
            Console.WriteLine("PASS: dual-region WPF module layout, focusable controls, saved settings, confirmation, records, and asynchronous activation");
        }
        finally
        {
            Activate(cn, false);
            Activate(os, false);
            window.Close();
            activity.Cancel();
            MiyousheService.RegionClientFactoryForTest = null;
            MiyousheBatchService.ClientFactoryForTest = null;
            MiyousheBatchService.PacingForTest = null;
            ConfigStore.Flush();
            store.CloseForTest();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckDomesticAsync(UserControl view, OfflineTaskClient taskClient, DialogReplies dialogs)
    {
        var time = Field<TextBox>(view, "_signTime");
        var accounts = Field<ComboBox>(view, "_accounts");
        var sign = Field<Button>(view, "_sign");
        var save = Field<Button>(view, "_saveSignSettings");
        var forum = Field<ComboBox>(view, "_signForum");
        var global = Field<CheckBox>(view, "_signGlobal");
        var participation = Field<CheckBox>(view, "_signParticipation");
        var editor = Field<Panel>(view, "_signEditor");
        var projects = Field<Dictionary<string, CheckBox>>(view, "_projectInputs");
        var receipt = Field<TextBlock>(view, "_receipt");
        var history = Field<Panel>(view, "_signHistoryRows");
        await UntilAsync(() => sign.IsEnabled, "米游社设置和登录加载");
        Require(time.Text == "07:15" && global.IsChecked == true && participation.IsChecked == true &&
            projects.Any(p => p.Key == "hk4e_cn@cn" && p.Value.IsChecked == true), "默认自动签到设置");
        Require(Field<Panel>(view, "_communityProjects").Children.Cast<CheckBox>().Select(x => (string)x.Content).SequenceEqual(
            ["酒馆 · 讨论区签到", "酒馆 · 浏览帖子", "酒馆 · 点赞", "酒馆 · 分享帖子"]), "4 项国服酒馆任务有明确顺序");
        Require(forum.Items.Count == MiyousheCatalog.Forums.Count && forum.Items.Count > 1, "讨论区选择完整");
        var inputs = projects.Values.Cast<Control>().Concat([accounts, sign, save, forum, time, global, participation]).ToArray();
        foreach (var control in inputs)
        {
            Require(control.IsEnabled && control.Focusable && control.IsTabStop && control.IsVisible, "交互控件能参加键盘导航");
            control.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, null, control)
                { RoutedEvent = Keyboard.PreviewGotKeyboardFocusEvent });
            Require(ReferenceEquals(control.FocusVisualStyle, Application.Current.FindResource(SystemParameters.FocusVisualStyleKey)),
                $"交互控件使用宿主焦点样式：{control}");
        }
        CheckTabOrder(view, inputs, "GetNextTab");
        CheckTabOrder(view, inputs, "GetPrevTab");

        string alternativeForum = MiyousheCatalog.Forums.Keys.First(id => id != (string)forum.SelectedValue);
        forum.SelectedValue = alternativeForum;
        time.Text = "08:05";
        global.IsChecked = participation.IsChecked = false;
        foreach (var (id, control) in projects) control.IsChecked = id == "like@cn";
        Press(sign);
        Require(receipt.Text.Contains("未保存") && taskClient.Likes == 0, "手动签到阻止未保存设置");
        Press(save);
        await UntilAsync(() => Field<TextBlock>(view, "_signSettingsStatus").Text == "已保存签到设置。" && sign.IsEnabled, "等待保存确认");
        var saved = MiyousheSignPreferences.Read(App.Config.Settings, First, "cn");
        Require(saved.Time == "08:05" && !saved.GlobalEnabled && !saved.AccountEnabled && saved.ForumId == alternativeForum &&
            saved.EnabledIds.SequenceEqual(["like@cn"]) && File.Exists(ConfigStore.ConfigPath), "设置按实际表单保存到隔离配置");

        time.Text = "28:00";
        Press(save);
        await UntilAsync(() => Field<TextBlock>(view, "_signSettingsStatus").Text.Contains("00:00") && sign.IsEnabled, "显示无效时间且控件恢复");
        Require(time.Text == "28:00" && App.Config.Settings.MiyousheSignTime == "08:05", "保存失败保留编辑并保留已持久化时间");
        time.Text = "08:05";

        await SaveCredentialAsync(First, "cn");
        Press(sign);
        await UntilAsync(() => receipt.Text.Contains("登录已变化") && sign.IsEnabled &&
            Field<MiyousheSignPreferences.Options>(view, "_signOptions").LoginRevision != "", "登录更新后拒绝旧确认");
        Require(taskClient.Likes == 0, "登录变化时未执行旧操作");

        await dialogs.InteractAsync(() => Press(sign), dialog =>
        {
            string hint = ((TextBlock)dialog.FindName("MessageText")).Text;
            Require(hint.Contains(MiyousheCatalog.Forums[alternativeForum].Name) && hint.Contains("实际点赞") && hint.Contains("不会自动发帖或发消息"),
                "确认弹窗显示真实点赞、所选讨论区和动作范围");
            Require(dialog.Title.Contains(First) && !editor.IsEnabled && taskClient.Likes == 0, "明确确认当前账号且尚未执行");
            return false;
        });
        Require(taskClient.Likes == 0 && sign.IsEnabled, "取消不会执行点赞");
        await dialogs.InteractAsync(() => Press(sign), _ => true);
        await UntilAsync(() => receipt.Text.Contains("成功 1 项") && Visuals<TextBlock>(history).Any(x => x.Text == "酒馆 · 点赞 · 成功"), "成功和跳过状态从数据库显示");
        Require(taskClient.Likes == 1 && taskClient.Forum == alternativeForum && taskClient.Account == First &&
            Visuals<TextBlock>(history).Any(x => x.Text.Contains("已跳过")), "实测批次只将已确认的分项及论坛交给模拟客户端");

        await UntilAsync(() => accounts.IsEnabled, "准备切换账号");
        time.Text = "10:20";
        await dialogs.InteractAsync(() => accounts.SelectedIndex = 1, dialog =>
        {
            Require(dialog.Title == "尚未保存签到设置", "切换账号显示未保存提示");
            return false;
        });
        Require(accounts.SelectedIndex == 0 && time.Text == "10:20", "取消切换保留当前账号及其草稿");
        await dialogs.InteractAsync(() => accounts.SelectedIndex = 1, _ => true);
        await UntilAsync(() => accounts.IsEnabled && Field<TextBlock>(view, "_login").Text.Contains("登录已失效") &&
            Field<TextBlock>(view, "_signHistoryStatus").Text == "暂无签到执行记录。" && editor.IsEnabled,
            "账号切换后加载过期登录和独立历史");
        Require(!sign.IsEnabled && !Field<Button>(view, "_communityLogin").IsEnabled && time.Text == "08:05" &&
            projects["like@cn"].IsChecked == false && history.Children.Count == 0, "过期账号禁用执行，前一账号设置和记录不会残留");
        accounts.SelectedIndex = 0;
        await UntilAsync(() => sign.IsEnabled && history.Children.Count != 0, "切回原账号恢复已保存设置和历史");
    }

    private static async Task CheckLifecycleAsync(UserControl view, DialogReplies dialogs)
    {
        var time = Field<TextBox>(view, "_signTime");
        var accounts = Field<ComboBox>(view, "_accounts");
        var receipt = Field<TextBlock>(view, "_receipt");
        var sign = Field<Button>(view, "_sign");
        time.Text = "10:30";
        await dialogs.InteractAsync(() => accounts.SelectedIndex = 1, _ =>
        {
            Activate(view, false);
            Activate(view, true);
            return false;
        });
        await UntilAsync(() => sign.IsEnabled, "切页后恢复账号选择及签到入口");
        Require(accounts.SelectedIndex == 0 && time.Text == "10:30", "切页关闭未保存弹窗并恢复原账号及草稿");
        time.Text = "08:05";

        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, CancellationToken, Task> action = async (_, _) =>
        {
            await released.Task;
            throw new InvalidOperationException("obsolete operation");
        };
        var old = (Task)view.GetType().GetMethod("RunAsync", Instance)!.Invoke(view, [action])!;
        Activate(view, false);
        Require(!accounts.IsEnabled && !sign.IsEnabled, "暂停页面禁用操作");
        Activate(view, true);
        await UntilAsync(() => !Field<bool>(view, "_refreshing"), "旧操作未完成时，新页面已读取");
        released.SetResult();
        await old;
        Require(accounts.IsEnabled && sign.IsEnabled && receipt.Text == "", "过期操作完成后恢复账号及按钮，并且不写回旧回执");

        var preferencesGate = (SemaphoreSlim)typeof(MiyousheSignPreferences).GetField("SettingsGate", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        await preferencesGate.WaitAsync();
        try
        {
            Activate(view, false);
            Activate(view, true);
            await UntilAsync(() => accounts.IsEnabled, "设置读取等待时可切换账号");
            accounts.SelectedIndex = 1;
            Require(Field<Panel>(view, "_signEditor").Visibility == Visibility.Collapsed && !sign.IsEnabled,
                "新账号等待设置时隐藏上一账号字段并禁用手动签到");
        }
        finally { preferencesGate.Release(); }
        await UntilAsync(() => Field<Panel>(view, "_signEditor").IsEnabled &&
            Field<Dictionary<string, CheckBox>>(view, "_projectInputs").GetValueOrDefault("like@cn")?.IsChecked == false &&
            Field<TextBlock>(view, "_login").Text.Contains("登录已失效"), "旧读请求取消，加载正确账号的设置与状态");
        Require(accounts.SelectedIndex == 1 && !sign.IsEnabled, "过期请求不能恢复第一个账号的可执行状态");
        accounts.SelectedIndex = 0;
        await UntilAsync(() => sign.IsEnabled, "恢复第一个账号供布局验证");
    }

    private static void CheckLayout(UserControl view)
    {
        view.UpdateLayout();
        var scroll = (ScrollViewer)view.Content;
        Require(scroll.ViewportWidth > 300 && scroll.ScrollableWidth == 0 && scroll.ScrollableHeight > 0, "紧凑模块垂直滚动且无横向溢出");
        foreach (var control in Visuals<Control>(scroll).Where(x => x.IsTabStop && x.IsVisible && x.IsEnabled &&
            (x is Button or CheckBox or ComboBox or TextBox)))
        {
            Rect bounds = control.TransformToAncestor(scroll).TransformBounds(new Rect(control.RenderSize));
            Require(bounds.Left >= 0 && bounds.Right <= scroll.ViewportWidth + 1 && bounds.Width > 0,
                $"窄窗口控件可见且没有水平裁剪：{control}");
        }
    }

    private static void CheckTabOrder(UserControl view, IReadOnlyList<Control> inputs, string method)
    {
        var navigation = typeof(KeyboardNavigation).GetProperty("Current", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var property = navigation.GetType().GetField("_navigationProperty", Instance)!;
        var next = navigation.GetType().GetMethod(method, Instance)!;
        var visited = new HashSet<DependencyObject>();
        var prior = property.GetValue(navigation);
        property.SetValue(navigation, KeyboardNavigation.TabNavigationProperty);
        try
        {
            DependencyObject? cursor = null;
            while (next.Invoke(navigation, [cursor, view, false]) is DependencyObject target && visited.Add(target)) cursor = target;
        }
        finally { property.SetValue(navigation, prior); }
        Require(inputs.All(visited.Contains), $"按 {method} 遍历可经过每个签到控件");
    }

    private static async Task CaptureAsync(Window window, UserControl view, string path)
    {
        string fullPath = Path.GetFullPath(path);
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Require(fullPath.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetExtension(fullPath) == ".png",
            "截图只写入 TEMP 下的 PNG");
        window.Height = 980;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ((ScrollViewer)view.Content).ScrollToTop();
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(fullPath);
        encoder.Save(output);
        window.Height = 540;
    }

    private static async Task SaveCredentialAsync(string account, string region) => await MiyousheCredentialStore.SaveAsync(account, region,
        new MiyousheCredential { AccountId = "100000001", CookieToken = "offline", SToken = "v2_offline", Mid = "test-mid", DeviceId = Guid.NewGuid().ToString("N") });

    private static UserControl CreateView(string file, string region, CancellationToken activity, Func<AppDialog, bool> confirm) =>
        (UserControl)Activator.CreateInstance(Assembly.LoadFrom(Path.GetFullPath(file)).GetType("SoulLink.Plugins.OfficialData.OfficialDataView", true)!,
            Instance, null, [region, activity, confirm], null)!;

    private static void Activate(UserControl view, bool active) => view.GetType().GetMethod("SetActive", Instance)!.Invoke(view, [active]);
    private static T Field<T>(UserControl view, string name) => (T)view.GetType().GetField(name, Instance)!.GetValue(view)!;

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T typed) yield return typed;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Press(Button button)
    {
        Require(button.IsEnabled, $"按钮已启用：{button.Content}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static async Task UntilAsync(Func<bool> condition, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition() && !timeout.IsCancellationRequested) await Task.Delay(15);
        Require(condition(), description);
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private sealed class DialogReplies
    {
        private Func<AppDialog, bool>? _reply;

        internal async Task InteractAsync(Action trigger, Func<AppDialog, bool> reply)
        {
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _reply = dialog =>
            {
                try
                {
                    Require(!dialog.IsActive && !dialog.IsVisible &&
                        ((Button)dialog.FindName("CancelButton")).IsCancel && ((Button)dialog.FindName("OkButton")).IsDefault,
                        "真实确认弹窗提供取消和确认按钮，离屏测试不开启原生模态窗口");
                    bool confirmed = reply(dialog);
                    answered.SetResult();
                    return confirmed;
                }
                catch (Exception ex) { answered.SetException(ex); return false; }
            };
            try
            {
                trigger();
                await answered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { _reply = null; }
        }

        internal bool Show(AppDialog dialog)
        {
            try { return _reply?.Invoke(dialog) ?? false; }
            finally { dialog.Close(); }
        }
    }

    private sealed class OfflineTaskClient : IMiyousheTaskClient
    {
        public int Likes;
        public string? Forum;
        public string? Account;

        public Task<MiyousheTaskExecution> GameAsync(string batch, string account, MiyousheCredential credential,
            MiyousheGameProfile game, string day, CancellationToken ct) => throw new InvalidOperationException("No game is selected.");

        public Task<MiyousheTaskExecution> CommunityAsync(string batch, string account, MiyousheCredential credential,
            MiyousheCommunityProfile task, IReadOnlyList<string> forums, int maxRetries, int baseBackoff, Func<int, Task> delay, CancellationToken ct)
        {
            Require(task.Id == "like", "仅已确认的点赞进入模拟客户端");
            Interlocked.Increment(ref Likes);
            Forum = forums.Single();
            Account = account;
            return Task.FromResult(new MiyousheTaskExecution(batch, account, "cn", "like@cn", "", "success", 0,
                "本地模拟点赞成功", 1, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
    }
}
