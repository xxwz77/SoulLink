using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record BgiJsAccount(object Identity, string Key, CancellationToken Lifetime);

internal static partial class RemoteLink
{
    private static readonly HttpClient BgiJsTransfer = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static BgiJsAccount? GetBgiJsAccount()
    {
        lock (Sync)
        {
            if (_activeAccount is not { } account) return null;
            string key = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{account.Endpoint.AbsoluteUri}\n{account.BindingName}")));
            return new(account, key, account.Lifetime.Token);
        }
    }

    internal static async Task<HttpResponseMessage> OpenBgiJsAsync(BgiJsAccount session, HttpMethod method,
        string route, Stream? archive, CancellationToken cancellationToken)
    {
        ActiveAccount account;
        lock (Sync)
        {
            if (_activeAccount is not { } active || !ReferenceEquals(active, session.Identity))
                throw new OperationCanceledException("SoulLink 账号已切换。");
            account = active;
        }
        using var request = CreateCloudRequest(account.Endpoint, "bgi-js/" + route, method, account.Token);
        request.Headers.Add("X-SoulLink-BgiJs-64MB", "1");
        if (archive != null)
        {
            request.Content = new StreamContent(archive);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        }
        var response = await BgiJsTransfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                ExpireAccount(account);
                throw new InvalidOperationException("SoulLink 登录已失效，请重新登录。");
            }
            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                throw new InvalidOperationException("脚本 ZIP 上传不能超过 64 MB。");
            string? message = await ReadBgiJsErrorAsync(response.Content, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(message ?? (response.StatusCode == HttpStatusCode.NotFound
                ? "当前 SoulLink 服务器没有提供 BGI JS 仓库或该版本。"
                : $"BGI JS 仓库请求失败（HTTP {(int)response.StatusCode}）。"));
        }
    }

    private static async Task<string?> ReadBgiJsErrorAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 4096) return null;
        try
        {
            using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var bytes = new byte[1024];
            int n;
            while ((n = await source.ReadAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + n > 4096) return null;
                buffer.Write(bytes, 0, n);
            }
            using var doc = JsonDocument.Parse(buffer.ToArray());
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 and <= 300 } text ? text : null;
        }
        catch (JsonException) { return null; }
    }
}
