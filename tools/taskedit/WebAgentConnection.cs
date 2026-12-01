using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.TaskEdit;

internal sealed class WebAgentConnection
{
    internal static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        MaxResponseDrainSize = 0
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 16 * 1024
    };

    private readonly Uri _baseUrl;
    private readonly string _token;

    internal WebAgentConnection(int port, string token)
    {
        _baseUrl = new Uri(FormattableString.Invariant($"http://127.0.0.1:{port}/"));
        _token = token;
    }

    internal HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        if (!string.IsNullOrEmpty(_token))
            request.Headers.Add("X-SoulLink-Token", _token);
        return request;
    }

    internal async Task<(int Status, JsonDocument Info)> ReadInfoAsync(CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, "api/info");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        return ((int)response.StatusCode, response.IsSuccessStatusCode
            ? JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false))
            : null);
    }

    internal async Task RequestIdrAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = CreateRequest(HttpMethod.Post, "api/idr");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }

    internal static bool MatchesAccount(JsonElement info, string accountId) =>
        info.ValueKind == JsonValueKind.Object &&
        info.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.String &&
        string.Equals(account.GetString(), accountId, StringComparison.OrdinalIgnoreCase);

    internal static int StreamVersion(JsonElement info) =>
        info.TryGetProperty("streamVersion", out var version) && version.ValueKind == JsonValueKind.Number &&
        version.TryGetInt32(out int protocol) && protocol >= 2 ? 2 : 1;
}
