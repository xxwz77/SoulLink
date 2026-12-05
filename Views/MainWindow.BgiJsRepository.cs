using System;
using System.Windows;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private const string BgiJsPageKey = "bgijs";
    private ISoulLinkDesktopPlugin? _bgiJsModule;
    private bool _bgiJsPageActive;

    private void RefreshBgiJsPage()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshBgiJsPage);
            return;
        }

        var plugin = DesktopPlugins.GetActive(DesktopPlugins.BgiJsRepositoryId);
        UpdateBgiJsTab.Visibility = plugin == null ? Visibility.Collapsed : Visibility.Visible;
        if (!ReferenceEquals(_bgiJsModule, plugin)) DetachBgiJsPage();
        if (_activePage != BgiJsPageKey)
        {
            SetBgiJsPageActive(false);
            return;
        }

        if (plugin == null)
        {
            SetActivePage("update");
            return;
        }

        try
        {
            if (BgiJsRepositoryHost.Content == null)
            {
                BgiJsRepositoryHost.Content = DesktopPlugins.CreateModuleView(plugin);
                _bgiJsModule = plugin;
            }
            SetBgiJsPageActive(true);
        }
        catch (Exception error)
        {
            App.AppendErrorLog("BgiJsRepository.Open", error);
            DetachBgiJsPage();
            SetActivePage("update");
        }
    }

    private void SetBgiJsPageActive(bool active)
    {
        if (_bgiJsPageActive == active) return;
        if (_bgiJsModule is not { } plugin || BgiJsRepositoryHost.Content is not FrameworkElement view) return;
        _bgiJsPageActive = active;
        plugin.SetLobbyViewActive(view, active);
    }

    private void DetachBgiJsPage()
    {
        SetBgiJsPageActive(false);
        BgiJsRepositoryHost.Content = null;
        _bgiJsModule = null;
    }
}
