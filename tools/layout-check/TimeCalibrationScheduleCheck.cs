using SoulLink.Plugins.TimeCalibration;

internal static class TimeCalibrationScheduleCheck
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Probe : IProgress<TimeCalibrationStatus>
    {
        internal TimeCalibrationStatus? Running { get; private set; }
        public void Report(TimeCalibrationStatus value) => Running = value;
    }

    private static readonly CancellationToken Token = CancellationToken.None;

    public static async Task Main()
    {
        CheckDaily();
        var temporary = Directory.CreateTempSubdirectory("SoulLink-TimeScheduleCheck-");
        try { await CheckMachineConcurrencyAsync(temporary.FullName); }
        finally { temporary.Delete(recursive: true); }
        Console.WriteLine("PASS 每天与间隔、夏令时、自动关闭、全机互斥、持久化和旧版租约");
    }

    private static void CheckDaily()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var now = Utc(3, 8, 6, 0);
        var settings = TimeCalibrationSettings.Default with { Automatic = true, DailyTime = new TimeOnly(2, 30) };
        var state = TimeCalibrationSchedule.Restart(TimeCalibrationState.Default with { Settings = settings }, now, zone);
        Require(TimeCalibrationSchedule.NextDue(state, now, zone) == Utc(3, 8, 7, 0),
            "Summer time gap moves the occurrence to the first valid minute.");

        now = Utc(11, 1, 4, 0);
        settings = settings with { DailyTime = new TimeOnly(1, 30) };
        state = TimeCalibrationSchedule.Restart(state with { Settings = settings }, now, zone);
        var first = Utc(11, 1, 5, 30);
        Require(TimeCalibrationSchedule.NextDue(state, now, zone) == first, "Repeated hour runs once at the first occurrence.");
        state = TimeCalibrationSchedule.Claim(state, first, zone);
        Require(TimeCalibrationSchedule.NextDue(state, Utc(11, 1, 6, 30), zone) == Utc(11, 2, 6, 30),
            "Claim survives an ambiguous repeated hour.");
        Require(TimeCalibrationSchedule.NextDue(state, Utc(11, 1, 5, 29), zone) == Utc(11, 2, 6, 30),
            "Claim survives a backwards clock adjustment before the same scheduled minute.");
        Require(TimeCalibrationSchedule.NextDue(state, Utc(11, 4, 17, 0), zone) == Utc(11, 4, 6, 30),
            "Resume runs today's missed occurrence and skips older days.");
    }

    private static async Task CheckMachineConcurrencyAsync(string directory)
    {
        string marker = Path.Combine(directory, "windows-time-attempts.log");
        const string legacyText = "synced 2026-12-01\n";
        File.WriteAllText(marker, legacyText);
        string stateDirectory = Path.Combine(directory, "machine");
        var clock = new Clock(Utc(12, 2, 2, 0));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int measured = 0;
        int applied = 0;
        async Task<TimeSyncResult> FakeSynchronize(TimeSyncSource source, CancellationToken token,
            Func<Func<TimeSyncResult>, TimeSyncResult> gate)
        {
            Interlocked.Increment(ref measured);
            entered.TrySetResult();
            await resume.Task.WaitAsync(token);
            return gate(() =>
            {
                Interlocked.Increment(ref applied);
                return new TimeSyncResult(true, "已校准", TimeSpan.FromMilliseconds(165));
            });
        }

        var probe = new Probe();
        using (var first = new TimeCalibrationCoordinator(new(stateDirectory), new(marker), clock, FakeSynchronize))
        using (var second = new TimeCalibrationCoordinator(new(stateDirectory), new(marker), clock, FakeSynchronize))
        {
            using (OpenLegacy(marker))
            {
                var waiting = await first.PollAsync(probe, Token);
                Require(!waiting.LegacyLeaseReady && !waiting.State.Settings.Automatic && waiting.NextDue == null,
                    "A fresh installation waits for the older scheduler and defaults to automatic off.");
                var attempt = await first.RunManuallyAsync(TimeSyncSource.Microsoft, Token);
                Require(!attempt.Status.LegacyLeaseReady && measured == 0, "The old scheduler must finish first.");
            }

            var status = await first.PollAsync(probe, Token);
            Require(status.LegacyLeaseReady && status.State.Settings.Source == TimeSyncSource.Microsoft &&
                status.State.Settings.DailyTime == new TimeOnly(4, 10), "Default source and daily time.");
            var desired = status.State.Settings with
            {
                Mode = TimeCalibrationMode.Interval, Automatic = true, IntervalMinutes = 10
            };
            var saved = first.Save(desired, status.State.SettingsRevision, Token).Status;
            Require(saved.NextDue == clock.Now.AddMinutes(10), "First interval waits for its entire duration.");
            Require((await second.PollAsync(probe, Token)).State.Settings == desired, "Settings are machine-wide.");
            Require(LegacyBlocked(marker), "Newer lease holders block the older scheduler.");
            clock.Now = clock.Now.AddMinutes(9);
            await first.PollAsync(probe, Token);
            Require(measured == 0, "No early interval run.");

            clock.Now = clock.Now.AddMinutes(1);
            Task<TimeCalibrationStatus> running = first.PollAsync(probe, Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(probe.Running is { AutomaticRunInProgress: true }, "Claim is visible while the source is sampled.");
            var busy = await second.RunManuallyAsync(TimeSyncSource.Microsoft, Token);
            Require(busy.Feedback.Contains("正在校准") && measured == 1, "Concurrent manual and automatic work is exclusive.");
            var competing = await second.PollAsync(new Probe(), Token);
            Require(competing.NextDue == clock.Now.AddMinutes(10) && measured == 1, "Interval is claimed before clock adjustment.");

            var disabled = second.Save(desired with { Automatic = false }, saved.State.SettingsRevision, Token);
            Require(!disabled.Status.State.Settings.Automatic && disabled.Status.NextDue == null, "Disable commits during sampling.");
            Require(first.Save(desired, saved.State.SettingsRevision, Token).Feedback.Contains("已重新载入"),
                "A stale configuration cannot restore automatic operation.");
            resume.TrySetResult();
            var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
            Require(applied == 0 && result.State.LastResult is { Automatic: true, Success: false },
                "Disabling automatic work on another instance prevents clock adjustment.");

            var manual = await second.RunManuallyAsync(TimeSyncSource.AlibabaCloud, Token);
            Require(applied == 1 && manual.Status.State.LastResult is
                { Automatic: false, Success: true, Source: TimeSyncSource.AlibabaCloud }, "Manual source and result are recorded.");
        }

        Require(!LegacyBlocked(marker), "Stopping releases the old marker.");
        Require(File.ReadAllText(marker) == legacyText, "Old marker contents were preserved.");
        using var reopened = new TimeCalibrationCoordinator(new(stateDirectory), new(marker), clock, FakeSynchronize);
        var restored = await reopened.PollAsync(probe, Token);
        Require(restored.State.LastResult is { Success: true, Source: TimeSyncSource.AlibabaCloud } &&
            !restored.State.Settings.Automatic && measured == 2, "Preferences and result survive reload without extra work.");
    }

    private static FileStream OpenLegacy(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static bool LegacyBlocked(string path)
    {
        try { using var stream = OpenLegacy(path); return false; }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { return true; }
    }

    private static DateTimeOffset Utc(int month, int day, int hour, int minute)
        => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
