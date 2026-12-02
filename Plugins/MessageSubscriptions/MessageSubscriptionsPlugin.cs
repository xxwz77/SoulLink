using System;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins;

public sealed class MessageSubscriptionsPlugin : ISoulLinkDesktopPlugin
{
    private IDisposable _subscription;
    public string Id => MessageSubscriptions.ModuleId;
    public void Start() => _subscription ??= MessageSubscriptions.Start();
    public Task StopAsync()
    {
        _subscription?.Dispose();
        _subscription = null;
        return Task.CompletedTask;
    }
    public FrameworkElement CreateLobbyView() => new MessageSubscriptionsView();
    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is MessageSubscriptionsView content) content.SetActive(active);
    }
}
