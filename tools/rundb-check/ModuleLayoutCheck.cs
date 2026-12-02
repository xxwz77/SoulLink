using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink;
using SoulLink.Services;
using SoulLink.Views;

internal static class ModuleLayoutCheck
{
    internal static int Run()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-ModuleLayout-");
        string path = Path.Combine(root.FullName, "config.json");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", path);
        const string repository = "module-repository:categories";
        const string overview = "module-placement:overview.actions";
        const string updates = "module-placement:bgi-update.actions";
        string[] categories = ["soullink", "official-data", "bgi", "communications"];
        string[] entries = ["alpha", "middle", "beta"];
        try
        {
            File.WriteAllText(path, """{"Settings": {}}""");
            Reload();
            Check(ModuleLayoutSettings.PinnedIds().Length == 0 && ModuleLayoutSettings.Order(repository, categories).SequenceEqual(categories),
                "旧配置保留默认标签顺序，首页无固定项目");
            Check(ModuleLayoutSettings.Move(repository, "communications", "soullink", after: false, categories),
                "分类按稳定键移动");
            ModuleLayoutSettings.SetPinned("alpha", pinned: true);
            ModuleLayoutSettings.SetPinned("beta", pinned: true);
            ModuleLayoutSettings.SetPinned("alpha", pinned: true);
            Check(ModuleLayoutSettings.Move(overview, "alpha", "beta", after: true, entries)
                && ModuleLayoutSettings.Move(overview, "beta", "middle", after: false, entries), "独立保存首页区域顺序");

            Reload();
            Check(ModuleLayoutSettings.Order(repository, categories).SequenceEqual(["communications", "soullink", "official-data", "bgi"])
                && ModuleLayoutSettings.PinnedIds().SequenceEqual(["alpha", "beta"]), "标签顺序和固定 ID 通过配置读写保留");
            CheckRepositoryView();
            Check(ModuleLayoutSettings.Order(overview, entries).SequenceEqual(["beta", "middle", "alpha"])
                && ModuleLayoutSettings.Order(updates, entries).SequenceEqual(entries), "不同区域的覆盖顺序各自独立");
            Check(ModuleLayoutSettings.Order(overview, ["alpha", "beta"]).SequenceEqual(["beta", "alpha"])
                && ModuleLayoutSettings.Move(overview, "alpha", "beta", after: false, ["alpha", "beta"])
                && ModuleLayoutSettings.Order(overview, ["new", "alpha", "middle", "beta"]).SequenceEqual(["alpha", "middle", "beta", "new"]),
                "隐藏停用项并在其可用时恢复位置，新项按默认顺序追加");
            Check(!ModuleLayoutSettings.Move(overview, "alpha", "missing", after: true, entries)
                && !ModuleLayoutSettings.Move(overview, "alpha", "middle", after: false, entries), "忽略过期目标和无效移动");
            ModuleLayoutSettings.Reset(repository);
            ModuleLayoutSettings.Reset(overview);
            ModuleLayoutSettings.SetPinned("alpha", pinned: false);
            Reload();
            Check(ModuleLayoutSettings.Order(repository, categories).SequenceEqual(categories)
                && ModuleLayoutSettings.Order(overview, ["beta", "middle", "alpha"]).SequenceEqual(["beta", "middle", "alpha"])
                && ModuleLayoutSettings.PinnedIds().SequenceEqual(["beta"]), "分别恢复默认顺序并取消单个固定项");
            return 0;
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Reload() => typeof(App).GetProperty(nameof(App.Config))!.SetValue(null, ConfigStore.Load());

    private static void CheckRepositoryView()
    {
        Exception failure = null;
        var ui = new Thread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml", UriKind.Absolute)
                });
                var view = new PluginRepositoryPage();
                var tabs = (Panel)view.FindName("CategoryTabs");
                var developerKit = (Button)view.FindName("DeveloperKitCard");
                var developerKitLocation = (TextBlock)view.FindName("DeveloperKitLocation");
                var catalog = (ItemsControl)view.FindName("PluginList");
                var selection = typeof(PluginRepositoryPage).GetField("_category", BindingFlags.Instance | BindingFlags.NonPublic)!;
                view.OnPageActivated();
                var buttons = tabs.Children.OfType<Button>().ToArray();
                Check(buttons.Select(button => (string)button.Tag).SequenceEqual(["communications", "soullink", "official-data", "bgi"])
                    && (string)selection.GetValue(view) == "communications", "仓库激活时显示并选中用户移到最前的分类");
                Check(buttons.All(button => button.IsTabStop && button.AllowDrop && AutomationProperties.GetHelpText(button).Contains("Ctrl")),
                    "所有分类标签可用 Tab 到达、接受拖放并提供键盘排序提示");
                var bgi = buttons.Single(button => (string)button.Tag == "bgi");
                bgi.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check((string)selection.GetValue(view) == "bgi", "拖动后的分类按 ID 响应点击");
                Check(developerKit.Visibility == Visibility.Collapsed, "其他分类隐藏第三方模块开发卡片");
                buttons.Single(button => (string)button.Tag == "soullink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var catalogContent = (Panel)developerKit.Parent;
                Check(developerKit.Visibility == Visibility.Visible && catalogContent.Children.Contains(catalog)
                    && catalogContent.Children.IndexOf(developerKit) < catalogContent.Children.IndexOf(catalog)
                    && !string.IsNullOrWhiteSpace(developerKitLocation.Text),
                    "离线时第三方模块开发优先显示在 SoulLink 分类并提示资料位置");
                view.OnPageDeactivated();
                view.OnPageActivated();
                Check((string)selection.GetValue(view) == "communications", "离开再进入仓库时选中第一分类");
                view.OnPageDeactivated();
            }
            catch (Exception ex) { failure = ex; }
            finally { app.Shutdown(); }
        })
        { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        if (!ui.Join(TimeSpan.FromSeconds(15))) throw new TimeoutException("仓库界面验证超时");
        if (failure != null) throw new InvalidOperationException("仓库界面验证失败", failure);
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("OK " + message);
    }
}
