using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public sealed class MiyousheModulePage : UserControl
{
    private static readonly (string Region, string Label)[] ModuleTabs =
        [("cn", "米游社国服"), ("os", "HoYoLAB 国际服")];

    internal static IEnumerable<(string Region, string Label)> AvailableTabs()
    {
        foreach (var tab in ModuleTabs)
            if (MiyousheModules.GetActive(tab.Region) != null) yield return tab;
    }

    private readonly Button _domestic;
    private readonly Button _overseas;
    private readonly ContentControl _host = new();
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
    private FrameworkElement? _view;
    private IOfficialDataModule? _module;
    private string _region = "cn";
    private bool _active;

    public MiyousheModulePage()
    {
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        var root = new DockPanel { Margin = new Thickness(22, 12, 22, 0) };
        var heading = new TextBlock
        {
            Text = "米游社",
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var banner = Theme.MoonPageArt.Heading(heading, 3, "pendant");
        DockPanel.SetDock(banner, Dock.Top);
        root.Children.Add(banner);
        _domestic = AddTab(ModuleTabs[0].Label, ModuleTabs[0].Region);
        _overseas = AddTab(ModuleTabs[1].Label, ModuleTabs[1].Region);
        DockPanel.SetDock(_tabs, Dock.Top);
        root.Children.Add(_tabs);
        _host.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _host.VerticalContentAlignment = VerticalAlignment.Stretch;
        root.Children.Add(_host);
        Content = root;
    }

    private Button AddTab(string name, string region)
    {
        var button = new Button { Content = name, Margin = new Thickness(0, 0, 8, 0) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        button.Click += (_, _) => SelectRegion(region);
        _tabs.Children.Add(button);
        return button;
    }

    internal bool SelectRegion(string region)
    {
        if (MiyousheModules.GetActive(region) is not { } requested) return false;
        _region = region;
        RefreshModules();
        return ReferenceEquals(_module, requested) && _view != null;
    }

    internal void OnPageActivated()
    {
        _active = true;
        RefreshModules();
    }

    internal void OnPageDeactivated()
    {
        _active = false;
        DetachModule();
    }

    internal void RefreshModules()
    {
        if (!_active) return;
        var domestic = MiyousheModules.GetActive("cn");
        var overseas = MiyousheModules.GetActive("os");
        _tabs.Visibility = domestic != null && overseas != null ? Visibility.Visible : Visibility.Collapsed;
        var selected = _region == "os" ? overseas : domestic;
        if (selected == null)
        {
            _region = domestic != null ? "cn" : "os";
            selected = domestic ?? overseas;
        }
        _domestic.SetResourceReference(ForegroundProperty, _region == "cn" ? "DesktopAccent" : "TextPrimary");
        _overseas.SetResourceReference(ForegroundProperty, _region == "os" ? "DesktopAccent" : "TextPrimary");

        if (ReferenceEquals(_module, selected)) return;
        DetachModule();
        if (selected == null) return;
        try
        {
            _view = DesktopPlugins.CreateModuleView(selected);
            _module = selected;
            _host.Content = _view;
            selected.SetLobbyViewActive(_view, true);
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("MiyousheModulePage.Open", ex);
            DetachModule();
            _host.Content = "暂时无法打开这个模块，请在模块仓库检查运行状态。";
        }
    }

    private void DetachModule()
    {
        var view = _view;
        var module = _module;
        _view = null;
        _module = null;
        _host.Content = null;
        if (view == null || module == null) return;
        try { module.SetLobbyViewActive(view, false); }
        catch (Exception ex) { App.AppendErrorLog("MiyousheModulePage.Close", ex); }
    }
}
