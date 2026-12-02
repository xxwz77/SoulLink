namespace SoulLink.Plugins.TimeCalibration;

internal enum TimeCalibrationMode
{
    Daily,
    Interval
}

internal sealed record TimeCalibrationSettings(
    TimeSyncSource Source, bool Automatic, TimeCalibrationMode Mode, TimeOnly DailyTime, int IntervalMinutes)
{
    internal const int MaximumIntervalMinutes = 525600;

    internal static TimeCalibrationSettings Default { get; } =
        new(TimeSyncSource.Microsoft, false, TimeCalibrationMode.Daily, new TimeOnly(4, 10), 60);

    internal bool IsValid => Enum.IsDefined(Source) && Enum.IsDefined(Mode) &&
        IntervalMinutes is >= 1 and <= MaximumIntervalMinutes;
}

internal sealed record TimeCalibrationRecord(DateTimeOffset CompletedAtUtc, TimeSyncSource Source,
    bool Automatic, bool Success, string Message, TimeSpan? Offset);

internal sealed record TimeCalibrationState(TimeCalibrationSettings Settings, long Revision, long SettingsRevision,
    DateTimeOffset? ScheduleAnchorUtc, DateOnly? NextDailyDate, TimeCalibrationRecord? LastResult)
{
    internal static TimeCalibrationState Default { get; } =
        new(TimeCalibrationSettings.Default, 0, 0, null, null, null);
}

internal static class TimeCalibrationSchedule
{
    internal static TimeCalibrationState Restart(TimeCalibrationState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!state.Settings.Automatic) return state with { ScheduleAnchorUtc = null, NextDailyDate = null };
        if (state.Settings.Mode == TimeCalibrationMode.Interval)
            return state with { ScheduleAnchorUtc = now, NextDailyDate = null };

        DateOnly today = LocalDay(now, zone);
        DateOnly first = DailySlot(today, state.Settings.DailyTime, zone) > now ? today : today.AddDays(1);
        return state with { ScheduleAnchorUtc = now, NextDailyDate = first };
    }

    internal static TimeCalibrationState RecoverClockRollback(
        TimeCalibrationState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!state.Settings.Automatic) return state;
        var tolerance = state.Settings.Mode == TimeCalibrationMode.Interval
            ? TimeSpan.FromSeconds(30) : TimeSpan.FromHours(36);
        return state.ScheduleAnchorUtc is not { } anchor || anchor - now > tolerance
            ? Restart(state, now, zone) : state;
    }

    internal static DateTimeOffset? NextDue(TimeCalibrationState state, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!state.Settings.Automatic) return null;
        if (state.Settings.Mode == TimeCalibrationMode.Interval)
            return state.ScheduleAnchorUtc?.AddMinutes(state.Settings.IntervalMinutes);

        DateOnly today = LocalDay(now, zone);
        DateOnly due = state.NextDailyDate is { } earliest && earliest > today ? earliest : today;
        return DailySlot(due, state.Settings.DailyTime, zone);
    }

    internal static TimeCalibrationState Claim(TimeCalibrationState state, DateTimeOffset now, TimeZoneInfo zone)
        => state with
        {
            ScheduleAnchorUtc = now,
            NextDailyDate = state.Settings.Mode == TimeCalibrationMode.Daily ? LocalDay(now, zone).AddDays(1) : null
        };

    internal static TimeCalibrationState Complete(TimeCalibrationState state, DateTimeOffset started,
        DateTimeOffset completed, TimeZoneInfo zone, bool automatic)
    {
        if (!state.Settings.Automatic) return state;
        if (state.Settings.Mode == TimeCalibrationMode.Interval)
            return state with { ScheduleAnchorUtc = completed };

        if (started - completed <= TimeSpan.FromHours(36)) return state;
        // A badly fast clock can leave a daily claim days ahead of the corrected local date.
        return automatic ? Claim(state, completed, zone) : Restart(state, completed, zone);
    }

    private static DateOnly LocalDay(DateTimeOffset instant, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    private static DateTimeOffset DailySlot(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        DateTime local = date.ToDateTime(time);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        // Select the earlier occurrence when the clock repeats the scheduled minute.
        TimeSpan offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
