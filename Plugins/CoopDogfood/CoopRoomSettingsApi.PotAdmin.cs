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
    internal enum PotAction { Close, Offline, Freeze }
    internal sealed record PotAdminRow(string? Id, string? Uid, string Token, string Label)
    {
        public override string ToString() => Label;
    }
    internal sealed record PotAdminPage(PotAdminRow[] Rows, string? Next);
    private sealed record RoomInfo(string Id, string Token, string[] MainUids, string[] AltUids, string[] Routes, int Count);
    private sealed record OnlineInfo(string Uid, string Token, string Avatar, string Room);
    private sealed record PotAdminReply(string State, RoomInfo[]? Rooms, OnlineInfo[]? Online, string? Next);

    private static bool Hex(string? id, int length) => id?.Length == length && id.All(char.IsAsciiHexDigitLower);
    private static bool Cursor(bool online, string? text) =>
        text == null || (online ? ValidRoleUid(text) : Hex(text, 32));

    private async Task<PotAdminReply> PotAdminRequestAsync(object session, object body, CancellationToken ct)
    {
        RequireCurrentSession(session);
        using var request = Request(session, RoomPath + "/pots", HttpMethod.Post);
        request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<PotAdminReply>(ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        return reply ?? throw new InvalidDataException();
    }

    internal async Task<PotAdminPage> ReadPotAdminAsync(object session, bool online, string? after, CancellationToken ct)
    {
        if (!Cursor(online, after)) throw new InvalidDataException();
        string op = online ? "admin-online" : "admin-rooms";
        object body = after == null ? new { version = 2, op } : new { version = 2, op, after };
        var reply = await PotAdminRequestAsync(session, body, ct).ConfigureAwait(false);
        return ParsePotPage(reply, online, after);
    }

    private static PotAdminPage ParsePotPage(PotAdminReply reply, bool online, string? after)
    {
        if (reply.State != (online ? "admin-online" : "admin-rooms") || !Cursor(online, reply.Next) ||
            reply.Next != null && string.CompareOrdinal(reply.Next, after) <= 0)
            throw new InvalidDataException();
        PotAdminRow[] rows;
        if (online && reply.Online is { Length: <= 20 } seats)
        {
            rows = seats.Select(seat =>
            {
                if (seat == null || !ValidRoleUid(seat.Uid) || !Hex(seat.Token, 64) ||
                    seat.Room != "" && !Hex(seat.Room, 32) || !ValidLabel(seat.Avatar) || seat.Avatar.EnumerateRunes().Count() > 32)
                    throw new InvalidDataException();
                string room = seat.Room == "" ? "公共厅" : "房间 " + seat.Room[..8];
                return new PotAdminRow(null, seat.Uid, seat.Token, $"{seat.Uid}  ·  {seat.Avatar}  ·  {room}");
            }).ToArray();
        }
        else if (!online && reply.Rooms is { Length: <= 20 } rooms)
        {
            rows = rooms.Select(room =>
            {
                if (room == null || !Hex(room.Id, 32) || !Hex(room.Token, 64) ||
                    room.MainUids is not { Length: > 0 } || room.AltUids == null ||
                    room.Routes is not { Length: > 0 and <= 5 } ||
                    room.Routes.Any(r => r is not ("07" or "08" or "09" or "10" or "99")))
                    throw new InvalidDataException();
                string[] roster = [.. room.MainUids, .. room.AltUids];
                if (roster.Length is < 2 or > 4 || roster.Any(uid => !ValidRoleUid(uid)) ||
                    roster.Distinct().Count() != roster.Length || room.Count < 0 || room.Count > roster.Length)
                    throw new InvalidDataException();
                string type = room.AltUids.Length == 0 ? "固定车队" : "大小号私人房";
                string label = $"{type}  ·  {room.Id[..8]}  ·  在线 {room.Count}/{roster.Length}  ·  路线 {string.Join("、", room.Routes)}" +
                    $"\n成员  {string.Join("、", roster)}";
                return new PotAdminRow(room.Id, null, room.Token, label);
            }).ToArray();
        }
        else throw new InvalidDataException();
        if (rows.Select(r => r.Uid ?? r.Id).Distinct().Count() != rows.Length ||
            reply.Next != null && (rows.Length == 0 || reply.Next != (rows[^1].Uid ?? rows[^1].Id)))
            throw new InvalidDataException();
        return new(rows, reply.Next);
    }

    internal async Task ModeratePotAsync(object session, PotAdminRow row, PotAction action, CancellationToken ct)
    {
        if (!Hex(row.Token, 64)) throw new InvalidDataException();
        object body = action switch
        {
            PotAction.Close when Hex(row.Id, 32) && row.Uid == null =>
                new { version = 2, op = "admin-close", id = row.Id, token = row.Token },
            PotAction.Offline or PotAction.Freeze when ValidRoleUid(row.Uid) && row.Id == null =>
                new { version = 2, op = action == PotAction.Offline ? "admin-offline" : "admin-freeze",
                    uid = row.Uid, token = row.Token },
            _ => throw new InvalidDataException()
        };
        var reply = await PotAdminRequestAsync(session, body, ct).ConfigureAwait(false);
        if (reply.State != "ok") throw new InvalidDataException();
    }
}
