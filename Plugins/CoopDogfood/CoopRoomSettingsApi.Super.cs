using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    private const string AllRoomsPath = "/api/remote/admin/coop/rooms";
    private const string RoomOwnersPath = "/api/remote/admin/coop/owners";
    internal sealed record RoomOwner(string Id, string Name);
    internal sealed record ManagedRoom(string Id, string? OwnerId, string Name, string Mode, string? AssistAfter,
        int TimeZoneOffsetMinutes)
    {
        internal Room Settings => new(Name, Mode, AssistAfter, TimeZoneOffsetMinutes);
        internal bool IsValid => AccountId(Id) && (OwnerId == null || AccountId(OwnerId)) && Settings.IsValid;
    }
    private sealed record AllRooms(ManagedRoom[]? Rooms);
    private sealed record RoomOwners(RoomOwner[]? Owners);

    internal async Task<(ManagedRoom[] Rooms, RoomOwner[] Owners)> ReadAllAsync(object session, CancellationToken ct)
    {
        var rooms = ReadManagementAsync<AllRooms>(session, AllRoomsPath, ct);
        var owners = ReadManagementAsync<RoomOwners>(session, RoomOwnersPath, ct);
        await Task.WhenAll(rooms, owners).ConfigureAwait(false);
        if (rooms.Result.Rooms is not { } entries || entries.Any(room => room is not { IsValid: true }) ||
            entries.Select(room => room.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length ||
            owners.Result.Owners is not { } choices ||
            choices.Any(owner => owner == null || !AccountId(owner.Id) ||
                string.IsNullOrWhiteSpace(owner.Name) || owner.Name.Any(char.IsControl)) ||
            choices.Select(owner => owner.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length)
            throw new InvalidDataException("无法核对私人房间列表。");
        return (entries, choices);
    }

    internal Task SaveManagedRoomAsync(object session, string? id, string ownerId, Room room, CancellationToken ct)
    {
        if (!AccountId(ownerId) || !room.IsValid)
            throw new ArgumentException("房间归属账号或设置无效。");
        return WriteManagedRoomAsync(session, id, id == null ? HttpMethod.Post : HttpMethod.Put,
            new { ownerId, room.Name, room.Mode, room.AssistAfter, room.TimeZoneOffsetMinutes }, ct);
    }

    internal Task DeleteManagedRoomAsync(object session, string id, CancellationToken ct) =>
        WriteManagedRoomAsync(session, id, HttpMethod.Delete, null, ct);

    private async Task<T> ReadManagementAsync<T>(object session, string path, CancellationToken ct) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var request = Request(session, path, HttpMethod.Get);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: deadline.Token).ConfigureAwait(false);
        RequireCurrentSession(session);
        return result ?? throw new InvalidDataException("无法核对房间管理数据。");
    }

    private async Task WriteManagedRoomAsync(object session, string? id, HttpMethod method, object? data, CancellationToken ct)
    {
        if (id != null && !AccountId(id)) throw new ArgumentException("房间标识无效。", nameof(id));
        using var request = Request(session, id == null ? AllRoomsPath : AllRoomsPath + "/" + id, method);
        if (data != null) request.Content = JsonContent.Create(data);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
    }

    private static bool AccountId(string? id) => Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty;
}
