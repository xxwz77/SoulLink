using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Services;
using SoulLink.Views;

internal static class CollectCdCheck
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object Field(object obj, string name) => obj.GetType().GetProperty(name).GetValue(obj);
    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
        Console.WriteLine("OK " + what);
    }

    [STAThread]
    static void Main(string[] args)
    {
        string temp = Directory.CreateTempSubdirectory("CollectCdCheck-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", temp);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(temp, "config.json"));
        RunRecordStore.DiagnosticSink = (text, ex) => Console.WriteLine(text + ex);
        try
        {
            Verify(temp, args);
        }
        finally
        {
            ((Task)typeof(RunRecordStore).GetMethod("ShutdownAsync", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, null)).GetAwaiter().GetResult();
            Directory.Delete(temp, true);
        }
    }

    static void Verify(string temp, string[] args)
    {
        string script = Path.Combine(temp, "User", "JsScript", "采集cd管理"), profile = "测试";
        string records = Directory.CreateDirectory(Path.Combine(script, "record", profile)).FullName;
        string parent = Directory.CreateDirectory(Path.Combine(script, "pathing", "蒙德", "远郊")).FullName;
        foreach (var file in new[] { "薄荷", "风车菊", "小灯草", "route-index" })
            File.WriteAllText(Path.Combine(parent, file + ".json"), "{}");
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(Path.Combine(records, "record.json"), $$$"""
            [{"fileName":"风车菊.json","cdTime":"{{{now.AddHours(12):O}}}","history":[{"durationSec":9,"items":{"薄荷":2}},{"durationSec":40,"items":{"风车菊":5}}]},
             {"fileName":"小灯草.json","cdTime":"{{{now.AddHours(3):O}}}"},
             {"fileName":"过期路径.json","cdTime":"{{{now.AddDays(-1):O}}}"}]
            """);
        File.WriteAllText(Path.Combine(records, "拾取记录.json"), """
            [{"date":"2026-12-01","items":{"薄荷":9,"风车菊":8}},{"date":"2026-12-02","items":{"薄荷":3,"风车菊":4,"甜甜花":2}}]
            """);
        long start = now.AddHours(-1).ToUnixTimeMilliseconds();
        foreach (string account in new[] { "A", "B" })
        {
            RunRecordStore.AddRun(new RunRecord { RunId = account, Account = account, GroupName = "采集", StartAtMs = start,
                State = "Finished", EndAtMs = start + 600000 });
            for (int i = 0; i < 2; i++)
            {
                long at = start + 1000 + i * 100000 + (account == "B" ? 200000 : 0);
                RunRecordStore.AddRoute(new RouteRecord { RunId = account, RouteId = account + i,
                    Kind = i == 0 ? "route" : "script", Name = i == 0 ? "风车菊.json" : "风车菊",
                    StartAtMs = at, EndAtMs = at + 42000, DurMs = 42000, State = "Finished", PickDetail = """{"风车菊":7}""" });
                RunRecordStore.AddError(new ErrorRecord { RunId = account, RouteId = account + i,
                    TsMs = at + 100, Message = "测试报错 " + account + i });
            }
        }
        Check(RunRecordStore.WaitForWritesDrain(TimeSpan.FromSeconds(8)), "数据库完成写入");
        if (args.Length > 0)
        {
            script = args[0];
            var recordRoot = Path.Combine(script, "record");
            profile = Directory.Exists(recordRoot) ? Path.GetFileName(Directory.GetDirectories(recordRoot).FirstOrDefault()) ?? "" : "";
        }
        var center = typeof(BgiDataCenter);
        object Account(string id, string directory = null) =>
            Activator.CreateInstance(center.GetNestedType("CollectionAccount", BindingFlags.NonPublic), id, id, "本机", directory);
        Array Sources(object account) => (Array)center.GetMethod("CollectionSources", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, [account, CancellationToken.None]);
        var accountInfo = Account("A");
        var source = Activator.CreateInstance(center.GetNestedType("CollectionSource", BindingFlags.NonPublic), accountInfo, script, profile, "采集");
        if (args.Length == 0)
        {
            var exe = Path.Combine(temp, "BetterGI.exe");
            File.WriteAllText(exe, "");
            BgiDataCenter.SetPath("A", exe, save: false);
            var found = Sources(accountInfo);
            Check(found.Length == 1 && (string)Field(found.GetValue(0), "Profile") == profile, "按会话查找采集存档");
        }
        object Read(object selected = null) => center.GetMethod("ReadCollection", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, [selected ?? source, CancellationToken.None]);
        object data = Read();
        var routes = (Array)Field(data, "Routes");
        Console.WriteLine($"routes={routes.Length}");
        if (args.Length == 0)
        {
            Check(routes.Length == 3, "排除路线索引与已删除路线");
            var route = routes.Cast<object>().Single(x => (string)Field(x, "Name") == "风车菊");
            Check((long)Field(route, "DurationMs") == 40000 && (int)Field(route, "DurationSec") == 40, "仅采用 JS 耗时，忽略同名路线运行历史");
            Check((long)Field(((Array)Field(route, "ScriptPicks")).GetValue(0), "Count") == 5, "拾取仅来自 JS 存档");
            var manual = Path.Combine(temp, "手动选择");
            var folderName = Directory.CreateDirectory(Path.Combine(manual, "pathing", "真实目录")).FullName;
            File.WriteAllText(Path.Combine(folderName, "风车菊.json"), "{}");
            var custom = Account("A", manual);
            var only = Read(Sources(custom).GetValue(0));
            var single = ((Array)Field(only, "Routes")).Cast<object>().Single();
            Check((bool)Field(single, "Unknown") && Field(single, "DurationMs") == null &&
                (string)Field(single, "Folder") == "真实目录" && (string)Field(only, "Notice") == "仅路线，暂无采集存档",
                "纯路线目录不混入同名历史记录和其他存档");
            Check(Sources(Account("B", Path.Combine(temp, "未安装"))).Length == 0, "手动目录失效不串用其他来源");
            using var signal = new ManualResetEventSlim();
            using var watcher = (IDisposable)center.GetMethod("WatchCollection", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, [manual, (Action)(() => signal.Set())]);
            var newRecord = Directory.CreateDirectory(Path.Combine(manual, "record", "新存档")).FullName;
            File.WriteAllText(Path.Combine(newRecord, "record.json"), "[]");
            Check(signal.Wait(3000) && (string)Field(Sources(custom).GetValue(0), "Profile") == "新存档", "订阅新增存档");
            Check((string)Field(Sources(accountInfo).GetValue(0), "Script") == script, "恢复跟随当前会话的 BetterGI");
            File.WriteAllText(Path.Combine(newRecord, "拾取记录.json"), "[]");
            File.Move(Path.Combine(folderName, "风车菊.json"), Path.Combine(folderName, "甜甜花.json"));
            Check((string)Field(((Array)Field(Read(Sources(custom).GetValue(0)), "Routes")).GetValue(0), "Name") == "甜甜花",
                "按目录中的实际文件名刷新");
        }

        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/SoulLink;component/Theme/Styles.xaml", UriKind.Relative) });
        SoulLink.App.Config.Settings.ThemeMode = Environment.GetEnvironmentVariable("TEST_LIGHT") == "1" ? 1 : 2;
        ThemeManager.Apply();
        var page = new DataCenterPage();
        T Control<T>(string name) => (T)page.FindName("Collection" + name);
        Control<TabItem>("Tab").IsSelected = true;
        var otherAccount = Account("B");
        Control<ComboBox>("Session").ItemsSource = new[] { accountInfo, otherAccount };
        Control<ComboBox>("Session").SelectedIndex = 0;
        Control<ComboBox>("Profile").ItemsSource = new[] { source };
        Control<ComboBox>("Profile").SelectedIndex = 0;
        Control<TextBlock>("Path").Text = "跟随会话  " + script;
        Control<TextBlock>("Notice").Text = (string)Field(data, "Notice");
        var readUI = typeof(DataCenterPage);
        readUI.GetField("_collection", Instance).SetValue(page, data);
        var days = (System.Collections.IDictionary)Field(data, "Days");
        Control<ComboBox>("Days").ItemsSource = days.Keys.Cast<string>().OrderDescending().Append("全部日期").ToArray();
        Control<ComboBox>("Days").SelectedIndex = 0;
        readUI.GetMethod("RenderCollectionRoutes", Instance).Invoke(page, null);
        var list = Control<ListView>("Routes");
        var picks = Control<ListView>("Picks");
        var root = new Border { Child = page, Padding = new Thickness(14) };
        void Draw(int w, string name)
        {
            root.Background = new SolidColorBrush((Color)app.FindResource("Bg0"));
            root.Measure(new Size(w, 778));
            root.Arrange(new Rect(0, 0, w, 778));
            root.UpdateLayout();
            if (Environment.GetEnvironmentVariable("COLLECT_CD_PREVIEW") is not { } preview) return;
            var frame = new DispatcherFrame();
            Task.Delay(1600).ContinueWith(_ => app.Dispatcher.BeginInvoke(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            root.UpdateLayout();
            var image = new RenderTargetBitmap(w, 778, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(preview, name + ".png"));
            png.Save(file);
        }
        Draw(980, "folders");
        Check(list.Items.Count > 0 && (days.Count > 0 ? picks.Items.Count > 0 : picks.Items.Count == 0), "左右分栏对应 JS 实际数据");
        if (args.Length != 0)
        {
            var sample = routes.Cast<object>().Where(x => Field(x,"ScriptPicks") != null)
                .OrderByDescending(x => ((string)Field(x, "Name")).Length).FirstOrDefault();
            if (sample == null) return;
            Control<TextBox>("RouteSearch").Text = (string)Field(sample, "Name");
            for (int i = 0; i < list.Items.Count; i++)
            {
                var row = list.Items[i];
                readUI.GetMethod("ToggleCollectionRow", Instance).Invoke(page, [row]);
                if (!(bool)Field(row, "Folder")) break;
            }
            Draw(800, "long-route");
            return;
        }
        var folder = list.Items[0];
        Check((string)Field(folder,"Red") == "未刷新 2" && (string)Field(folder,"Green") == "已刷新 1" &&
              ((string)Field(folder, "Window")).Contains(now.AddHours(3).LocalDateTime.ToString("HH:mm:ss")) &&
              ((string)Field(folder, "Window")).Contains(now.AddHours(12).LocalDateTime.ToString("HH:mm:ss")), "嵌套汇总与刷新区间");
        Check((string)Field(folder, "FolderDuration") == "总耗时 00:00:40（1/3 条）", "折叠时采用 JS 耗时，缺失值不计入记录数");
        using var keyboardSource = new HwndSource(new HwndSourceParameters("CollectCdCheck") { WindowStyle = 0 });
        void Press(Key key)
        {
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, keyboardSource, 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            root.UpdateLayout();
        }
        void Click(object row)
        {
            list.UpdateLayout();
            var item = (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(row);
            item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
            root.UpdateLayout();
        }
        Click(folder);
        Check(list.Items.Count == 2, "单击展开文件夹");
        list.SelectedIndex = 1;
        Press(Key.Right);
        Check(list.Items.Count == 5, "方向键展开子文件夹");
        Press(Key.Left);
        Check(list.Items.Count == 2, "方向键收起子文件夹");
        Press(Key.Enter);
        var flower = list.Items.Cast<object>().Single(x => (string)Field(x,"Name") == "风车菊");
        Click(flower);
        Check((bool)Field(list.SelectedItem, "Open") && ((string)Field(list.SelectedItem,"DurationHistory")).Contains("00:00:09"), "单击展开路线和耗时历史");
        Draw(980, "expanded");
        Press(Key.Space);
        Check(!(bool)Field(list.SelectedItem, "Open"), "空格收起路线");
        Press(Key.Enter);
        Control<ComboBox>("RouteSort").SelectedIndex = 1;
        Check((string)Field(list.Items[2], "Name") == "小灯草", "按最早刷新时间排序");
        Control<ComboBox>("RouteSort").SelectedIndex = 2;
        Check((string)Field(list.Items[2], "Name") == "风车菊", "按耗时降序");
        Control<TextBox>("RouteSearch").Text = "薄荷";
        Check(list.Items.Count == 3, "筛选路线");
        Control<TextBox>("RouteSearch").Text = "";
        Control<ComboBox>("Status").SelectedIndex = 3;
        Check(list.Items.Count == 0, "CD 未知筛选不混入运行日志");
        Control<ComboBox>("Days").SelectedIndex = 2;
        Check((long)Field(picks.Items[0],"Count") == 12, "按日期汇总");
        Control<ComboBox>("PickSort").SelectedIndex = 1;
        Check((long)Field(picks.Items[0],"Count") == 2, "按数量升序");
        Control<TextBox>("ItemSearch").Text = "薄荷";
        Check(picks.Items.Count == 1, "材料搜索");

        Draw(800, "compact");
        // Direct routes coexist with a nested branch. The sibling has the longest individual run,
        // but the sum in the first branch is larger.
        string rootFolder = Path.Combine(script, "pathing", "蒙德");
        foreach (var (folderPath, name) in new[] {
            (rootFolder, "直属"), (Path.Combine(parent, "山脚", "湖边"), "莲蓬"),
            (Path.Combine(rootFolder, "城内"), "甜甜花"), (Path.Combine(rootFolder, "新路线"), "无记录") })
        {
            Directory.CreateDirectory(folderPath);
            File.WriteAllText(Path.Combine(folderPath, name + ".json"), "{}");
        }
        File.WriteAllText(Path.Combine(records, "record.json"), """
            [{"fileName":"直属.json","history":[{"durationSec":5}]},
             {"fileName":"莲蓬.json","history":[{"durationSec":200},{"durationSec":20}]},
             {"fileName":"甜甜花.json","history":[{"durationSec":55}]}]
            """);
        readUI.GetField("_collection", Instance).SetValue(page, Read());
        Control<ComboBox>("Status").SelectedIndex = 0;
        object Row(string key) => list.Items.Cast<object>().Single(x => (string)Field(x, "Key") == key);
        string Total(string key) => (string)Field(Row(key), "FolderDuration");
        Check(Total("蒙德") == "总耗时 00:01:20（3/7 条）" && Total("蒙德/远郊") == "总耗时 00:00:20（1/4 条）",
            "累加直属和多级目录路线，每条只计上一次耗时");
        Check((string)Field(list.Items[1], "Name") == "城内" && Total("蒙德/新路线") == "暂无耗时记录",
            "按文件夹总耗时排序，缺失值单独标注");
        Click(Row("蒙德/远郊/山脚"));
        Click(Row("蒙德/远郊/山脚/湖边"));
        Check(Total("蒙德/远郊/山脚/湖边") == "总耗时 00:00:20（1/1 条）" && Row("蒙德/远郊/山脚/湖边/莲蓬.json") != null,
            "四级文件夹逐级展开");
        Control<TextBox>("RouteSearch").Text = "莲蓬";
        Check(list.Items.Count == 5 && Total("蒙德") == Total("蒙德/远郊/山脚/湖边"), "搜索保留所有父级并同步重算耗时");
        Draw(800, "nested");
        Control<ComboBox>("Session").SelectedIndex = 1;
        Check(picks.Items.Count == 0 && list.Items.Count == 0 && Control<ComboBox>("Profile").Items.Count == 0,
            "切换会话立即清空旧存档和左右数据");
        File.WriteAllText(Path.Combine(records, "record.json"), "[");
        var broken = Read();
        Check(((Array)Field(broken, "Routes")).Cast<object>().All(r => (bool)Field(r, "Unknown")) &&
            ((System.Collections.IDictionary)Field(broken, "Days")).Count == 2, "CD 文件写入中不误报已刷新，保留每日拾取");
    }
}
