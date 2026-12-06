using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;
using SoulLink.Relay;

namespace SoulLink.Agent;

internal sealed record LanAgentCommand(string Id, string Action, string Exe, string Arguments, string RdpHost, string WindowsUser);
internal sealed record LanAgentResult(string Id, bool Ok, string Message);

internal sealed class LanAgentConnection : IDisposable
{
    private sealed record PollResponse(LanAgentCommand Command);
    private sealed record Cursor(long Offset);
    private sealed record CheckResponse(string AccountId, string Status);
    private sealed record LogoffAuthorization(bool Authorized);

    private readonly HttpClient _client;

    internal LanAgentConnection(LanAgentConfiguration config, Action<bool> certificateChecked = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            MaxResponseHeadersLength = 16,
            UseCookies = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            {
                bool valid = request.RequestUri?.Scheme == Uri.UriSchemeHttps && request.RequestUri.Authority.Equals(config.Server.Authority,
                    StringComparison.OrdinalIgnoreCase) && certificate != null
                && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                && DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime()
                && CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), config.CertificatePin);
                certificateChecked?.Invoke(valid);
                return valid;
            }
        };
        _client = new HttpClient(handler)
        {
            BaseAddress = config.Server,
            MaxResponseContentBufferSize = 16384,
            Timeout = TimeSpan.FromSeconds(25)
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
        _client.DefaultRequestHeaders.Add("X-SoulLink-Account", config.AccountId);
    }

    internal async Task<LanAgentCommand> PollAsync(CancellationToken ct, bool supportsSelfLogoff = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/poll");
        if (supportsSelfLogoff) request.Headers.Add("X-SoulLink-Capabilities", RdpSessionOperation.SelfLogoffCapability);
        request.Headers.Add(SessionProgramLaunch.BgiForegroundCapabilityHeader, "1");
        using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
        return (await ReadAsync<PollResponse>(response, ct).ConfigureAwait(false)).Command;
    }

    internal async Task<bool> AuthorizeLogoffAsync(Guid id, CancellationToken ct)
    {
        using var response = await _client.PostAsync("v1/authorize-logoff?id=" + id.ToString("N"), null, ct).ConfigureAwait(false);
        return (await ReadAsync<LogoffAuthorization>(response, ct).ConfigureAwait(false)).Authorized;
    }

    internal async Task CheckAsync(string accountId, CancellationToken ct)
    {
        using var response = await _client.GetAsync("v1/check", ct).ConfigureAwait(false);
        var result = await ReadAsync<CheckResponse>(response, ct).ConfigureAwait(false);
        if (result.Status != "paired" || result.AccountId != accountId)
            throw new InvalidDataException("A 端返回的配对账号或状态不符。");
    }

    internal async Task<long> GetCursorAsync(string name, string source, CancellationToken ct)
    {
        using var response = await _client.GetAsync("v1/cursor?" + FileQuery(name, source), ct).ConfigureAwait(false);
        return (await ReadAsync<Cursor>(response, ct).ConfigureAwait(false)).Offset;
    }

    internal async Task<long> UploadAsync(string name, string source, long offset, int utcOffsetMinutes,
        byte[] bytes, int count, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes, 0, count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        string query = FormattableString.Invariant($"{FileQuery(name, source)}&offset={offset}&utcOffsetMinutes={utcOffsetMinutes}");
        using var response = await _client.PostAsync("v1/log?" + query, content, ct).ConfigureAwait(false);
        return (await ReadAsync<Cursor>(response, ct).ConfigureAwait(false)).Offset;
    }

    internal async Task ReportAsync(LanAgentResult result, CancellationToken ct)
    {
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(result, LanAgentConfiguration.Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _client.PostAsync("v1/result", content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static string FileQuery(string name, string source) => $"file={Uri.EscapeDataString(name)}&source={source}";

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : class
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(LanAgentConfiguration.Json, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("A 端返回了空的响应。");
    }

    public void Dispose() => _client.Dispose();
}
