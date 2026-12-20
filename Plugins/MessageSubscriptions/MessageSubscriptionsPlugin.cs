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
    public void Start()
    {
        if (_subscription != null) return;
        try
        {
            _subscription = MessageSubscriptions.Start();
            ApplicationLog.Write("app", "module=message-subscriptions operation=subscribe result=attached");
        }
        catch (Exception error)
        {
            ApplicationLog.Write("app", $"module=message-subscriptions operation=subscribe result=failed error={error.GetType().Name}");
            throw;
        }
    }
    public Task StopAsync()
    {
        if (_subscription == null) return Task.CompletedTask;
        try
        {
            _subscription.Dispose();
            _subscription = null;
            ApplicationLog.Write("app", "module=message-subscriptions operation=subscribe result=detached");
        }
        catch (Exception error)
        {
            ApplicationLog.Write("app", $"module=message-subscriptions operation=unsubscribe result=failed error={error.GetType().Name}");
            throw;
        }
        return Task.CompletedTask;
    }
    public FrameworkElement CreateLobbyView() => new MessageSubscriptionsView();
    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is MessageSubscriptionsView content) content.SetActive(active);
    }
}
