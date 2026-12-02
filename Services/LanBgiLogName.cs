using System;
using System.Globalization;

namespace SoulLink.Services;

internal static class LanBgiLogName
{
    internal const string SearchPattern = "better-genshin-impact*.log";
    private const string Prefix = "better-genshin-impact";
    private const int RetentionDays = 60;

    internal static DateTime RetainedFrom(DateTime utcToday) => utcToday.Date.AddDays(-RetentionDays);

    internal static bool IsTransferDate(DateTime day, DateTime utcToday) =>
        day >= RetainedFrom(utcToday) && day <= utcToday.Date.AddDays(2);

    internal static bool TryParse(string name, out DateTime day, out int sequence)
    {
        day = default;
        sequence = 0;
        if (name == null || !name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return false;

        var stem = name.AsSpan(Prefix.Length, name.Length - Prefix.Length - 4);
        if (stem.Length < 8 || !DateTime.TryParseExact(stem[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out day)) return false;

        return stem.Length == 8 || (stem.Length is >= 12 and <= 15 && stem[8] == '_'
            && int.TryParse(stem[9..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) && sequence > 0);
    }
}
