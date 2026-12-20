using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins;

public sealed class TrustedBgiPlugin : IDesktopSidebarModule
{
    private readonly object _gate = new();
    private CancellationTokenSource? _lifetime;
    private IDisposable? _tick;
    private Task _work = Task.CompletedTask;
    private Task _presence = Task.CompletedTask;
    private string _device = "";
    private string? _lastPresence;
    private object? _session;
    public string Id => BgiTrust.ModuleId;

    public void Start()
    {
        lock (_gate)
        {
            if (_lifetime != null) return;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(RemoteLink.DesktopPluginAccountLifetime);
            _session = RemoteLink.DesktopPluginSession;
            _device = RemoteLink.BgiTrustDevice;
            _presence = SetPresenceAsync(true, _lifetime.Token);
            _tick = TickHub.RegisterBackground(Id, 45, () =>
            {
                lock (_gate)
                {
                    if (_lifetime is not { IsCancellationRequested: false } life) return;
                    if (_work.IsCompleted) _work = BgiTrust.ReceiveAsync(life.Token);
                    else if (_presence.IsCompleted) _presence = SetPresenceAsync(true, life.Token);
                }
            });
        }
    }
    public async Task StopAsync()
    {
        CancellationTokenSource? life;
        Task pending;
        lock (_gate)
        {
            life = _lifetime;
            _lifetime = null;
            _tick?.Dispose();
            _tick = null;
            pending = Task.WhenAll(_work, _presence);
        }
        if (life == null) return;
        using (life)
        {
            await life.CancelAsync().ConfigureAwait(false);
            await pending.ConfigureAwait(false);
            await SetPresenceAsync(false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task SetPresenceAsync(bool online, CancellationToken token)
    {
        if (!RemoteLink.IsIdentifier(_device) || !ReferenceEquals(_session, RemoteLink.DesktopPluginSession)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await RemoteLink.TrustRequestAsync((online ? "pulse/" : "offline/") + _device, new { }, timeout.Token)
                .ConfigureAwait(false);
            Record("ok");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { Record("timeout"); }
        catch (Exception ex) { Record("failed reason=" + ex.GetType().Name); }

        void Record(string result)
        {
            string status = $"operation=presence online={online} result={result}";
            if (Interlocked.Exchange(ref _lastPresence, status) != status) ApplicationLog.Write(Id, status);
        }
    }

    public FrameworkElement CreateLobbyView() => new BgiTrustPage();

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is BgiTrustPage page) page.SetActive(active);
    }
}
