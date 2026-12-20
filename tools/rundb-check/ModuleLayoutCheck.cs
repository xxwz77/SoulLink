using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SoulLink;
using SoulLink.Plugins;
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
            string[] upgraded = ["soullink", "clients", "official-data", "bgi", "communications"];
            Check(ModuleLayoutSettings.Move(repository, "clients", "official-data", after: true, upgraded),
                "旧布局首次移动客户端标签以显示位置为准");
            Reload();
            Check(ModuleLayoutSettings.Order(repository, upgraded).SequenceEqual(["communications", "soullink", "official-data", "clients", "bgi"]),
                "客户端标签移动后保留自定义位置");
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
            Check(ModuleLayoutSettings.Order(repository, upgraded).SequenceEqual(upgraded)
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
                var autoUpdate = (CheckBox)view.FindName("AutoUpdateButton");
                var categoryUpdates = (CheckBox)view.FindName("CategoryUpdates");
                var catalog = (ItemsControl)view.FindName("PluginList");
                Check(autoUpdate.IsTabStop && autoUpdate.Focusable && autoUpdate.IsChecked == false
                    && categoryUpdates.IsTabStop && !categoryUpdates.IsEnabled, "自动更新默认关闭，分类无已安装模块时不可全选");
                var rowType = typeof(PluginRepositoryPage).GetNestedType("PluginRow", BindingFlags.NonPublic)!;
                var fixtures = Array.CreateInstance(rowType, 2);
                for (int i = 0; i < fixtures.Length; i++)
                {
                    var plugin = new DesktopPluginInfo($"auto-fixture-{i}", "测试", "1.0.1", "1.0.0", true, true, "1.0.0", false, null);
                    fixtures.SetValue(Activator.CreateInstance(rowType, [plugin, true, false]), i);
                }
                // V8 filters the displayed cards without reducing the scope of a category operation.
                typeof(PluginRepositoryPage).GetField("_categoryRows", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(view, fixtures);
                var filtered = Array.CreateInstance(rowType, 1);
                filtered.SetValue(fixtures.GetValue(0), 0);
                catalog.ItemsSource = filtered;
                categoryUpdates.IsChecked = true;
                categoryUpdates.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(DesktopPlugins.IsAutoUpdateSelected("auto-fixture-0")
                    && DesktopPlugins.IsAutoUpdateSelected("auto-fixture-1"), "自动更新支持本分类全选");
                var option = new CheckBox { DataContext = fixtures.GetValue(1), IsChecked = false };
                typeof(PluginRepositoryPage).GetMethod("ModuleUpdate_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(view, [option, new RoutedEventArgs(Button.ClickEvent)]);
                ConfigStore.Flush();
                Check(ConfigStore.Load().Settings.AutoUpdateDesktopModules
                    && ConfigStore.Load().Settings.AutoUpdateDesktopModuleIds.SequenceEqual(["auto-fixture-0"])
                    && DesktopPlugins.IsAutoUpdateSelected("auto-fixture-0")
                    && !DesktopPlugins.IsAutoUpdateSelected("auto-fixture-1")
                    && autoUpdate.IsChecked == true && categoryUpdates.IsChecked == null, "仅选中模块启用自动更新");
                autoUpdate.IsChecked = false;
                autoUpdate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ConfigStore.Flush();
                Check(!ConfigStore.Load().Settings.AutoUpdateDesktopModules
                    && ConfigStore.Load().Settings.AutoUpdateDesktopModuleIds.SequenceEqual(["auto-fixture-0"])
                    && !DesktopPlugins.IsAutoUpdateSelected("auto-fixture-0"), "关闭模块自动更新后保留选择");
                var trustEntry = DesktopModuleEntries.Describe(new(BgiTrust.ModuleId, "SoulLink 互联授权",
                    "1.0.1", "1.0.1", true, true, "1.0.1", false, null, Category: "soullink"));
                Check(DesktopModuleEntries.UsesRepositoryCard(BgiTrust.ModuleId)
                    && DesktopModuleEntries.UsesRepositoryCard("rdp-explorer")
                    && DesktopModuleEntries.Destination(BgiTrust.ModuleId) == DesktopModuleDestination.BetterGiTrust
                    && trustEntry.Locations[0].StartsWith("模块仓库") && trustEntry.OpensSettingsDirectly,
                    "互联授权和 RDP 资源管理器从模块卡打开，互联授权保留独立页面");
                var tabs = (Panel)view.FindName("CategoryTabs");
                var developerKit = (Button)view.FindName("DeveloperKitCard");
                var developerKitLocation = (TextBlock)view.FindName("DeveloperKitLocation");
                var selection = typeof(PluginRepositoryPage).GetField("_category", BindingFlags.Instance | BindingFlags.NonPublic)!;
                view.OnPageActivated();
                var buttons = tabs.Children.OfType<Button>().ToArray();
                Check(buttons.Select(button => (string)button.Tag).SequenceEqual(["communications", "soullink", "clients", "official-data", "bgi", "executor"])
                    && (string)selection.GetValue(view) == "communications", "仓库激活时显示并选中用户移到最前的分类");
                Check(buttons.All(button => button.IsTabStop && button.AllowDrop && AutomationProperties.GetHelpText(button).Contains("Ctrl")),
                    "所有分类标签可用 Tab 到达、接受拖放并提供键盘排序提示");
                var executor = buttons.Single(button => (string)button.Tag == "executor");
                executor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check((string)selection.GetValue(view) == "executor" && developerKit.Visibility == Visibility.Collapsed &&
                    categoryUpdates.Visibility == Visibility.Visible, "轻量执行器可选中且保留分类更新");
                var bgi = buttons.Single(button => (string)button.Tag == "bgi");
                bgi.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check((string)selection.GetValue(view) == "bgi", "拖动后的分类按 ID 响应点击");
                Check(developerKit.Visibility == Visibility.Collapsed, "其他分类隐藏第三方模块开发卡片");
                buttons.Single(button => (string)button.Tag == "soullink").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var catalogContent = (Panel)developerKit.Parent;
                var clients = new FrameworkElement[] { (Border)view.FindName("CoopClientCard"),
                    (Border)view.FindName("RemoteClientCard"), (ItemsControl)view.FindName("MobileClientCards") };
                Check(developerKit.Visibility == Visibility.Visible && catalogContent.Children.Contains(catalog)
                    && catalogContent.Children.IndexOf(developerKit) < catalogContent.Children.IndexOf(catalog)
                    && clients.All(c => c.Visibility == Visibility.Collapsed)
                    && !string.IsNullOrWhiteSpace(developerKitLocation.Text),
                    "离线时第三方模块开发优先显示在 SoulLink 分类并提示资料位置");
                buttons.Single(button => (string)button.Tag == "clients").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(clients.All(c => c.Visibility == Visibility.Visible) && ((ItemsControl)clients[2]).Items.Count == 2
                    && developerKit.Visibility == Visibility.Collapsed && categoryUpdates.Visibility == Visibility.Collapsed
                    && ((Panel)view.FindName("ModuleActions")).Visibility == Visibility.Collapsed
                    && autoUpdate.Visibility == Visibility.Collapsed
                    && ((Panel)view.FindName("ModuleNotices")).Visibility == Visibility.Collapsed
                    && catalog.Visibility == Visibility.Collapsed && catalog.Items.Count == 0,
                    "客户端分类离线显示两张独立客户端和两张移动端卡片，隐藏模块及自动更新操作");
                bgi.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(clients.All(c => c.Visibility == Visibility.Collapsed) && catalog.Visibility == Visibility.Visible
                    && categoryUpdates.Visibility == Visibility.Visible && autoUpdate.Visibility == Visibility.Visible
                    && ((Panel)view.FindName("ModuleActions")).Visibility == Visibility.Visible, "离开客户端分类恢复模块管理");
                view.OnPageDeactivated();
                view.OnPageActivated();
                Check((string)selection.GetValue(view) == "communications", "离开再进入仓库时选中第一分类");
                view.OnPageDeactivated();
                CheckActionColors(view, catalog);
                CheckMessageCenterTabs();
                CheckGroupPage();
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

    private sealed class PageModule(string id) : ISoulLinkDesktopPlugin
    {
        public string Id => id;
        public bool Active { get; private set; }
        public int Created { get; private set; }
        public void Start() { }
        public Task StopAsync() => Task.CompletedTask;
        public FrameworkElement CreateLobbyView() { Created++; return new TextBox(); }
        public void SetLobbyViewActive(FrameworkElement view, bool active) => Active = active;
    }

    private static void CheckGroupPage()
    {
        var view = new ModuleGroupPage();
        var tabs = view.Children.OfType<TabControl>().Single();
        var host = new Window { Content = view, Width = 850, Height = 520, Opacity = 0,
            ShowActivated = false, ShowInTaskbar = false };
        var pots = new PageModule("coop-pots");
        var maps = new PageModule("executor-maps");
        var gathering = new PageModule("gathering");
        DesktopGroupPage Pot() => new(pots.Id, "联机罐子", pots);
        DesktopGroupPage Map() => new(maps.Id, "地图资源", maps);
        DesktopGroupPage Gather() => new(gathering.Id, "CD采集", gathering);
        void Show(params DesktopGroupPage[] pages) => view.ShowGroup(new("game-automation", "轻量执行器", pages));
        try
        {
            Show();
            host.Show();
            Check(!tabs.IsVisible && view.Children.OfType<TextBlock>().Single().IsVisible, "没有子模块时提示前往模块仓库");
            var tracking = new PageModule("map-tracking");
            var group = new DesktopModuleGroup("game-automation", "轻量执行器",
                [new DesktopGroupPage(tracking.Id, "地图追踪", tracking), Pot(), Map(), Gather()]);
            view.ShowGroup(group);
            host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
            Check(tabs.Items.Count == 4 && tracking.Active && pots.Created == 0 &&
                ((TabItem)tabs.Items[0]).Header as string == "地图追踪", "地图追踪排在首位，未选页不创建视图");
            tabs.SelectedIndex = 1;
            view.ShowGroup(group, tracking.Id);
            Check(tabs.SelectedIndex == 0 && tracking.Active && !pots.Active && tracking.Created == 1,
                "从其他页签按模块 ID 返回地图追踪时复用视图");
            bool prompted = false, saved = false;
            try { ModuleMessaging.OpenModuleDocument("route-studio", null, _ => saved = true); }
            catch (NotSupportedException ex) when (ex.Message.Contains("模块仓库")) { prompted = true; }
            Check(prompted && !saved && tracking.Active, "缺少迹线且没有主窗口时提示前往模块仓库，不触发保存");
            Show(Pot(), Map(), Gather());
            host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
            Check(tabs.Items.Count == 3 && pots.Active && maps.Created == 0 && gathering.Created == 0,
                "分组页只打开当前页签");
            CheckTabKeyboard(host, tabs, (TabItem)tabs.Items[0], (TabItem)tabs.Items[1]);
            tabs.SelectedIndex = 1;
            Check(!pots.Active && maps.Active, "切换页签停用原视图");
            Show(Pot(), Map());
            Check(maps.Active && maps.Created == 1, "其他模块停用时保留当前编辑内容");
            var old = maps;
            maps = new PageModule(old.Id);
            Show(Pot(), Map(), Gather());
            Check(!old.Active && maps.Active && tabs.SelectedIndex == 1, "热更新后仍选中同一个功能并激活新视图");
            view.Visibility = Visibility.Collapsed;
            Check(!maps.Active, "隐藏时停用视图");
            view.Visibility = Visibility.Visible;
            Check(maps.Active && maps.Created == 1, "恢复时复用视图");
            view.ShowReplacing();
            Check(!maps.Active && !tabs.IsVisible, "切换分组模块时暂停子视图");
            Show(Pot(), Map(), Gather());
            Check(maps.Active && maps.Created == 1, "恢复分组后保留原页签和输入");
            Show(Pot(), Gather());
            Check(!maps.Active && pots.Active && pots.Created == 1, "移除选中模块后回到可用页签");
            view.ClearGroup();
            Check(!pots.Active && tabs.Items.Count == 0 && view.GroupId == null, "离开分组页后释放模块引用");
        }
        finally { host.Close(); }
    }

    private static void CheckMessageCenterTabs()
    {
        var view = new MessageCenterPage { UseLayoutRounding = true };
        var pageBody = (DockPanel)view.Content;
        var tabs = pageBody.Children.OfType<TabControl>().Single();
        var qq = new TabItem { Header = "QQ 机器人" };
        var subscriptions = new TabItem { Header = "消息订阅" };
        tabs.Items.Add(qq);
        var host = new Window { Content = view, Width = 850, Height = 520, Opacity = 0,
            ShowActivated = false, ShowInTaskbar = false };
        try
        {
            host.Show();
            tabs.SelectedItem = qq;
            host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
            CheckTabOutline(qq, view, "单标签 QQ");

            tabs.Items.Insert(0, subscriptions);
            tabs.SelectedItem = subscriptions;
            host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
            CheckTabKeyboard(host, tabs, subscriptions, qq);
            foreach (double width in new[] { 850d, 440d, 225d })
            {
                host.Width = width;
                foreach (TabItem selected in new[] { subscriptions, qq })
                {
                    tabs.SelectedItem = selected;
                    host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
                    foreach (TabItem tab in tabs.Items) CheckTabOutline(tab, view, $"双标签 {tab.Header}，宽度 {width:F0}");
                }
            }
            var heading = ((DockPanel)pageBody.Children[0]).Children.OfType<TextBlock>().Single();
            Check(AutomationProperties.GetHeadingLevel(heading) == AutomationHeadingLevel.Level1,
                "消息通知页面标题一级可访问，标签从属于页面标题");
            Console.WriteLine($"OK 实际 WPF 窗口 {VisualTreeHelper.GetDpi(view).DpiScaleX:P0} 缩放，单、双标签外框及窄窗口不裁切");
        }
        finally { host.Close(); }

        foreach (double scale in new[] { 1d, 1.25, 1.5 })
        {
            var scaledView = new MessageCenterPage { UseLayoutRounding = true };
            var scaledTabs = ((DockPanel)scaledView.Content).Children.OfType<TabControl>().Single();
            scaledTabs.Items.Add(new TabItem { Header = "消息订阅" });
            scaledTabs.Items.Add(new TabItem { Header = "QQ 机器人" });
            scaledTabs.SelectedIndex = 1;
            VisualTreeHelper.SetRootDpi(scaledView, new DpiScale(scale, scale));
            var size = new Size(440, 480);
            scaledView.Measure(size);
            scaledView.Arrange(new Rect(size));
            Check(scaledTabs.Items.OfType<TabItem>().All(tab => Math.Abs(VisualTreeHelper.GetDpi(tab).DpiScaleX - scale) < 0.001),
                $"离屏 WPF {scale:P0} 缩放传给两个标签的视觉树");
            foreach (TabItem tab in scaledTabs.Items)
                CheckTabOutline(tab, scaledView, $"离屏 WPF {scale:P0} {tab.Header}");
        }
    }

    private static void CheckTabKeyboard(Window host, TabControl tabs, TabItem first, TabItem second)
    {
        var headers = (TabPanel)tabs.Template.FindName("Headers", tabs);
        Check(first.Focusable && first.IsTabStop && second.Focusable && second.IsTabStop &&
            KeyboardNavigation.GetTabNavigation(headers) == KeyboardNavigationMode.Once &&
            ReferenceEquals(first.PredictFocus(FocusNavigationDirection.Right), second) &&
            ReferenceEquals(second.PredictFocus(FocusNavigationDirection.Left), first),
            "键盘可到达标签，并在两个标签间左右导航");

        var focus = new Control { Style = second.FocusVisualStyle };
        focus.ApplyTemplate();
        var cue = (Border)VisualTreeHelper.GetChild(focus, 0);
        var source = PresentationSource.FromVisual(host);
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Tab)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = second });
        focus.Measure(second.RenderSize);
        focus.Arrange(new Rect(second.RenderSize));
        var plate = (Border)second.Template.FindName("Plate", second);
        Rect focusOutline = cue.TransformToAncestor(focus).TransformBounds(new Rect(cue.RenderSize));
        Rect tabOutline = plate.TransformToAncestor(second).TransformBounds(new Rect(plate.RenderSize));
        Check(cue.Visibility == Visibility.Visible && cue.BorderThickness == new Thickness(2),
            "Tab 输入显示应用统一的实线键盘焦点");
        Check(tabOutline.Contains(focusOutline), "键盘焦点实线位于标签圆角外框内");
        InputManager.Current.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = second });
        Check(cue.Visibility == Visibility.Collapsed, "鼠标输入隐藏标签焦点外框");
    }

    private static void CheckTabOutline(TabItem tab, MessageCenterPage view, string scenario)
    {
        var plate = (Border)tab.Template.FindName("Plate", tab);
        var outline = new Rect(plate.RenderSize);
        if (outline.Width <= 1 || outline.Height <= 1)
            throw new InvalidOperationException($"{scenario}没有可绘制的标签外框。");
        var pageBounds = new Rect(view.RenderSize);
        if (!pageBounds.Contains(plate.TransformToAncestor(view).TransformBounds(outline)))
            throw new InvalidOperationException($"{scenario}外框超出页面范围 {pageBounds}。");
        for (Visual ancestor = plate; ancestor != null; ancestor = VisualTreeHelper.GetParent(ancestor) as Visual)
        {
            if (VisualTreeHelper.GetClip(ancestor) is { } clip)
            {
                Rect inAncestor = ancestor == plate ? outline : plate.TransformToAncestor(ancestor).TransformBounds(outline);
                if (!clip.Bounds.Contains(inAncestor))
                    throw new InvalidOperationException($"{scenario}外框 {inAncestor} 超出 {ancestor.GetType().Name} 裁切范围 {clip.Bounds}。");
            }
        }
    }

    private static void CheckActionColors(PluginRepositoryPage view, ItemsControl catalog)
    {
        var plugin = new DesktopPluginInfo("color-fixture", "颜色测试", "1.0.1", "1.0.0", true, true, "1.0.0", false, null);
        var rowType = typeof(PluginRepositoryPage).GetNestedType("PluginRow", BindingFlags.NonPublic)!;
        var row = Activator.CreateInstance(rowType, [plugin, true, false]);
        catalog.ItemsSource = new[] { row };
        var host = new Window { Content = view, Width = 1100, Height = 720, Opacity = 0,
            ShowActivated = false, ShowInTaskbar = false };
        int previousTheme = App.Config.Settings.ThemeMode;
        try
        {
            host.Show();
            foreach (int mode in new[] { 1, 2, 1 })
            {
                App.Config.Settings.ThemeMode = mode;
                ThemeManager.Apply();
                host.Dispatcher.Invoke(host.UpdateLayout, DispatcherPriority.ContextIdle);
                var card = (ContentPresenter)catalog.ItemContainerGenerator.ContainerFromIndex(0);
                card.ApplyTemplate();
                CheckAction("CardPackageButton", "MintBrush", "ModuleUpdateTint");
                CheckAction("CardToggleButton", "ModuleDisableBrush", "ModuleDisableTint");
                CheckAction("CardDeleteButton", "ModuleDeleteBrush", "ModuleDeleteTint");

                void CheckAction(string name, string ink, string tint)
                {
                    var button = (Button)card.ContentTemplate.FindName(name, card);
                    button.ApplyTemplate();
                    var rendered = (Border)button.Template.FindName("Bg", button);
                    var expectedInk = ((SolidColorBrush)button.FindResource(ink)).Color;
                    var expectedTint = ((SolidColorBrush)button.FindResource(tint)).Color;
                    Check(((SolidColorBrush)button.Foreground).Color == expectedInk &&
                        ((SolidColorBrush)rendered.BorderBrush).Color == expectedInk &&
                        ((SolidColorBrush)rendered.Background).Color == expectedTint,
                        $"{button.Content}的文字、模板边框和底色随主题切换");
                }
            }
        }
        finally
        {
            host.Close();
            App.Config.Settings.ThemeMode = previousTheme;
            ThemeManager.Apply();
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("OK " + message);
    }
}
