using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class CloudUpdater
{
    private sealed record ReleaseAnnouncement(string? Type, string? Version);

    private sealed class ReleaseListener(Uri endpoint, bool experimental)
    {
        internal readonly Uri Endpoint = endpoint;
        internal readonly bool Experimental = experimental;
        internal readonly CancellationTokenSource Lifetime = new();

        internal void Stop()
        {
            try { Lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static readonly Lock ReleaseListenerGate = new();
    private static readonly TimeSpan ReleaseIdleTimeout = TimeSpan.FromSeconds(50);
    private static bool _releaseNotificationsStarted;
    private static ReleaseListener? _releaseListener;
    private static ReleaseListener? _experimentalListener;

    internal static event Action<Uri, Version>? ReleaseAnnounced;

    internal static void StartReleaseNotifications()
    {
        lock (ReleaseListenerGate)
        {
            if (_releaseNotificationsStarted) return;
            _releaseNotificationsStarted = true;
            RemoteLink.UpdateEndpointChanged += RefreshReleaseNotifications;
            DesktopPlugins.Changed += RefreshReleaseNotifications;
        }
        RefreshReleaseNotifications();
    }

    internal static void StopReleaseNotifications()
    {
        lock (ReleaseListenerGate)
        {
            _releaseNotificationsStarted = false;
            RemoteLink.UpdateEndpointChanged -= RefreshReleaseNotifications;
            DesktopPlugins.Changed -= RefreshReleaseNotifications;
            _releaseListener?.Stop();
            _experimentalListener?.Stop();
            _releaseListener = null;
            _experimentalListener = null;
        }
    }

    private static void RefreshReleaseNotifications()
    {
        lock (ReleaseListenerGate)
        {
            if (!_releaseNotificationsStarted) return;
            var endpoint = ConfiguredUpdateEndpoint;
            _releaseListener = RefreshListener(_releaseListener, endpoint, experimental: false);
            _experimentalListener = RefreshListener(_experimentalListener, IncludesExperimentalUpdates ? endpoint : null, experimental: true);
        }
    }

    private static ReleaseListener? RefreshListener(ReleaseListener? current, Uri? endpoint, bool experimental)
    {
        if (current?.Endpoint == endpoint) return current;
        current?.Stop();
        if (endpoint == null) return null;
        var listener = new ReleaseListener(endpoint, experimental);
        _ = Task.Run(() => ListenForReleasesAsync(listener));
        return listener;
    }

    private static async Task ListenForReleasesAsync(ReleaseListener listener)
    {
        using var lifetime = listener.Lifetime;
        var ct = lifetime.Token;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    new Uri(listener.Endpoint, ServerFeedPath(listener.Experimental) + "/events"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                using var response = await UpdateServer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
                    throw new InvalidDataException("发布通知格式无效。");
                deadline.CancelAfter(ReleaseIdleTimeout);
                using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var lines = new RemoteLink.EventLines(stream);
                while (!ct.IsCancellationRequested)
                {
                    deadline.CancelAfter(ReleaseIdleTimeout);
                    byte[]? line = await lines.ReadAsync(deadline.Token).ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    var notice = JsonSerializer.Deserialize<ReleaseAnnouncement>(line, ServerJson);
                    if (notice?.Type == "heartbeat") failures = 0;
                    if (notice?.Type != "release" || notice.Version == null || !TryVersion(notice.Version, out var version))
                        continue;
                    failures = 0;
                    if (version > Version.Parse(CurrentVersion) && !ct.IsCancellationRequested &&
                        (!(listener.Experimental || version.Build > 0) || IncludesExperimentalUpdates))
                        ReleaseAnnounced?.Invoke(listener.Endpoint, version);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                // Reconnect the event stream with a backoff. It supplies the latest version when it reconnects.
            }
            try
            {
                int seconds = Math.Min(60, 1 << Math.Min(failures++, 6));
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }
}
