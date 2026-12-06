using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Dedicated TLS endpoint on the selected LAN interface. One bounded HTTP/1.1 request per connection.
internal sealed class LanAgentListener : IDisposable
{
    private const int MaxHeader = 8192, MaxBody = 128 * 1024;
    private readonly TcpListener socket;
    private readonly X509Certificate2 certificate;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim slots = new(64);
    private readonly Task acceptLoop;
    internal IPEndPoint Endpoint { get; }
    internal string Pin { get; }

    internal LanAgentListener(IPEndPoint endpoint, X509Certificate2 cert)
    {
        Endpoint = endpoint;
        Pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        certificate = cert;
        socket = new TcpListener(endpoint) { ExclusiveAddressUse = true };
        socket.Start(64);
        acceptLoop = AcceptAsync();
    }

    internal static bool IsLanAddress(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] is 10 or 127 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31
            || b[0] == 169 && b[1] == 254;
    }

    private async Task AcceptAsync()
    {
        var token = lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await socket.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (client.Client.RemoteEndPoint is not IPEndPoint peer || !IsLanAddress(peer.Address))
                {
                    client.Dispose();
                    continue;
                }
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                _ = ServeAsync(client, token);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested || ex is SocketException)
        {
            if (!token.IsCancellationRequested) LogBus.Warn("局域网代理监听中断", ex.Message);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stopping)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var ct = deadline.Token;
        try
        {
            using (client)
            using (var tls = new SslStream(client.GetStream()))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, ct).ConfigureAwait(false);
                try { await HandleAsync(tls, deadline).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or JsonException)
                { await ReplyAsync(tls, 400, new { error = "请求格式有误" }, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { await ReplyAsync(tls, 503, new { error = "写入未确认，请按已保存的位置重试" }, ct).ConfigureAwait(false); }
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { LogBus.Warn("局域网代理请求失败", ex.GetType().Name); }
        finally { slots.Release(); }
    }

    private static async Task HandleAsync(SslStream tls, CancellationTokenSource deadline)
    {
        var ct = deadline.Token;
        byte[] buffer = new byte[MaxHeader];
        int length = 0, end = -1;
        while (end < 0 && length < MaxHeader)
        {
            int n = await tls.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (n == 0) return;
            int start = Math.Max(0, length - 3);
            length += n;
            int boundary = buffer.AsSpan(start, length - start).IndexOf("\r\n\r\n"u8);
            if (boundary >= 0) end = start + boundary;
        }
        if (end < 0) throw new InvalidDataException();
        string[] lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        string[] request = lines[0].Split(' ');
        if (request.Length != 3 || request[2] != "HTTP/1.1" || !request[1].StartsWith("/v1/", StringComparison.Ordinal) ||
            !Uri.TryCreate("https://localhost" + request[1], UriKind.Absolute, out var uri)) throw new InvalidDataException();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.AsSpan(1))
        {
            int split = line.IndexOf(':');
            if (split <= 0 || !headers.TryAdd(line[..split], line[(split + 1)..].Trim())) throw new InvalidDataException();
        }
        string auth = headers.GetValueOrDefault("Authorization") ?? "";
        string token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : "";
        var account = LanAgentHost.Authenticate(headers.GetValueOrDefault("X-SoulLink-Account") ?? "", token);
        if (account == null) { await ReplyAsync(tls, 401, new { error = "配对无效" }, ct); return; }
        if (headers.ContainsKey("Transfer-Encoding")) throw new InvalidDataException();
        int count = 0;
        if (headers.TryGetValue("Content-Length", out var value) && (!int.TryParse(value, out count) || count is < 0 or > MaxBody))
            throw new InvalidDataException();
        int buffered = length - end - 4;
        if (buffered > count) throw new InvalidDataException();
        var body = new byte[count];
        Buffer.BlockCopy(buffer, end + 4, body, 0, buffered);
        await tls.ReadExactlyAsync(body.AsMemory(buffered), ct).ConfigureAwait(false);
        if (LanAgentHost.Authenticate(account.Id, token) == null) { await ReplyAsync(tls, 401, new { }, ct); return; }
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        string file = query["file"] ?? "", source = query["source"] ?? "";
        object result;
        switch (request[0], uri.AbsolutePath)
        {
            case ("GET", "/v1/check"):
                if (!LanAgentHost.NoteCheck(account, token))
                {
                    await ReplyAsync(tls, 401, new { error = "配对无效" }, ct).ConfigureAwait(false);
                    return;
                }
                result = new { status = "paired", accountId = account.Id };
                break;
            case ("GET", "/v1/poll"):
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                result = await LanAgentHost.PollAsync(account, token, ct,
                    headers.GetValueOrDefault("X-SoulLink-Capabilities") == RdpSessionOperation.SelfLogoffCapability,
                    headers.GetValueOrDefault(SoulLink.Relay.SessionProgramLaunch.BgiForegroundCapabilityHeader) == "1").ConfigureAwait(false);
                break;
            case ("POST", "/v1/authorize-logoff"):
                if (count != 0 || !Guid.TryParseExact(query["id"], "N", out var commandId)) throw new InvalidDataException();
                result = new { authorized = LanAgentHost.AuthorizeSelfLogoff(account, token, commandId.ToString("N")) };
                break;
            case ("GET", "/v1/cursor"):
                result = new { offset = LanAgentLogs.ReadOffset(account.Id, file, source) };
                break;
            case ("POST", "/v1/log"):
                if (!long.TryParse(query["offset"], out long offset) || offset < 0 ||
                    !int.TryParse(query["utcOffsetMinutes"], out int zone) || zone is < -840 or > 840) throw new InvalidDataException();
                result = new { offset = await LanAgentLogs.AppendAsync(account.Id, file, source, offset, zone, body, ct).ConfigureAwait(false) };
                break;
            case ("POST", "/v1/result"):
                if (count > 8192) throw new InvalidDataException();
                using (var json = JsonDocument.Parse(body))
                {
                    var row = json.RootElement;
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                        !row.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                        !row.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                    result = new { accepted = LanAgentHost.ReceiveResult(account, token, id.GetString()!, ok.GetBoolean(), msg.GetString()!) };
                }
                break;
            default: await ReplyAsync(tls, 404, new { }, ct); return;
        }
        await ReplyAsync(tls, 200, result, ct).ConfigureAwait(false);
    }

    private static async Task ReplyAsync(Stream stream, int code, object value, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        string status = ((HttpStatusCode)code).ToString();
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {status}\r\nContent-Type: application/json\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        socket.Stop();
        _ = acceptLoop.ContinueWith(_ => { certificate.Dispose(); lifetime.Dispose(); }, TaskScheduler.Default);
    }
}
