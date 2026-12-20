using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SoulLink.Plugins.GameArchive;

// A role's calendar has no dependency on live game state or the timezone of imported wishes.
internal sealed record CalendarItem(string Id, string Category, string Name, DateTime FirstUtc,
    int Offset, int RepeatDays, DateOnly? LastDay, bool Notify, DateTime? CompletedUtc = null);

internal static class ArchiveCalendar
{
    internal sealed record Occurrence(DateTime Deadline, DateTime? Next, bool Done, bool Expired, bool Due)
    {
        internal string Label => Done ? "已完成" : Expired ? "已过期" : Due ? "已到期" : "待办";
    }

    internal const string DateFormat = "yyyy-MM-dd";
    internal const string StampFormat = "yyyy-MM-dd HH:mm";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal static string LocalTime(DateTime utc, int offset) =>
        utc.AddHours(offset).ToString(StampFormat, Invariant);
    internal static string Zone(int offset) => "UTC" + offset.ToString("+0;-0;+0", Invariant);

    internal static CalendarItem Create(CalendarItem? original, string category, string name,
        string first, int offset, int repeat, string end, bool notify)
    {
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl))
            throw new InvalidDataException("请填写日程名称，最多 64 字，不能含控制字符。");
        if (offset is < -12 or > 14 || repeat is not (0 or 1 or 7))
            throw new InvalidDataException("请选择有效的区服时区和重复周期。");
        if (!DateTime.TryParseExact(first.Trim(), StampFormat, Invariant, DateTimeStyles.None, out var local) ||
            local.Year is < 2 or > 9998)
            throw new InvalidDataException("首次截止请按 yyyy-MM-dd HH:mm 填写区服日期和时间。");
        var start = new DateTimeOffset(local, TimeSpan.FromHours(offset)).UtcDateTime;
        DateOnly? last = null;
        if (repeat != 0 && !string.IsNullOrWhiteSpace(end))
        {
            if (!DateOnly.TryParseExact(end.Trim(), DateFormat, Invariant, DateTimeStyles.None, out var date) ||
                date.Year > 9998 || date < DateOnly.FromDateTime(local))
                throw new InvalidDataException("结束日期请按 yyyy-MM-dd 填写，不能早于首次截止。");
            last = date;
        }
        var completed = original != null && original.FirstUtc == start && original.RepeatDays == repeat &&
            original.Offset == offset && original.LastDay == last ? original.CompletedUtc : null;
        return new(original?.Id ?? Guid.NewGuid().ToString("N"), category, name, start, offset, repeat, last, notify, completed);
    }

    // Skip missed cycles in constant time. LastDay is inclusive in the configured fixed offset.
    internal static Occurrence At(CalendarItem item, DateTime utcNow)
    {
        DateTime first = item.FirstUtc, deadline = first;
        DateTime? next = null;
        if (item.RepeatDays is 1 or 7)
        {
            long step = TimeSpan.TicksPerDay * item.RepeatDays;
            long limit = DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay;
            if (item.LastDay is { } last)
                limit = last.ToDateTime(TimeOnly.MaxValue).Ticks - item.Offset * TimeSpan.TicksPerHour;
            long elapsed = Math.Max(0, Math.Min(utcNow.Ticks, limit) - first.Ticks);
            deadline = first.AddTicks(elapsed / step * step);
            if (deadline.Ticks + step <= limit) next = deadline.AddTicks(step);
        }
        bool done = item.CompletedUtc == deadline;
        long age = utcNow.Ticks - deadline.Ticks;
        bool expired = !done && age >= TimeSpan.TicksPerDay;
        return new(deadline, next, done, expired, !done && !expired && age >= 0);
    }

    internal static bool OnDay(CalendarItem item, DateOnly day)
    {
        int delta = day.DayNumber - DateOnly.FromDateTime(item.FirstUtc.AddHours(item.Offset)).DayNumber;
        return delta >= 0 && (item.LastDay == null || day <= item.LastDay) && (delta == 0 || item.RepeatDays is 1 or 7 && delta % item.RepeatDays == 0);
    }

    // Called on page refresh. Never queues notifications or serializes a reminder into the archive.
    internal static string? Due(ArchiveFile file, DateTime utcNow)
    {
        var names = file.Calendar.Where(item => item.Notify && At(item, utcNow).Due)
            .Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return null;
        string more = names.Length > 3 ? $" 等 {names.Length} 项" : "";
        return string.Join("、", names.Take(3)) + more;
    }

    internal static void Update(List<CalendarItem> items, CalendarItem? original, CalendarItem? value)
    {
        int index = original == null ? -1 : items.IndexOf(original);
        if (original != null && index < 0) throw new InvalidDataException("日程已变更，请刷新后重试。");
        if (value == null)
        {
            if (index >= 0) items.RemoveAt(index);
            return;
        }
        if (items.Any(x => x != original && (x.Id == value.Id ||
            x.FirstUtc == value.FirstUtc && x.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("相同时间已存在同名日程，请直接编辑原记录。");
        if (index >= 0) items[index] = value;
        else items.Add(value);
    }
}
