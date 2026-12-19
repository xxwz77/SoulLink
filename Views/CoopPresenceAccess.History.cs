using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed record CoopOwnerHistoryScope(string Origin, object SessionIdentity);
internal sealed record CoopRideHistoryMember(Guid Seat, string Uid, string Name, int Position, string Role, string? OwnerLabel, bool IsMine)
{
    // Null means unavailable. Zero means no confirmed entry.
    public int? ObservedPosition { get; init; }
    public string[]? JoinReports { get; init; }
}
internal sealed record CoopRideHistoryItem(Guid RideId, string RideNumber, string RideDay, int RideSequence,
    DateTimeOffset DepartedAt, CoopRideHistoryMember[] Members, string? Outcome, string? OutcomeReason, Guid? ResponsibleSeat,
    string? RoomName = null);
internal sealed record CoopRideHistoryPage(Guid Room, CoopRideHistoryItem[] Rides, string? NextBefore);

internal sealed partial class CoopPresenceAccess
{
    internal const int RideHistorySearchLimit = 80;
    private const int RideHistoryPageSize = 20;

    internal static CoopOwnerHistoryScope? CurrentOwnerHistoryScope() =>
        Origin is { Length: > 0 } origin && RemoteLink.CoopOwnerSession is { } identity ? new(origin, identity) : null;

    internal async Task<CoopRideHistoryPage?> ReadOwnerRideHistoryAsync(CoopOwnerHistoryScope scope, string search, string outcomeFilter, string? before,
        bool allRecords, CancellationToken ct)
    {
        if (scope != CurrentOwnerHistoryScope()) return null;
        search = search.Trim();
        if (search.Length > RideHistorySearchLimit || search.Any(char.IsControl))
            throw new ArgumentException("搜索词请控制在 80 个字符内，并使用单行文字。", nameof(search));
        if (outcomeFilter is not ("" or "succeeded" or "failed" or "unknown"))
            throw new ArgumentException("发车结果筛选无效。", nameof(outcomeFilter));
        if (before != null && !TryHistoryCursor(before, out _)) throw new ArgumentException("发车记录翻页位置无效。", nameof(before));
        using var reply = await SendOwnerAsync(scope.Origin, allRecords ? "owner-history-all" : "owner-history", null, ct,
            before, search, outcomeFilter).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        var page = await reply.Content.ReadFromJsonAsync<CoopRideHistoryPage>(ct).ConfigureAwait(false);
        if (scope != CurrentOwnerHistoryScope()) return null;
        if (!ValidHistoryPage(page, before, allRecords)) throw new InvalidDataException("发车记录格式无效。");
        return page;
    }

    private static bool ValidHistoryPage(CoopRideHistoryPage? page, string? before, bool allRecords)
    {
        if (page?.Room != RoomId || page.Rides is not { Length: <= RideHistoryPageSize } rides) return false;
        (DateOnly Day, int Sequence)? previous = TryHistoryCursor(before, out var boundary) ? boundary : null;
        var rideIds = new HashSet<Guid>();
        foreach (var ride in rides)
        {
            if (ride == null || !rideIds.Add(ride.RideId) || ride.RideId == Guid.Empty || ride.RideSequence <= 0 ||
                !ValidHistoryText(ride.RideNumber, 64) || ride.DepartedAt == default ||
                ride.RoomName is { } room && !ValidHistoryText(room, 120) ||
                !DateOnly.TryParseExact(ride.RideDay, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                ride.Members is not { Length: 4 } members ||
                members.Any(member => member == null || member.Seat == Guid.Empty || member.ObservedPosition is < 0 or > 4 || !ValidUid(member.Uid) ||
                    !ValidHistoryText(member.Name, 40) || member.Role != (member.Position == 1 ? "main" : "alternate") ||
                    (member.OwnerLabel is { Length: > 0 } owner && !ValidHistoryText(owner, 128))) ||
                members.Select(member => member.Seat).Distinct().Count() != 4 ||
                members.Select(member => member.Uid).Distinct(StringComparer.Ordinal).Count() != 4 ||
                !members.Select(member => member.Position).Order().SequenceEqual([1, 2, 3, 4]) ||
                !allRecords && !members.Any(member => member.IsMine)) return false;
            var cursor = (day, ride.RideSequence);
            if (previous is { } last && cursor.CompareTo(last) >= 0) return false;
            previous = cursor;
        }
        return page.NextBefore == null || rides.Length == RideHistoryPageSize &&
            TryHistoryCursor(page.NextBefore, out var next) && next == previous;
    }

    private static bool TryHistoryCursor(string? text, out (DateOnly Day, int Sequence) cursor)
    {
        cursor = default;
        if (text is not { Length: >= 12 and <= 21 } || text[10] != '/' ||
            !DateOnly.TryParseExact(text.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
            !int.TryParse(text.AsSpan(11), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence) || sequence <= 0) return false;
        cursor = (day, sequence);
        return true;
    }

    private static bool ValidHistoryText(string? text, int limit) =>
        text is { Length: > 0 } && text.Length <= limit && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl);
}
