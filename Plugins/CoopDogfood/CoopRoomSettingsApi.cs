using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi : IDisposable
{
    private const string RoomPath = "/api/coop/v1/room-settings";
    private sealed record ManagementReply(bool Ok);
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        MaxResponseContentBufferSize = 16 * 1024,
        Timeout = TimeSpan.FromSeconds(12)
    };

    internal sealed record Room(string Name, string Mode, string? AssistAfter, int TimeZoneOffsetMinutes)
    {
        internal static bool TryOffset(string text, out int minutes)
        {
            minutes = 0;
            if (text.Length != 6 || text[0] is not ('+' or '-') ||
                !TimeSpan.TryParseExact(text.AsSpan(1), @"hh\:mm", CultureInfo.InvariantCulture, out var time))
                return false;
            minutes = (int)time.TotalMinutes * (text[0] == '-' ? -1 : 1);
            return minutes is >= -720 and <= 840;
        }

        internal bool IsValid => Name is { Length: > 0 and <= 120 } && Name == Name.Trim() &&
            Name.EnumerateRunes().Count() <= 60 && !Name.EnumerateRunes().Any(rune =>
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) &&
            Mode is "assist" or "priority" && TimeZoneOffsetMinutes is >= -720 and <= 840 &&
            (AssistAfter == null || TimeOnly.TryParseExact(AssistAfter, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _));
    }

    internal sealed record Roster(string Revision, string[]? Names);

    internal sealed record Settings(bool CanManage, Room? Room, bool CanManageAll = false)
    {
        public MaintenanceState? Maintenance { get; init; }
        public Roster? OwnerRoster { get; init; }
    }

    internal Task<Settings?> ReadAsync(object session, CancellationToken ct) =>
        SendAsync(session, HttpMethod.Get, null, ct);

    internal async Task<Settings> SaveAsync(object session, Room room, CancellationToken ct, string? revision, string[]? memberNames)
    {
        if (!room.IsValid) throw new ArgumentException("房间设置无效。", nameof(room));
        if (await SendAsync(session, HttpMethod.Put, room, ct, revision, memberNames).ConfigureAwait(false) is not { CanManage: true, Room: not null } result)
            throw new HttpRequestException("当前账号没有房间管理权限。", null, HttpStatusCode.Forbidden);
        return result;
    }

    internal async Task<Settings> DeleteAsync(object session, CancellationToken ct, string? revision)
    {
        if (await SendAsync(session, HttpMethod.Delete, null, ct, revision).ConfigureAwait(false) is not { Room: null } result)
            throw new InvalidDataException("无法核对私人房间的删除结果。");
        return result;
    }

    private async Task<Settings?> SendAsync(object session, HttpMethod method, Room? room, CancellationToken ct,
        string? revision = null, string[]? memberNames = null)
    {
        using var request = Request(session, RoomPath, method);
        if (revision != null) request.Headers.IfMatch.Add(new($"\"{revision}\""));
        if (room != null) request.Content = memberNames == null ? JsonContent.Create(room) :
            JsonContent.Create(new { room.Name, room.Mode, room.AssistAfter, room.TimeZoneOffsetMinutes, memberNames });
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        if (method == HttpMethod.Get && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<Settings>(cancellationToken: ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        if (result == null || result.Room is { IsValid: false } || result.Maintenance is { IsValid: false } ||
            result.OwnerRoster is { } roster && (!result.CanManage || result.Room == null ||
                roster.Revision is not { Length: 64 } || !roster.Revision.All(char.IsAsciiHexDigit) ||
                roster.Names is { } names && (names.Length > 32 || names.Any(string.IsNullOrWhiteSpace) ||
                    names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)))
            throw new InvalidDataException("无法核对联机房间设置。");
        return result;
    }

    internal async Task ReportRouteBAsync(object session, CancellationToken ct)
    {
        using var request = Request(session, RoomPath + "/route-b", HttpMethod.Post);
        request.Content = JsonContent.Create(new { });
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
    }

    private async Task SendForOkAsync(object session, string path, object content, CancellationToken ct)
    {
        RequireCurrentSession(session);
        using var request = Request(session, path, HttpMethod.Post);
        request.Content = JsonContent.Create(content);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
        if (await response.Content.ReadFromJsonAsync<ManagementReply>(ct).ConfigureAwait(false) is not { Ok: true })
            throw new InvalidDataException("未收到联机操作回执。");
        RequireCurrentSession(session);
    }

    private static HttpRequestMessage Request(object session, string path, HttpMethod method)
    {
        var request = RemoteLink.CreateCoopRoomRequest(CoopPresenceAccess.RoomId, "", method, session);
        request.RequestUri = new Uri(request.RequestUri!, path);
        return request;
    }

    private static void RequireCurrentSession(object session)
    {
        if (!ReferenceEquals(session, RemoteLink.CoopOwnerSession))
            throw new HttpRequestException("SoulLink 账号已切换。", null, HttpStatusCode.Unauthorized);
    }

    public void Dispose() => _http.Dispose();
}
