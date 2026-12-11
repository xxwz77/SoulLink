using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Controls;

public partial class RdpSessionMaskSettings : UserControl
{
    private bool _updating;
    internal event Action<bool>? RequestedChanged;

    public RdpSessionMaskSettings() => InitializeComponent();

    internal void LoadStyle(Account account, bool pauseOptionsAvailable)
    {
        var backend = account.RdpBackend;
        RemoteViewportMaskCheck.Visibility = RemoteViewportMaskStatus.Visibility =
            RdpRemoteMaskSession.UsesSessionHelper(backend) ? Visibility.Visible : Visibility.Collapsed;
        AppearanceHeading.Text = backend switch
        {
            RdpClientBackend.Windows => "手动遮罩样式",
            RdpClientBackend.FreeRdp => "图形传输暂停",
            _ => "图形传输暂停"
        };
        AppearanceEditor.ShowTransportPauseOption(backend == RdpClientBackend.FreeRdp && pauseOptionsAvailable);
        FrontendSection.Visibility = backend != RdpClientBackend.Windows && pauseOptionsAvailable
            ? Visibility.Visible : Visibility.Collapsed;
        if (FrontendSection.Visibility == Visibility.Visible) FrontendEditor.Load(account);
        AppearanceEditor.Load(account);
    }

    internal void UpdateState(bool automatic, bool requested, bool enabled, string status)
    {
        if (RemoteViewportMaskCheck.Visibility != Visibility.Visible) return;
        RemoteViewportMaskCheck.Content = automatic ? "启用此会话的自动遮罩" : "显示此会话的远端遮罩";
        _updating = true;
        try { RemoteViewportMaskCheck.IsChecked = requested; }
        finally { _updating = false; }
        RemoteViewportMaskCheck.IsEnabled = enabled;
        if (RemoteViewportMaskStatus.Text == status) return;
        RemoteViewportMaskStatus.Text = status;
        UIElementAutomationPeer.FromElement(RemoteViewportMaskStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void RemoteViewportMask_Changed(object sender, RoutedEventArgs e)
    {
        if (!_updating && sender is CheckBox { IsEnabled: true, IsVisible: true } option)
            RequestedChanged?.Invoke(option.IsChecked == true);
    }
}
