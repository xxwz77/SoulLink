using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private readonly Dictionary<string, Button> _moduleButtons = new();

    private void RefreshModuleNavigation()
    {
        var modules = DesktopPlugins.SidebarModules();
        foreach (string id in _moduleButtons.Keys.Except(modules.Select(m => m.Id)).ToArray())
        {
            RailIcons.Children.Remove(_moduleButtons[id]);
            _moduleButtons.Remove(id);
        }
        foreach (var module in modules)
        {
            if (_moduleButtons.TryGetValue(module.Id, out var old) && Equals(old.ToolTip, module.Name)) continue;
            if (old != null) RailIcons.Children.Remove(old);
            var button = new Button { Tag = "module/" + module.Id, ToolTip = module.Name };
            button.SetResourceReference(StyleProperty, "DesktopNavButton");
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            content.ColumnDefinitions.Add(new ColumnDefinition());
            content.Children.Add(new TextBlock { Text = "\uE74C", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 19, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = module.Name, FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis };
            label.SetBinding(VisibilityProperty, new Binding("Visibility") { Source = NavTextCli });
            Grid.SetColumn(label, 1);
            content.Children.Add(label);
            button.Content = content;
            button.Click += (_, _) =>
            {
                if (DesktopPlugins.GetActive(module.Id) == null) return;
                NavigateTo("plugins");
                PluginRepositoryView.OpenModule(module.Id, module.Name);
                if (_autoHide) SetNavCollapsed(true, "模块入口");
            };
            _moduleButtons[module.Id] = button;
            RailIcons.Children.Insert(RailIcons.Children.IndexOf(NavCli), button);
        }
    }
}
