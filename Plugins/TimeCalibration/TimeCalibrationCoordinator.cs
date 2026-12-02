namespace SoulLink.Plugins.TimeCalibration;

internal sealed record TimeCalibrationStatus(
    TimeCalibrationState State, DateTimeOffset? NextDue, bool LegacyLeaseReady, bool AutomaticRunInProgress = false);
internal sealed record TimeCalibrationCommand(TimeCalibrationStatus Status, string Feedback);

internal delegate Task<TimeSyncResult> CalibrateTime(TimeSyncSource source, CancellationToken token,
    Func<Func<TimeSyncResult>, TimeSyncResult> applyGate);

internal sealed class TimeCalibrationCoordinator(TimeCalibrationStore store, LegacyCalibrationLease legacy,
    TimeProvider clock, CalibrateTime synchronize) : IDisposable
{
    internal TimeCalibrationCoordinator() :
        this(new(), new(LegacyCalibrationLease.MarkerPath), TimeProvider.System, TimeSyncEngine.SynchronizeAsync) { }

    internal async Task<TimeCalibrationStatus> PollAsync(IProgress<TimeCalibrationStatus> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool ready = legacy.TryAcquire();
        var state = store.Update(current => TimeCalibrationSchedule.RecoverClockRollback(
            current, clock.GetUtcNow(), clock.LocalTimeZone), token);
        var status = Status(state, ready);
        if (!ready || status.NextDue is not { } due || due > clock.GetUtcNow()) return status;
        using var operation = store.TryAcquireOperation();
        if (operation == null) return status;

        bool claimed = false;
        state = store.Update(current =>
        {
            var now = clock.GetUtcNow();
            var zone = clock.LocalTimeZone;
            if (TimeCalibrationSchedule.NextDue(current, now, zone) is not { } next || next > now)
                return current;
            claimed = true;
            return TimeCalibrationSchedule.Claim(current, now, zone);
        }, token);
        if (!claimed) return Status(state, ready);
        progress.Report(Status(state, ready) with { AutomaticRunInProgress = true });
        return (await RunAsync(state.Settings.Source, state.SettingsRevision, automatic: true, token)
            .ConfigureAwait(false)).Status;
    }

    internal TimeCalibrationCommand Save(TimeCalibrationSettings settings, long expectedRevision, CancellationToken token)
    {
        if (!settings.IsValid) throw new ArgumentException("时间校准设置无效。", nameof(settings));
        bool ready = legacy.TryAcquire();
        bool conflict = false;
        var state = store.Update(current =>
        {
            if (current.SettingsRevision != expectedRevision)
            {
                conflict = true;
                return current;
            }

            var previous = current.Settings;
            if (previous == settings) return current;
            var updated = current with { Settings = settings, SettingsRevision = current.SettingsRevision + 1 };
            bool restart = previous.Automatic != settings.Automatic || previous.Mode != settings.Mode ||
                (settings.Mode == TimeCalibrationMode.Daily
                    ? previous.DailyTime != settings.DailyTime
                    : previous.IntervalMinutes != settings.IntervalMinutes);
            return restart ? TimeCalibrationSchedule.Restart(updated, clock.GetUtcNow(), clock.LocalTimeZone) : updated;
        }, token);
        return new(Status(state, ready), conflict ? "另一处已修改设置，已重新载入。" : "设置已保存。");
    }

    internal async Task<TimeCalibrationCommand> RunManuallyAsync(TimeSyncSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool ready = legacy.TryAcquire();
        var state = store.Update(current => current, token);
        if (!ready) return new(Status(state, false), "正在等待旧版系统时间校准释放，请稍后再试。");
        using var operation = store.TryAcquireOperation();
        if (operation == null) return new(Status(state, true), "另一处正在校准系统时间，请稍后再试。");
        return await RunAsync(source, state.SettingsRevision, automatic: false, token).ConfigureAwait(false);
    }

    private async Task<TimeCalibrationCommand> RunAsync(TimeSyncSource source, long settingsRevision, bool automatic,
        CancellationToken token)
    {
        var started = clock.GetUtcNow();
        var result = await synchronize(source, token, apply =>
        {
            var guarded = new TimeSyncResult(false, "校准设置已变更，本次自动校准已取消。", null);
            store.Update(state =>
            {
                token.ThrowIfCancellationRequested();
                if (!automatic || (state.Settings.Automatic && state.SettingsRevision == settingsRevision))
                    guarded = apply();
                return state;
            }, token);
            return guarded;
        }).ConfigureAwait(false);
        var completed = clock.GetUtcNow();
        var persisted = store.Update(state =>
        {
            if (result.Success && state.SettingsRevision == settingsRevision)
                state = TimeCalibrationSchedule.Complete(state, started, completed, clock.LocalTimeZone, automatic);
            return state with { LastResult = new(completed, source, automatic, result.Success, result.Message, result.Offset) };
        }, token);
        return new(Status(persisted, true), result.Message);
    }

    private TimeCalibrationStatus Status(TimeCalibrationState state, bool ready)
        => new(state, TimeCalibrationSchedule.NextDue(state, clock.GetUtcNow(), clock.LocalTimeZone), ready);

    public void Dispose() => legacy.Dispose();
}
