using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.RemoteClient;

internal sealed record RemoteDevice(string Id, string Name, bool Online);
internal sealed class RemoteLoginException(string message) : InvalidOperationException(message);

internal sealed record RemoteSession(string DeviceId, string AccountId, int SessionId, string Label, string User,
    bool Online, bool CanLive, bool CanControl)
{
    internal string Id => AccountId;
}
internal sealed record RemoteCursor(double X, double Y, bool Visible);

internal sealed class RemoteConnections : IDisposable
{
    private enum Route { Lan, Tunnel, Account }

    // Windows remote-protocol level, independent of the standalone application's own version.
    internal const string RemoteProtocolVersion = "5.8.0";
    private const string LocalDeviceId = "selected-desktop";
    private const string AgentTokenHeader = "X-SoulLink-Token";
    private const string RouteStreamHeader = "X-SoulLink-Web-Stream";
    private const string RouteSessionHeader = "X-SoulLink-Web-Session";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InputTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(35);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record LegacyTarget(Uri Origin, string Token, int Pid);
    private sealed record SessionRoute(RemoteSession Session, int LegacyPort)
    {
        internal LegacyTarget? Legacy { get; set; }
    }

    private readonly Uri _endpoint;
    private readonly Route _route;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, RemoteDevice> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<RemoteSession, SessionRoute> _sessions = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource _selected = new();
    private string? _deviceId;
    private string? _desktopId;
    private string? _cookie;
    private string? _bearer;
    private string? _directToken;
    private bool _canLive;
    private bool _canControl;
    private bool _disposed;

    private RemoteConnections(Route route, Uri endpoint)
    {
        _route = route;
        _endpoint = endpoint;
    }

    internal static async Task<RemoteConnections> OpenAsync(string route, string endpoint, string username,
        string password, CancellationToken cancellationToken)
    {
        var selectedRoute = route.Trim().ToLowerInvariant() switch
        {
            "lan" or "内网" or "局域网" => Route.Lan,
            "tunnel" or "自配穿透" or "穿透" => Route.Tunnel,
            "account" or "remote" or "relay" or "soullink" or "soullink账号" or "账号" => Route.Account,
            _ => throw new ArgumentException("请选择内网、自配穿透或 SoulLink 账号连接。", nameof(route))
        };
        if (ParseEndpoint(endpoint, selectedRoute == Route.Account) is not { } target)
            throw new ArgumentException("请输入有效的 HTTP 或 HTTPS 地址。SoulLink 账号连接需要 HTTPS。", nameof(endpoint));

        var connection = new RemoteConnections(selectedRoute, target.AbsoluteUri.EndsWith('/')
            ? target : new Uri(target.AbsoluteUri + "/"));
        try
        {
            await connection.LoginAsync(username, password, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static Uri? ParseEndpoint(string endpoint, bool requiresHttps)
        => Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var target) &&
            target.Scheme is "http" or "https" && target.UserInfo.Length == 0 &&
            target.Query.Length == 0 && target.Fragment.Length == 0 && target.Host.Length > 0 &&
            (!requiresHttps || target.Scheme == Uri.UriSchemeHttps) ? target : null;

    private async Task LoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        using var deadline = WithTimeout(cancellationToken, CommandTimeout);
        if (_route == Route.Account)
        {
            using var request = CreateRequest(HttpMethod.Post, "api/remote/login");
            request.Content = JsonContent.Create(new { username, password }, options: Json);
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new RemoteLoginException("请核对 SoulLink 账号、密码和账号状态。");
            using var reply = await ReadJsonAsync(response, deadline.Token).ConfigureAwait(false);
            string? token = Text(reply.RootElement, "token");
            if (!Flag(reply.RootElement, "ok") || !IsCredential(token))
                throw new RemoteLoginException("请核对 SoulLink 账号、密码和账号状态。");
            _bearer = token;
            _canLive = OptionalFlag(reply.RootElement, "canLive") ?? Flag(reply.RootElement, "vip");
            _canControl = Flag(reply.RootElement, "canControl");
        }
        else
        {
            using var request = CreateRequest(HttpMethod.Post, "taskedit/login");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["pw"] = password });
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new RemoteLoginException(password.Length == 0 ? "请填写电脑端设置的网页远控口令。"
                    : "网页远控登录失败，请核对地址和网页远控口令。");
            using var reply = await ReadJsonAsync(response, deadline.Token).ConfigureAwait(false);
            _cookie = ReadSessionCookie(response);
            if (!Flag(reply.RootElement, "ok") || _cookie == null)
                throw new RemoteLoginException(password.Length == 0 ? "请填写电脑端设置的网页远控口令。"
                    : "未取得电脑网页远控的登录会话，请核对口令。");
        }
    }

    internal async Task<IReadOnlyList<RemoteDevice>> DevicesAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RemoteDevice[] result;
        if (_route == Route.Account)
        {
            using var deadline = WithTimeout(cancellationToken, CommandTimeout);
            using var request = CreateRequest(HttpMethod.Get, "api/remote/devices");
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            using var reply = await ReadJsonAsync(response, deadline.Token).ConfigureAwait(false);
            result = Array(reply.RootElement, "devices")
                .Select(row => (Row: row, Id: Text(row, "id")))
                .Where(row => IsDeviceId(row.Id))
                .GroupBy(row => row.Id!, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
                .Select(row => new RemoteDevice(row.Id!, Caption(Text(row.Row, "name"), row.Id!),
                    Flag(row.Row, "online")))
                .ToArray();
        }
        else
        {
            result = [new RemoteDevice(LocalDeviceId, _endpoint.Authority, true)];
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _devices.Clear();
            foreach (var device in result) _devices.Add(device.Id, device);
            if (_deviceId != null && (!_devices.TryGetValue(_deviceId, out var current) || !current.Online))
                ReplaceSelection(null);
        }
        return result;
    }

    internal async Task<IReadOnlyList<RemoteSession>> SessionsAsync(RemoteDevice device, CancellationToken cancellationToken)
    {
        CancellationToken selection;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_devices.TryGetValue(device.Id, out var issued) || !issued.Online)
                throw new InvalidOperationException("电脑离线，或设备列表已更新。");
            ReplaceSelection(issued.Id);
            selection = _selected.Token;
        }

        using var deadline = WithTimeout(cancellationToken, CommandTimeout, selection);
        using var request = CreateRequest(HttpMethod.Get, _route == Route.Account
            ? RelayPath(device.Id, "api/sessions") : "api/sessions");
        using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        using var reply = await ReadJsonAsync(response, deadline.Token).ConfigureAwait(false);
        var root = reply.RootElement;
        string? replyDevice = Text(root, "deviceId");
        if (_route == Route.Account && !string.IsNullOrEmpty(replyDevice) &&
            !string.Equals(replyDevice, device.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("远程服务返回的会话属于另一台电脑。");

        var candidates = Array(root, "sessions").Select(row => ParseSession(row, device.Id))
            .OfType<SessionRoute>().ToArray();
        var ambiguous = candidates.Where(row => row.Session.SessionId > 0)
            .GroupBy(row => row.Session.SessionId).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        var sessions = candidates.Where(row => !ambiguous.Contains(row.Session.SessionId))
            .GroupBy(row => row.Session.AccountId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            selection.ThrowIfCancellationRequested();
            if (_route != Route.Account && IsDeviceId(replyDevice))
            {
                if (_desktopId != null && !string.Equals(_desktopId, replyDevice, StringComparison.Ordinal))
                    throw new InvalidOperationException("此地址返回了不同的电脑，请重新连接确认目标。");
                _desktopId = replyDevice;
            }
            _directToken = _route == Route.Lan ? Text(root, "directToken") : null;
            foreach (var row in sessions) _sessions.Add(row.Session, row);
        }
        return sessions.Select(row => row.Session).ToArray();
    }

    internal async Task<HttpResponseMessage> StreamAsync(RemoteSession session, CancellationToken cancellationToken)
    {
        var (current, selection, token) = GetSession(session, input: false);
        using var deadline = WithTimeout(cancellationToken, FirstFrameTimeout, selection);
        HttpResponseMessage response;
        LegacyTarget? openedLegacy = null;
        if (_route == Route.Account)
        {
            using var request = StreamRequest(RelayPath(session.DeviceId, $"stream?sessionId={session.SessionId}"));
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
        }
        else
        {
            using var request = WebRequest(session, "stream?v=2", HttpMethod.Get);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("video/h264"));
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && _route == Route.Lan)
            {
                using var missing = response;
                if (await LegacyGatewayMissingAsync(missing, deadline.Token).ConfigureAwait(false))
                {
                    var target = await ResolveLegacyAsync(current, token, deadline.Token).ConfigureAwait(false);
                    using var direct = LegacyRequest(target, "stream?v=2", HttpMethod.Get);
                    response = await _http.SendAsync(direct, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                        .ConfigureAwait(false);
                    openedLegacy = target;
                }
            }
        }
        if (!response.IsSuccessStatusCode ||
            response.Content.Headers.ContentType?.MediaType is not ("video/h264" or "application/octet-stream") ||
            selection.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            var status = response.StatusCode;
            response.Dispose();
            selection.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            throw new HttpRequestException($"无法打开当前会话的视频流（HTTP {(int)status}）。");
        }
        lock (_gate)
        {
            if (selection.IsCancellationRequested || !_sessions.ContainsKey(session))
            {
                response.Dispose();
                throw new OperationCanceledException("所选会话已变更。", selection);
            }
            current.Legacy = openedLegacy;
        }
        return response;
    }

    internal async Task<RemoteCursor?> SendInputAsync(RemoteSession session, string json, CancellationToken cancellationToken)
    {
        var (current, selection, _) = GetSession(session, input: true);
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > 16 * 1024)
            throw new ArgumentException("远控指令为空或超出大小限制。", nameof(json));
        using var action = JsonDocument.Parse(json);
        if (action.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("远控指令格式无效。", nameof(json));

        using var deadline = WithTimeout(cancellationToken, InputTimeout, selection);
        using var request = _route == Route.Account
            ? CreateRequest(HttpMethod.Post, RelayPath(session.DeviceId, $"stream/input?sessionId={session.SessionId}"))
            : current.Legacy is { } legacy
                ? LegacyRequest(await VerifyLegacyAsync(current, legacy, deadline.Token).ConfigureAwait(false), "api/input", HttpMethod.Post)
                : WebRequest(session, "input", HttpMethod.Post);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        using var reply = await ReadJsonAsync(response, deadline.Token).ConfigureAwait(false);
        if (!Flag(reply.RootElement, "ok"))
            throw new InvalidOperationException("电脑端未执行当前会话的远控指令。");
        if (!reply.RootElement.TryGetProperty("cursor", out var cursor) || cursor.ValueKind != JsonValueKind.Object ||
            !cursor.TryGetProperty("nx", out var x) || !x.TryGetDouble(out double nx) ||
            !cursor.TryGetProperty("ny", out var y) || !y.TryGetDouble(out double ny) ||
            !double.IsFinite(nx) || !double.IsFinite(ny)) return null;
        return new RemoteCursor(Math.Clamp(nx, 0, 1), Math.Clamp(ny, 0, 1), Flag(cursor, "visible"));
    }

    private SessionRoute? ParseSession(JsonElement row, string device)
    {
        string? account = Text(row, "id");
        if (!IsAccountId(account)) return null;
        string user = Text(row, "user") ?? "";
        int id = Number(row, "sessionId");
        bool online = Flag(row, "online");
        int port = Number(row, "directPort");
        bool enabled = OptionalFlag(row, "remoteControlEnabled") ?? port > 0;
        bool canLive = online && id > 0 && (_route == Route.Account
            ? _canLive && Flag(row, "videoEnabled") : enabled);
        bool canControl = canLive && enabled && (_route != Route.Account || _canControl);
        return new SessionRoute(new RemoteSession(device, account!, id, Caption(Text(row, "label"),
            Caption(user, account!)), user, online, canLive, canControl), port);
    }

    private (SessionRoute Route, CancellationToken Selection, string? Token) GetSession(RemoteSession session, bool input)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(session, out var current))
                throw new InvalidOperationException("所选会话已变更，请刷新后重试。");
            if (input ? !session.CanControl : !session.CanLive)
                throw new InvalidOperationException(input ? "当前会话未授权远控输入。" : "当前会话未开放视频。");
            return (current, _selected.Token, _directToken);
        }
    }

    private async Task<LegacyTarget> ResolveLegacyAsync(SessionRoute route, string? token, CancellationToken ct)
    {
        // Legacy agents share the LAN computer's literal address and use a reserved adjacent port.
        // Never forward a cookie, cloud bearer, or web password to a tunnel's secondary ports.
        if (_route != Route.Lan || _endpoint.Scheme != Uri.UriSchemeHttp || _endpoint.AbsolutePath != "/" ||
            !IPAddress.TryParse(_endpoint.IdnHost, out var address) || !IsPrivateAddress(address) ||
            route.LegacyPort is < 1024 or > 65535 || route.LegacyPort - _endpoint.Port is < 1 or > 61 ||
            string.IsNullOrWhiteSpace(token) || token.Length > 512 || token.Any(char.IsControl))
            throw new InvalidOperationException("电脑端需要支持同源网页远控的视频入口。");

        var origin = new UriBuilder(_endpoint) { Port = route.LegacyPort }.Uri;
        return await VerifyLegacyAsync(route, new LegacyTarget(origin, token, 0), ct).ConfigureAwait(false);
    }

    private async Task<LegacyTarget> VerifyLegacyAsync(SessionRoute route, LegacyTarget target, CancellationToken ct)
    {
        using var request = LegacyRequest(target, "api/info", HttpMethod.Get);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        using var reply = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        var info = reply.RootElement;
        int pid = Number(info, "pid");
        if (!Flag(info, "ok") || !Flag(info, "remoteControlEnabled") || Number(info, "streamVersion") < 2 ||
            Number(info, "port") != target.Origin.Port || Number(info, "session") != route.Session.SessionId ||
            !string.Equals(Text(info, "account"), route.Session.AccountId, StringComparison.OrdinalIgnoreCase) ||
            pid <= 0 || target.Pid > 0 && pid != target.Pid)
            throw new InvalidOperationException("无法核验内网视频代理的账号和会话身份。");
        return target with { Pid = pid };
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || (address.GetAddressBytes()[0] & 0xfe) == 0xfc;
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168);
    }

    private static async Task<bool> LegacyGatewayMissingAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/plain") return false;
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] prefix = new byte[17];
        int count = await body.ReadAtLeastAsync(prefix.AsMemory(), prefix.Length, throwOnEndOfStream: false, ct)
            .ConfigureAwait(false);
        return count < prefix.Length && Encoding.UTF8.GetString(prefix, 0, count).Trim() == "404";
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relative)
    {
        var request = new HttpRequestMessage(method, new Uri(_endpoint, relative));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (_route == Route.Account)
        {
            request.Headers.Add("X-SoulLink-Platform", "windows");
            request.Headers.Add("X-SoulLink-Version", RemoteProtocolVersion);
            if (_bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        }
        else if (_cookie != null)
        {
            request.Headers.Add("Cookie", _cookie);
        }
        return request;
    }

    private HttpRequestMessage StreamRequest(string path)
    {
        var request = CreateRequest(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("video/h264"));
        return request;
    }

    private HttpRequestMessage WebRequest(RemoteSession session, string resource, HttpMethod method)
    {
        var request = CreateRequest(method, "api/web-stream/" + Uri.EscapeDataString(session.AccountId) + "/" + resource);
        request.Headers.Add(RouteStreamHeader, "1");
        request.Headers.Add(RouteSessionHeader, session.SessionId.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    private static HttpRequestMessage LegacyRequest(LegacyTarget target, string resource, HttpMethod method)
    {
        var request = new HttpRequestMessage(method, new Uri(target.Origin, resource));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        request.Headers.TryAddWithoutValidation(AgentTokenHeader, target.Token);
        return request;
    }

    private static string RelayPath(string deviceId, string resource)
        => "api/remote/devices/" + Uri.EscapeDataString(deviceId) + "/proxy/" + resource;

    private static string? ReadSessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        foreach (string value in values)
        {
            string pair = value.Split(';', 2)[0].Trim();
            int delimiter = pair.IndexOf('=');
            if (delimiter > 0 && pair[..delimiter] is "soullink_te" or "soullink_sid" &&
                IsCredential(pair[(delimiter + 1)..])) return pair;
        }
        return null;
    }

    private static bool IsCredential(string? value) => value is { Length: > 0 and <= 2048 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '~' or '+' or '/' or '=');

    private static bool IsDeviceId(string? value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out _);
    private static bool IsAccountId(string? value) => value is { Length: > 0 and <= 128 } && value is not ("." or "..") &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(character => character is '/' or '\\' || char.IsControl(character));

    private static string Caption(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool? OptionalFlag(JsonElement row, string key) => row.TryGetProperty(key, out var value)
        ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
    private static bool Flag(JsonElement row, string key) => OptionalFlag(row, key) == true;
    private static int Number(JsonElement row, string key) => row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : 0;
    private static IEnumerable<JsonElement> Array(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
            : throw new InvalidDataException("电脑端未返回有效的设备或会话列表。");

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"电脑端请求失败（HTTP {(int)response.StatusCode}）。");
        using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var json = await JsonDocument.ParseAsync(content, cancellationToken: ct).ConfigureAwait(false);
        if (json.RootElement.ValueKind == JsonValueKind.Object) return json;
        json.Dispose();
        throw new InvalidDataException("电脑端未返回有效的远控数据。");
    }

    private static CancellationTokenSource WithTimeout(CancellationToken request, TimeSpan timeout,
        CancellationToken selection = default)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(request, selection);
        source.CancelAfter(timeout);
        return source;
    }

    private void ReplaceSelection(string? deviceId)
    {
        _selected.Cancel();
        _selected.Dispose();
        _selected = new();
        _deviceId = deviceId;
        _sessions.Clear();
        _directToken = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _selected.Cancel();
            _selected.Dispose();
            _devices.Clear();
            _sessions.Clear();
            _cookie = null;
            _bearer = null;
            _directToken = null;
        }
        _http.Dispose();
    }
}
