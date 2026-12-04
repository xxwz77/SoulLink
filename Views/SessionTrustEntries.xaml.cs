using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public enum SessionTrustSurface { Home, Remote, Console, Updates, Automation, QuickActions }

public partial class SessionTrustEntries : UserControl
{
    private sealed record Row(DesktopSessionTrustGrant Grant)
    {
        public string Caption => $"{Grant.DeviceName} · {Grant.Label}";
        public string Detail => (Grant.Access == "view" ? "仅观看" : "完全访问") +
            (Grant.IsExpired ? " · 已到期" : Grant.Paused ? " · 已暂停" : Grant.Online ? " · 在线" : " · 离线");
        public bool CanOpen => Grant.CanOpen;
        public string AccessibleName => $"授信用户，{Grant.Owner}，{Caption}，{Detail}";
    }

    private bool _active;
    private object? _account;
    private CancellationTokenSource? _refresh;
    public SessionTrustSurface Surface { get; set; }

    public SessionTrustEntries()
    {
        InitializeComponent();
        Unloaded += (_, _) => SetActive(false);
    }

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active)
        {
            RemoteLink.Changed += AccountChanged;
            RemoteLink.DesktopSessionTrustChanged += TrustChanged;
            Refresh();
        }
        else
        {
            RemoteLink.Changed -= AccountChanged;
            RemoteLink.DesktopSessionTrustChanged -= TrustChanged;
            _refresh?.Cancel();
            _account = null;
            ShowRows([]);
        }
    }

    private void AccountChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_active && !ReferenceEquals(_account, RemoteLink.DesktopPluginSession)) Refresh();
        });
    }

    private void TrustChanged()
    {
        if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(Refresh);
    }

    internal void Refresh()
    {
        if (!_active) return;
        _refresh?.Cancel();
        var account = RemoteLink.DesktopPluginSession;
        if (!ReferenceEquals(_account, account)) ShowRows([]);
        _account = account;
        if (account != null) _ = RefreshAsync(account);
    }

    private async Task RefreshAsync(object account)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(RemoteLink.DesktopPluginAccountLifetime);
        request.CancelAfter(TimeSpan.FromSeconds(10));
        _refresh = request;
        try
        {
            var state = await RemoteLink.DesktopSessionTrustListAsync(request.Token);
            if (_active && _refresh == request && ReferenceEquals(RemoteLink.DesktopPluginSession, account))
                RenderState(state);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_active && _refresh == request && ReferenceEquals(RemoteLink.DesktopPluginSession, account)) ShowRows([]);
        }
        finally
        {
            if (_refresh == request) _refresh = null;
        }
    }

    private void ShowRows(Row[] rows)
    {
        GrantEntries.ItemsSource = rows;
        Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderState(DesktopSessionTrustList state) => ShowRows(state.ShowGranted
        ? (state.Incoming ?? []).Where(grant => RemoteLink.IsIdentifier(grant.Id) && (grant.Access is "view" or "full") &&
            !string.IsNullOrWhiteSpace(grant.Owner) && ShowsOnSurface(state.PlacementFor(grant.Owner)))
            .Select(grant => new Row(grant)).ToArray()
        : []);

    private bool ShowsOnSurface(DesktopSessionTrustPlacement placement) => Surface switch
    {
        SessionTrustSurface.Home => placement.Home,
        SessionTrustSurface.Remote => placement.Remote,
        SessionTrustSurface.Console => placement.Console,
        SessionTrustSurface.Updates => placement.Updates,
        SessionTrustSurface.Automation => placement.Automation,
        SessionTrustSurface.QuickActions => placement.QuickActions,
        _ => false
    };

    private void OpenGrant_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !ReferenceEquals(_account, RemoteLink.DesktopPluginSession) ||
            sender is not Button { DataContext: Row { CanOpen: true } row }) return;
        string? workbenchKind = row.Grant.Access == "full" ? Surface switch
        {
            SessionTrustSurface.Automation => "automation",
            SessionTrustSurface.QuickActions => "action",
            _ => null
        } : null;
        OpenViewer(row.Grant, workbenchKind);
    }

    internal static void OpenViewer(DesktopSessionTrustGrant grant, string? workbenchKind = null)
    {
        if (!grant.CanOpen || !RemoteLink.IsIdentifier(grant.Id) || RemoteLink.DesktopPluginSession == null ||
            !Uri.TryCreate(RemoteLink.State.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0) return;
        string fragment = "/trust/" + grant.Id;
        if (grant.Access == "full" && workbenchKind is "automation" or "action") fragment += "/workbench/" + workbenchKind;
        var portal = new UriBuilder(new Uri(endpoint, "/api/remote/browser/")) { Fragment = fragment }.Uri;
        try { using var browser = Process.Start(new ProcessStartInfo(portal.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            App.AppendErrorLog("BgiTrust.OpenViewer", ex);
        }
    }
}
