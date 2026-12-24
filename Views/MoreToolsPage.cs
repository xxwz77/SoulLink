using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SoulLink.Services;

namespace SoulLink.Views;

public sealed class MoreToolsPage : UserControl
{
    private readonly UniformGrid _tiles = new() { Columns = 4, Margin = new Thickness(-6, -6, -6, 8) };

    public MoreToolsPage()
    {
        var body = new StackPanel();
        var heading = new TextBlock { Text = "更多工具", VerticalAlignment = VerticalAlignment.Center };
        heading.SetResourceReference(StyleProperty, "PageHeading");
        heading.SetResourceReference(MarginProperty, "MoonHeaderInset");
        body.Children.Add(new Grid { Height = 76, Children = { new Theme.MoonPageArt { Scene = 2, Portrait = "girl2", Margin = new Thickness(0, 5, 0, 9) }, heading } });
        body.Children.Add(_tiles);
        _tiles.SizeChanged += (_, _) => _tiles.Columns = Math.Clamp((int)(_tiles.ActualWidth / 278), 1, 4);
        var links = new StackPanel();
        links.Children.Add(new Border { Padding = new Thickness(18, 0, 18, 0), Height = 52, Child = Label("常用入口", 15) });
        links.Children.Add(Link("远程桌面", "查看已保存的连接、代理投送和 RDP Wrapper。",
            ActionButton("连接参数", host => host.NavigateTo("rdp-settings")),
            ActionButton("RDP 设置", host =>
            {
                host.NavigateTo("remote");
                host.RemoteView.ProfilesTab.IsChecked = true;
            })));
        links.Children.Add(Link("版本管理", "主程序更新、BetterGI、路线包及脚本仓库。",
            ActionButton("检查主程序", host => host.VersionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))),
            ActionButton("更新资源", host => host.NavigateTo("update"))));
        var section = new Border { Padding = new Thickness(0), Child = links };
        section.SetResourceReference(StyleProperty, "DesktopCard");
        body.Children.Add(section);
        Content = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };
    }

    internal void Refresh(StackPanel railTools)
    {
        _tiles.Children.Clear();
        var inventory = Tile("背包管理", "查看材料库存、关注和变化趋势", "\uE7B8", true);
        inventory.IsEnabled = WebHost.BrowserPort > 0 && AccountScope.Accounts().Any(a => !AccountScope.IsPrimaryUser(a));
        if (!inventory.IsEnabled) inventory.ToolTip = "请先启用网页访问并配置可用的挂机账号";
        ToolTipService.SetShowOnDisabled(inventory, true);
        inventory.Click += (_, _) =>
        {
            if (WebHost.BrowserPort <= 0 || !AccountScope.Accounts().Any(a => !AccountScope.IsPrimaryUser(a))) return;
            try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{WebHost.BrowserPort}/#/inventory") { UseShellExecute = true }); }
            catch (Exception error) { App.AppendErrorLog("OpenInventory", error); }
        };
        foreach (var entry in railTools.Children.OfType<Button>())
        {
            if (entry.Tag is not string key || key == "rdp-settings") continue;
            var (description, glyph) = key switch
            {
                "module/" + DesktopPlugins.GameArchiveId => ("角色、装备、祈愿与材料档案", "\uE7B8"),
                "module/route-studio" => ("查看地图、编辑和管理路线", "\uE81E"),
                "procs" => ("进程清理、启动项与系统策略", "\uE9D9"),
                "miyoushe" => ("角色绑定、签到、札记与流水", "\uE77B"),
                "messages" => ("订阅范围、接收端和提醒间隔", "\uEA8F"),
                "cli" => ("示例参数、调试结果与退出码", "\uE756"),
                "feedback" => ("反馈名单、发送者和自动规则", "\uE8F2"),
                _ => ("打开工具", "\uECAA")
            };
            var path = entry.Tag is string tag && tag.StartsWith("module/", StringComparison.Ordinal)
                ? (entry.Content as Grid)?.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault()?.Data : null;
            var tile = Tile(AutomationProperties.GetName(entry), description, glyph, geometry: path);
            tile.SetBinding(VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = entry });
            tile.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = entry });
            tile.Click += (_, _) =>
            {
                if (entry.IsEnabled && entry.Visibility == Visibility.Visible)
                    entry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
        }
    }

    private Button Tile(string title, string caption, string glyph, bool external = false, Geometry? geometry = null)
    {
        var content = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var icon = Label(glyph, 18);
        icon.FontFamily = new FontFamily("Segoe MDL2 Assets");
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.SetResourceReference(TextBlock.ForegroundProperty, "DesktopAccent");
        var mark = new Border { Width = 45, Height = 45, CornerRadius = new CornerRadius(14), Child = icon, Margin = new Thickness(0, 0, 14, 0) };
        if (geometry != null)
        {
            var shape = new System.Windows.Shapes.Path { Width = 21, Height = 21, Stretch = Stretch.Uniform, Data = geometry,
                StrokeThickness = 1.65, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            shape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DesktopAccent");
            mark.Child = shape;
        }
        mark.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
        content.Children.Add(mark);
        var arrow = Label(external ? "\uE8A7" : "\uE76C", 12);
        arrow.FontFamily = icon.FontFamily;
        DockPanel.SetDock(arrow, Dock.Right);
        content.Children.Add(arrow);
        content.Children.Add(Copy(title, caption, 15));
        var button = new Button { Content = content, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        button.SetResourceReference(StyleProperty, "DesktopButton");
        AutomationProperties.SetName(button, title);
        var card = new Border { Child = button, Margin = new Thickness(6), MinHeight = 110, Padding = new Thickness(18, 8, 18, 8) };
        card.SetResourceReference(StyleProperty, "DesktopCard");
        card.SetBinding(VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = button });
        _tiles.Children.Add(card);
        return button;
    }

    private Button ActionButton(string label, Action<MainWindow> go)
    {
        var button = new Button { Content = label, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(StyleProperty, "DesktopButton");
        button.Click += (_, _) => { if (Window.GetWindow(this) is MainWindow host) go(host); };
        return button;
    }

    private static Border Link(string title, string caption, params Button[] buttons)
    {
        var row = new DockPanel();
        foreach (var action in buttons.Reverse()) { DockPanel.SetDock(action, Dock.Right); row.Children.Add(action); }
        row.Children.Add(Copy(title, caption, 13));
        var border = new Border { Padding = new Thickness(18, 10, 18, 10), MinHeight = 68, BorderThickness = new Thickness(0, 1, 0, 0), Child = row };
        border.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
        return border;
    }

    private static StackPanel Copy(string title, string description, int size)
    {
        var caption = Label(description, 12);
        caption.FontWeight = FontWeights.Normal;
        caption.Margin = new Thickness(0, 5, 4, 0);
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Label(title, size), caption } };
    }

    private static TextBlock Label(string text, int size)
    {
        var label = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return label;
    }
}
