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
    private const string AdminPath = "/api/remote/admin/coop/";
    private const string PermissionsPath = AdminPath + "permissions";
    internal sealed record RoomOwner(string Id, string Name);
    internal sealed record CoopPermission(string Id, string Name, bool Enabled)
    {
        public string Label => $"{Name} · {(Enabled ? "已授权" : "未授权")}";
        internal bool IsValid => AccountId(Id) && ValidLabel(Name);
    }
    internal sealed record ManagedRoom(string Id, string? OwnerId, string Name, string Mode, string? AssistAfter,
        int TimeZoneOffsetMinutes, string[]? MemberIds)
    {
        internal Room Settings => new(Name, Mode, AssistAfter, TimeZoneOffsetMinutes);
        internal bool IsValid => AccountId(Id) && (OwnerId == null || AccountId(OwnerId)) &&
            (MemberIds == null || ValidMembers(OwnerId, MemberIds)) && Settings.IsValid;
    }
    internal sealed record FrozenUser(string? OwnerId, string? OwnerLabel, string Reason, DateTimeOffset? FrozenUntil, int Failures,
        string? Uid = null)
    {
        internal bool IsValid(bool role) => (OwnerLabel == null || ValidLabel(OwnerLabel)) && Failures >= 0 &&
            (role ? ValidRoleUid(Uid) && FrozenUntil.HasValue && Reason is "ride-failures" or "coop-prohibited"
                  : Uid == null && AccountId(OwnerId) && Reason is "manual" or "ride-failures");
        internal bool CanUnfreeze => Uid != null || Reason == "manual";
    }
    internal sealed record OnlineTarget(Guid Seat, Guid LeaseId, string OwnerId)
    {
        internal bool IsValid => Seat != Guid.Empty && LeaseId != Guid.Empty && AccountId(OwnerId);
    }

    private sealed record AllRooms(ManagedRoom[]? Rooms, bool SupportsMembers);
    private sealed record RoomOwners(RoomOwner[]? Owners);
    private sealed record FrozenUsers(FrozenUser[]? Frozen, FrozenUser[]? FrozenRoles);
    private sealed record OnlineTargets(OnlineTarget[]? Members);
    private sealed record CoopPermissions(CoopPermission[]? Users);

    internal async Task<(ManagedRoom[] Rooms, RoomOwner[] Owners, bool SupportsMembers)> ReadAllAsync(object session, CancellationToken ct)
    {
        var rooms = ReadManagementAsync<AllRooms>(session, AllRoomsPath, ct);
        var owners = ReadOwnersAsync(session, ct);
        await Task.WhenAll(rooms, owners).ConfigureAwait(false);
        var reply = await rooms.ConfigureAwait(false);
        if (reply.Rooms is not { } entries || entries.Any(room => room is not { IsValid: true }) ||
            entries.Select(room => room.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidDataException("无法核对私人房间列表。");
        return (entries, await owners.ConfigureAwait(false),
            reply.SupportsMembers || entries.Any(room => room.MemberIds != null));
    }

    internal async Task<RoomOwner[]> ReadOwnersAsync(object session, CancellationToken ct)
    {
        var result = await ReadManagementAsync<RoomOwners>(session, RoomOwnersPath, ct).ConfigureAwait(false);
        if (result.Owners is not { } choices ||
            choices.Any(owner => owner == null || !AccountId(owner.Id) || !ValidLabel(owner.Name)) ||
            choices.Select(owner => owner.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length)
            throw new InvalidDataException("无法核对有权联机的账号。");
        return choices;
    }

    internal Task SaveManagedRoomAsync(object session, string? id, string ownerId, string[]? memberIds, Room room,
        CancellationToken ct)
    {
        if (!AccountId(ownerId) || (memberIds != null && !ValidMembers(ownerId, memberIds)) || !room.IsValid)
            throw new ArgumentException("房间账号或设置无效。");
        object data = memberIds == null
            ? new { ownerId, room.Name, room.Mode, room.AssistAfter, room.TimeZoneOffsetMinutes }
            : new { ownerId, memberIds, room.Name, room.Mode, room.AssistAfter, room.TimeZoneOffsetMinutes };
        return WriteManagementAsync(session, RoomManagementPath(id), id == null ? HttpMethod.Post : HttpMethod.Put, data, ct);
    }

    internal Task DeleteManagedRoomAsync(object session, string id, CancellationToken ct) =>
        WriteManagementAsync(session, RoomManagementPath(id), HttpMethod.Delete, null, ct);

    internal async Task<FrozenUser[]> ReadFrozenAsync(object session, CancellationToken ct)
    {
        var result = await ReadManagementAsync<FrozenUsers>(session, AdminPath + "frozen", ct).ConfigureAwait(false);
        var roles = result.FrozenRoles ?? [];
        if (result.Frozen is not { } frozen || frozen.Any(user => user?.IsValid(role: false) != true) ||
            frozen.DistinctBy(user => user.OwnerId, StringComparer.OrdinalIgnoreCase).Count() != frozen.Length ||
            roles.Any(user => user?.IsValid(role: true) != true) || roles.DistinctBy(user => user.Uid).Count() != roles.Length)
            throw new InvalidDataException("无法核对联机冻结列表。");
        return [.. roles, .. frozen];
    }

    private static bool ValidRoleUid(string? uid) =>
        uid is { Length: 9 or 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);

    internal Task UnfreezeRoleAsync(object session, string uid, CancellationToken ct)
    {
        if (!ValidRoleUid(uid)) throw new ArgumentException("角色 UID 无效。");
        return SendForOkAsync(session, AdminPath + "unfreeze-role", new { uid }, ct);
    }

    internal async Task<OnlineTarget[]> ReadOnlineTargetsAsync(object session, CancellationToken ct)
    {
        var result = await ReadManagementAsync<OnlineTargets>(session, AdminPath + "online", ct).ConfigureAwait(false);
        if (result.Members is not { } members || members.Any(member => member is not { IsValid: true }) ||
            members.DistinctBy(member => member.Seat).Count() != members.Length)
            throw new InvalidDataException("无法核对可管理的在线角色。");
        return members;
    }

    internal Task SetFrozenAsync(object session, string ownerId, bool frozen, OnlineTarget? target, CancellationToken ct)
    {
        if (!AccountId(ownerId) || (target != null && (!target.IsValid ||
            !string.Equals(ownerId, target.OwnerId, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("联机账号或上线席位无效。");
        object data = target == null ? new { ownerId } : new { ownerId, target.Seat, target.LeaseId };
        return WriteManagementAsync(session, AdminPath + (frozen ? "freeze" : "unfreeze"), HttpMethod.Post, data, ct);
    }

    internal Task OfflineAsync(object session, OnlineTarget target, CancellationToken ct)
    {
        if (!target.IsValid) throw new ArgumentException("上线席位无效。");
        return WriteManagementAsync(session, AdminPath + "offline", HttpMethod.Post, new { target.Seat, target.LeaseId }, ct);
    }

    internal async Task<CoopPermission[]> ReadPermissionsAsync(object session, CancellationToken ct)
    {
        var result = await ReadManagementAsync<CoopPermissions>(session, PermissionsPath, ct).ConfigureAwait(false);
        if (result.Users is not { } users || users.Any(user => user is not { IsValid: true }) ||
            users.Select(user => user.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != users.Length)
            throw new InvalidDataException("无法核对账号的联机权限。");
        return users;
    }

    internal Task SetPermissionAsync(object session, string ownerId, bool enabled, CancellationToken ct)
    {
        if (!AccountId(ownerId)) throw new ArgumentException("联机账号无效。");
        return SendForOkAsync(session, PermissionsPath, new { ownerId, enabled }, ct);
    }

    private async Task<T> ReadManagementAsync<T>(object session, string path, CancellationToken ct, object? post = null) where T : class
    {
        RequireCurrentSession(session);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var request = Request(session, path, post == null ? HttpMethod.Get : HttpMethod.Post);
        if (post != null) request.Content = JsonContent.Create(post);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: deadline.Token).ConfigureAwait(false);
        RequireCurrentSession(session);
        return result ?? throw new InvalidDataException("无法核对联机管理数据。");
    }

    private async Task WriteManagementAsync(object session, string path, HttpMethod method, object? data, CancellationToken ct)
    {
        RequireCurrentSession(session);
        using var request = Request(session, path, method);
        if (data != null) request.Content = JsonContent.Create(data);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
    }

    private static string RoomManagementPath(string? id)
    {
        if (id == null) return AllRoomsPath;
        if (!AccountId(id)) throw new ArgumentException("房间标识无效。", nameof(id));
        return AllRoomsPath + "/" + id;
    }

    private static bool ValidMembers(string? ownerId, string[] members) =>
        members.All(member => AccountId(member) && !string.Equals(ownerId, member, StringComparison.OrdinalIgnoreCase)) &&
        members.Distinct(StringComparer.OrdinalIgnoreCase).Count() == members.Length;

    private static bool ValidLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl);

    private static bool AccountId(string? id) => Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty;
}
