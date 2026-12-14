using System.Diagnostics;
using System.Globalization;
using SoulLink.Models;
using SoulLink.Services;

internal static class AutomationScheduleCheck
{
    private sealed class Harness(bool fixedCadence = false) : IDisposable
    {
        private readonly Dictionary<AutomationFlow, PlcExecutionGraph> _graphs = [];
        private LineBatch _log = new([], 0);
        private int _scans;
        private int _actions;
        private int _clockResets;
        private int _validationErrors;
        private int _checkpoints;
        private long _started, _produced, _outputWallTicks;
        private readonly object _logSource = new();
        private ScheduleRunner? _runner;
        public AppConfig Config { get; } = new();
        public bool Online { get => Volatile.Read(ref _online); set => Volatile.Write(ref _online, value); }
        private bool _online;
        public DateTime? ClockOverride;
        public TaskCompletionSource? Hold;
        public bool ThrowOnRun;
        public DateTime CauseAt;
        public string? LastLog;
        public int Scans => Volatile.Read(ref _scans);
        public int Checkpoints => Volatile.Read(ref _checkpoints);
        public long LastStarted => Interlocked.Read(ref _started);
        public long LastProduced => Interlocked.Read(ref _produced);
        public DateTime OutputWallTime => new(Interlocked.Read(ref _outputWallTicks), DateTimeKind.Local);
        public int Actions => Volatile.Read(ref _actions);
        public int ClockResets => Volatile.Read(ref _clockResets);
        public int ValidationErrors { get => Volatile.Read(ref _validationErrors); set => Volatile.Write(ref _validationErrors, value); }
        public ScheduleRunner Runner => _runner ??= new ScheduleRunner(() => Config, Run);
        public DateTime Now => ClockOverride ?? DateTime.Now;

        private sealed record LineBatch(LogLineRef[] Lines, long Sequence);

        public void PublishLog(string line, DateTime at, long seq)
        {
            Volatile.Write(ref _log, new([new LogLineRef(seq, at, "信息", line)], seq));
            BgiLogCenter.Publish();
        }

        public void Prepare(AutomationFlow flow)
        {
            flow.EnsurePlcModel();
            _graphs.Add(flow, new PlcExecutionGraph(flow));
            Config.Automations.Add(flow);
        }

        public void Tick(DateTime? at = null, long? timestamp = null)
        {
            ClockOverride = at;
            Runner.DispatchAt(Now, timestamp ?? Stopwatch.GetTimestamp());
        }

        public async Task Drain()
        {
            if (Runner.IsIdle) return;
            var limit = Stopwatch.StartNew();
            do
            {
                if (limit.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException("Fixture scheduler did not drain.");
                await Task.Delay(1);
            } while (!Runner.IsIdle);
        }

        public Task<FlowRunner.RunResult> Manual(AutomationFlow flow)
            => Run(flow, 0, Config, null, false, manual: true);

        private Task<FlowRunner.RunResult> Run(AutomationFlow flow, int sid, AppConfig cfg, DateTime? previous, bool clockChanged)
            => Run(flow, sid, cfg, previous, clockChanged, manual: false);

        private async Task<FlowRunner.RunResult> Run(AutomationFlow flow, int sid, AppConfig cfg, DateTime? plannedPrevious,
            bool clockChanged, bool manual)
        {
            Interlocked.Exchange(ref _started, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref _scans);
            if (Volatile.Read(ref _validationErrors) > 0)
                return new() { ValidationError = "synthetic validation error", NextScan = new(DateTime.MinValue) };
            if (Hold is { } hold) await hold.Task;
            if (ThrowOnRun) throw new InvalidOperationException("Synthetic execution failure.");
            var now = Now;
            if (clockChanged)
            {
                Interlocked.Increment(ref _clockResets);
                flow.ResetScheduleScan();
            }
            var actualPrevious = manual ? null : flow.RecordScheduleScan(now);
            if (plannedPrevious.HasValue && (!actualPrevious.HasValue || plannedPrevious.Value > actualPrevious.Value))
                actualPrevious = plannedPrevious;
            var snapshot = Online;
            var graph = _graphs[flow];
            var result = await PlcScanEngine.ScanWithCausesAsync(flow, node => Task.FromResult(Read(node)), (_, cause) =>
            {
                CauseAt = cause.TriggerTimes.FirstOrDefault().At;
                LastLog = cause.Logs.FirstOrDefault()?.Line;
                Interlocked.Exchange(ref _produced, Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref _outputWallTicks, DateTime.Now.Ticks);
                Interlocked.Increment(ref _actions);
                return Task.FromResult(new FlowActionResult { Ok = true, Message = "fixture output" });
            }, trackCauses: true, manual: manual, now: now, checkpoint: _ =>
            {
                Interlocked.Increment(ref _checkpoints);
                return Task.CompletedTask;
            }, graph: graph);
            if (manual) FlowRunner.ReportManualScan(flow);
            else
                result.NextScan = fixedCadence ? new(DateTime.MinValue) :
                    FlowScanSchedule.AfterScan(flow, graph, now, result.Triggered, () => snapshot != Online);
            return result;

            PlcSignal Read(FlowNode node)
            {
                if (node.Type == FlowNodeType.TrigSchedule) return PlcSchedule.Sample(flow, node, now, actualPrevious);
                if (node.Type == FlowNodeType.TrigManual) return manual;
                if (node.Type == FlowNodeType.TrigSessionOnline) return snapshot;
                if (node.Type != FlowNodeType.TrigLogMatch) return false;
                var batch = Volatile.Read(ref _log);
                return LogLatch.Scan(flow, node, batch.Lines, batch.Sequence, now, mutable: true,
                    new FlowLogSource(flow.AccountId, 0, _logSource));
            }
        }

        public void Dispose() => _runner?.Dispose();
    }

    private static async Task Main()
    {
        foreach (int count in new[] { 1, 10, 50 })
        {
            var fixedRate = await MeasureQuiet(count, fixedCadence: true);
            var planned = await MeasureQuiet(count, fixedCadence: false);
            Require(fixedRate.Scans == count * 180 && planned.Scans == 0, "Unchanged conditions scheduled full scans.");
            Require(planned.Bytes < fixedRate.Bytes, "Allocation reduction on quiet workflows.");
            Console.WriteLine($"quiet flows={count} ticks=180 full-scans fixed/planned={fixedRate.Scans}/{planned.Scans} allocated bytes={fixedRate.Bytes}/{planned.Bytes}");
        }
        CheckNextDueBoundaries();
        CheckCoopWake();
        await CheckScheduledReopen();
        CheckPreciseCatchUp();
        await CheckClockAndResume();
        await CheckManualDelay();
#if WINDOWS
        await CheckClockNotification();
#endif
        await CheckEventsAndDue();
        await CheckConcurrentBusyRelease();
        Console.WriteLine("Automation scheduler, PLC scan and event fixtures passed.");
    }

    private static async Task CheckManualDelay()
    {
        using var f = new Harness();
        var time = new DateTime(2040, 2, 3, 12, 0, 0);
        long timestamp = Stopwatch.GetTimestamp();
        var manual = Contact(FlowNodeType.TrigManual);
        var login = new FlowNode { Kind = FlowNodeKind.Action, Type = FlowNodeType.ActSessionLogin };
        var delay = new FlowNode { Kind = FlowNodeKind.Action, Type = FlowNodeType.ActDelay };
        delay.Set("seconds", "30");
        var flow = BuildFlow(manual, login, delay, Contact(FlowNodeType.TrigSessionOnline));
        f.Prepare(flow);
        f.Tick(time, timestamp);
        await f.Drain();
        await f.Manual(flow);
        await f.Drain();
        Require(f.Actions == 1 && flow.DelayUntil.GetValueOrDefault(delay.Id) == time.AddSeconds(30),
            "Manual scan did not hand the pending wait to the scheduler.");
        f.Online = true;
        f.Tick(time.AddSeconds(29), timestamp + 29 * Stopwatch.Frequency);
        await f.Drain();
        Require(f.Actions == 1, "An account change bypassed the delay.");
        f.Tick(time.AddSeconds(30), timestamp + 30 * Stopwatch.Frequency);
        await f.Drain();
        Require(f.Actions == 2 && f.CauseAt == time && flow.SatisfiedContacts.Count == 0,
            "Manual continuation lost the trigger, repeated login or missed its deadline.");
    }

    private static async Task<(int Scans, long Bytes)> MeasureQuiet(int count, bool fixedCadence)
    {
        using var f = new Harness(fixedCadence);
        var time = new DateTime(2040, 2, 3, 12, 0, 0);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
            f.Prepare(BuildFlow(i % 2 == 0 ? Calendar(time.AddHours(1)) : Contact(FlowNodeType.TrigSessionOnline)));
        for (int i = 0; i < 6; i++)
        {
            f.Tick(time.AddSeconds(i), start + Stopwatch.Frequency * i);
            await f.Drain();
        }
        int before = f.Scans;
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 6; i < 186; i++)
        {
            f.Tick(time.AddSeconds(i), start + Stopwatch.Frequency * i);
            await f.Drain();
        }
        Require(f.Actions == 0 && f.Checkpoints == 0, "An idle flow must not execute or write checkpoints.");
        return (f.Scans - before, GC.GetTotalAllocatedBytes(precise: true) - bytes);
    }

    private static void CheckNextDueBoundaries()
    {
        var now = new DateTime(2040, 2, 3, 3, 20, 0);
        var timer = Contact(FlowNodeType.TrigInterval);
        timer.Set("intervalSeconds", "120");
        var flow = BuildFlow(timer);
        flow.EnsurePlcModel();
        flow.ContactPulseAt[timer.Id] = now;
        var graph = new PlcExecutionGraph(flow);
        Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == now.AddMinutes(2), "Interval uses the previous pulse deadline.");
        flow.DelayUntil[flow.Nodes[^1].Id] = now.AddSeconds(15);
        Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == now.AddSeconds(15), "A pending wait can expire before the next pulse.");
        flow.DelayUntil["missing-legacy-node"] = now.AddSeconds(3);
        Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == now.AddSeconds(15), "A stale persisted wait must not wake a removed node.");

        var range = Contact(FlowNodeType.CondTimeRange);
        range.Set("from", "03:21");
        range.Set("to", "03:23");
        flow = BuildFlow(range);
        flow.EnsurePlcModel();
        graph = new PlcExecutionGraph(flow);
        Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == now.AddMinutes(1), "Range begins at its opening boundary.");
        Require(FlowScanSchedule.AfterScan(flow, graph, now.AddMinutes(1), false).At == now.AddMinutes(3).AddTicks(1),
            "The end boundary is inclusive.");
        var end = flow.Nodes[^1];
        end.Kind = FlowNodeKind.Terminate;
        end.Type = FlowNodeType.ActEndFlow;
        end.DayBoundaryHour = 4;
        PlcLogic.SetEndToday(flow, end, now, enabled: false);
        graph = new PlcExecutionGraph(flow);
        Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == now.Date.AddHours(4),
            "An independent completed path wakes at its own local business-day boundary.");
    }

    private static void CheckCoopWake()
    {
        var now = new DateTime(2040, 2, 3, 4, 35, 27, 120);
        foreach (var type in new[] { FlowNodeType.CondBgiTaskCompleted, FlowNodeType.CondCoopLogAfterBulk,
            FlowNodeType.CondCoopHostFinished, FlowNodeType.CondCoopHostFailed })
        {
            var contact = Contact(type);
            contact.Set("task", "upstream");
            var flow = BuildFlow(contact);
            var graph = new PlcExecutionGraph(flow);
            Require(FlowScanSchedule.AfterScan(flow, graph, now, false).At == DateTime.MaxValue,
                "A cooperative condition cannot poll before its upstream task.");
            flow.ActionResults["upstream"] = new() { Ok = true };
            var next = FlowScanSchedule.AfterScan(flow, graph, now, false);
            Require(next.At == FlowScanSchedule.NextSecond(now) && next.Wake == (FlowWake.Logs | FlowWake.Accounts),
                "Verified upstream tasks wake on changes with a next-second fallback.");
        }
    }

    private static async Task CheckScheduledReopen()
    {
        foreach (var hour in new[] { 0, 4 })
        {
            var boundary = new DateTime(2040, 2, 4, hour, 0, 0);
            using var f = new Harness();
            var flow = BuildFlow(Calendar(boundary));
            var end = new FlowNode { Kind = FlowNodeKind.Terminate, Type = FlowNodeType.ActEndFlow, DayBoundaryHour = hour };
            flow.Edges.Add(new() { From = flow.Nodes[^1].Id, To = end.Id });
            flow.Nodes.Add(end);
            f.Prepare(flow);
            PlcLogic.SetEndToday(flow, end, boundary.AddSeconds(-10), enabled: false);
            long timestamp = Stopwatch.GetTimestamp();
            for (int second = -10; second <= 2; second++)
            {
                f.Tick(boundary.AddSeconds(second).AddMilliseconds(250), timestamp + Stopwatch.Frequency * second);
                await f.Drain();
            }
            Require(f.Actions == 1 && f.CauseAt == boundary,
                $"A continuously running strict schedule was lost as its END reopened at {hour}:00.");
        }
    }

    private static void CheckPreciseCatchUp()
    {
        var at = new DateTime(2040, 2, 3, 23, 59, 55);
        var node = Calendar(at);
        node.Set("recurrence", "once");
        node.Set("startDate", "2040-02-03");
        node.Set("catchUpSeconds", "86410");
        var flow = BuildFlow(node);
        var limit = at.AddSeconds(86410);
        Require(PlcSchedule.Sample(flow, node, limit).TriggerAt == at && PlcSchedule.Next(flow, node, limit)?.At == at,
            "A seconds-based catch-up window may span multiple local dates, including its exact deadline.");
        Require(!PlcSchedule.Sample(flow, node, limit.AddTicks(1)).Value, "An expired occurrence cannot run.");
        flow.CreatedAt = at.AddTicks(1);
        Require(!PlcSchedule.Sample(flow, node, limit).Value, "An occurrence before creation cannot run.");
        flow.CreatedAt = null;
        node.Set("recurrence", "daily");
        Require(PlcSchedule.Sample(flow, node, limit).TriggerAt == at.AddDays(1), "Only the latest missed slot should run.");
        PlcSchedule.MarkTriggered(flow, node, at.AddDays(1));
        Require(!PlcSchedule.Sample(flow, node, limit).Value, "Restart cannot replay a consumed slot.");

        foreach (var recurrence in new[] { "weekly", "monthly", "yearly", "intervalDays" })
        {
            var periodic = Calendar(at);
            periodic.Set("recurrence", recurrence);
            periodic.Set("weekDays", ((int)at.DayOfWeek).ToString(CultureInfo.InvariantCulture));
            periodic.Set("month", "2");
            periodic.Set("dayOfMonth", "3");
            periodic.Set("startDate", "2040-01-28");
            periodic.Set("intervalDays", "3");
            periodic.Set("catchUpSeconds", "86410");
            periodic.Set("stepSeconds", "10");
            var shifted = BuildFlow(periodic);
            shifted.ScheduleFireCount[periodic.Id] = 1;
            var signal = PlcSchedule.Sample(shifted, periodic, limit.AddSeconds(10));
            Require(signal.ScheduleDay == at.Date && signal.TriggerAt == at.AddSeconds(10),
                $"A {recurrence} task shifted past midnight must consume the original schedule date.");
        }
        var hourly = Calendar(at);
        hourly.Set("catchUpHours", "24");
        Require(!PlcSchedule.Sample(BuildFlow(hourly), hourly, at.AddSeconds(10)).Value,
            "Legacy hour-based catch-up must still stop at midnight.");
    }

    private static async Task CheckClockAndResume()
    {
        var time = new DateTime(2040, 2, 3, 12, 0, 0);
        long timestamp = Stopwatch.GetTimestamp();
        using (var f = new Harness())
        {
            var manual = BuildFlow(Contact(FlowNodeType.TrigManual));
            var scheduled = BuildFlow(Calendar(time.AddSeconds(5)));
            f.Prepare(scheduled);
            f.Prepare(manual);
            f.Tick(time, timestamp);
            await f.Drain();
            scheduled.ToggleAutomaticRun();
            f.Tick(time.AddSeconds(1), timestamp + Stopwatch.Frequency);
            await f.Drain();
            Require(f.Scans == 2, "Pausing a flow must not dispatch it.");
            scheduled.ToggleAutomaticRun();
            f.Tick(time.AddSeconds(2), timestamp + Stopwatch.Frequency * 2);
            await f.Drain();
            Require(f.Scans == 3, "Resuming must refresh the schedule before its next deadline.");
            f.Tick(time.AddSeconds(4).AddMilliseconds(250), timestamp + Stopwatch.Frequency * 4);
            await f.Drain();
            f.Tick(time.AddSeconds(5).AddMilliseconds(250), timestamp + Stopwatch.Frequency * 5);
            await f.Drain();
            Require(f.Actions == 1 && f.CauseAt == time.AddSeconds(5), "Strict continuous calendar occurrence was lost.");
            await f.Manual(manual);
            Require(f.Actions == 2, "Manual flow must start immediately independent of automatic deadlines.");
            await f.Drain();
            var runner = f.Runner;
            runner.Start();
            Require(TickHub.Subscribers == 1, "Repeated start duplicated subscription.");
            runner.Stop();
            runner.Stop();
            Require(TickHub.Subscribers == 0, "Repeated stop leaked subscription.");
            runner.Start();
            f.Tick(time.AddSeconds(7), timestamp + Stopwatch.Frequency * 7);
            await f.Drain();
            Require(TickHub.Subscribers == 1 && f.Actions == 2, "Restart must not duplicate the strict calendar or manual run.");
        }
        using (var f = new Harness())
        {
            f.Prepare(BuildFlow(Calendar(time.AddSeconds(20))));
            f.Tick(time, timestamp);
            await f.Drain();
            f.Tick(time.AddSeconds(21), timestamp + Stopwatch.Frequency);
            await f.Drain();
            Require(f.ClockResets >= 2 && f.Actions == 0, "A wall-clock jump cannot manufacture strict catch-up.");
            f.Tick(time.AddSeconds(19), timestamp + Stopwatch.Frequency * 2);
            await f.Drain();
            f.Tick(time.AddSeconds(20).AddMilliseconds(100), timestamp + Stopwatch.Frequency * 3);
            await f.Drain();
            Require(f.Actions == 1 && f.CauseAt == time.AddSeconds(20), "A wall clock rewound before the due point must re-plan it.");
        }
    }

#if WINDOWS
    private static async Task CheckClockNotification()
    {
        using var f = new Harness();
        f.Prepare(BuildFlow(Calendar(DateTime.Now.AddHours(1))));
        f.Tick();
        await f.Drain();
        int before = f.ClockResets;
        // Deliver the Windows callback without changing the host clock or time zone.
        var callback = typeof(ScheduleRunner).GetMethod("OnSystemClockChanged",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Windows time notification callback unavailable.");
        callback.Invoke(f.Runner, [null, EventArgs.Empty]);
        await Await(() => f.ClockResets > before);
        await f.Drain();
        Require(f.Actions == 0, "A clock notification must replan without forcing a future action.");
    }
#endif

    private static async Task CheckEventsAndDue()
    {
        using var f = new Harness();
        DateTime initial = DateTime.Now;
        DateTime due = initial.AddTicks(-initial.Ticks % TimeSpan.TicksPerSecond).AddSeconds(2);
        var calendar = Calendar(due);
        var log = Contact(FlowNodeType.TrigLogMatch, FlowLogicOp.AND);
        log.Set("pattern", "fixture pulse");
        log.Set("withinSeconds", "1");
        var flow = BuildFlow(calendar, log);
        var account = BuildFlow(Contact(FlowNodeType.TrigSessionOnline));
        f.Prepare(flow);
        f.Prepare(account);
        f.Tick();
        await f.Drain();
        var untilEvent = due.AddMilliseconds(-180) - DateTime.Now;
        if (untilEvent > TimeSpan.Zero) await Task.Delay(untilEvent);
        long origin = Stopwatch.GetTimestamp();
        int scans = f.Scans;
        f.PublishLog("fixture pulse", DateTime.Now, 1);
        await Await(() => f.Scans > scans);
        double eventLatency = Stopwatch.GetElapsedTime(origin, f.LastStarted).TotalMilliseconds;
        await f.Drain();
        Require(f.Actions == 0, "A log event cannot execute before the calendar condition.");
        var wait = due.AddMilliseconds(80) - DateTime.Now;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        f.Tick();
        await f.Drain();
        double dueLatency = (f.OutputWallTime - due).TotalMilliseconds;
        Require(f.Actions == 1 && f.CauseAt == due && f.LastLog == "fixture pulse", "Mixed 1-second log pulse must survive the next due tick.");
        f.Online = true;
        origin = Stopwatch.GetTimestamp();
        AccountStateCenter.Publish();
        await Await(() => f.Actions == 2);
        double accountLatency = Stopwatch.GetElapsedTime(origin, f.LastProduced).TotalMilliseconds;
        await f.Drain();
        f.Online = false;
        // The account event is sometimes suppressed when the window is hidden.
        f.Tick();
        await f.Drain();
        Require(f.Actions == 2, "Unannounced account transition must be sampled without duplicate execution.");
        Console.WriteLine($"mixed log wake={eventLatency:F1} ms, scheduled output={dueLatency:F1} ms after due (80 ms synthetic tick delay), account wake={accountLatency:F1} ms; outputs=2; checkpoint callbacks={f.Checkpoints}");
    }

    private static async Task CheckConcurrentBusyRelease()
    {
        using var f = new Harness();
        f.Prepare(BuildFlow(Contact(FlowNodeType.TrigSessionOnline)));
        var held = f.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Tick();
        await Await(() => f.Scans == 1);
        Parallel.For(0, 60, _ => f.Runner.DispatchAt(DateTime.Now, Stopwatch.GetTimestamp()));
        Require(f.Scans == 1 && WorkingSetTrim.Busy == 1, "Atomic scheduling reservation failed.");
        f.Runner.Stop();
        f.Runner.Start();
        f.Tick();
        Require(f.Scans == 1, "Restart overlapped the in-flight run.");
        held.SetResult();
        f.Hold = null;
        await f.Drain();
        Require(WorkingSetTrim.Busy == 0, "Busy count leaked after a stopped generation.");
        f.ThrowOnRun = true;
        f.Tick();
        await f.Drain();
        Require(WorkingSetTrim.Busy == 0 && f.Scans == 2, "An exception must release the flow and busy count.");
        f.ThrowOnRun = false;
        f.ValidationErrors = 1;
        int warnings = LogBus.Warnings;
        // Move beyond the failure retry time without waiting on the wall clock.
        f.Tick(DateTime.Now.AddSeconds(2));
        await f.Drain();
        for (int i = 0; i < 4; i++) { f.Tick(); await f.Drain(); }
        Require(LogBus.Warnings == warnings + 1 && WorkingSetTrim.Busy == 0, "Invalid flow warnings or busy count repeated.");
    }

    private static AutomationFlow BuildFlow(params FlowNode[] contacts)
    {
        var flow = new AutomationFlow { Enabled = true, EngineVersion = 2, AccountId = "fixture" };
        flow.Nodes.AddRange(contacts);
        flow.Nodes.Add(new() { Kind = FlowNodeKind.Action, Type = FlowNodeType.ActLaunchProcess });
        for (int i = 1; i < flow.Nodes.Count; i++)
            flow.Edges.Add(new() { From = flow.Nodes[i - 1].Id, To = flow.Nodes[i].Id });
        return flow;
    }

    private static FlowNode Contact(FlowNodeType type, FlowLogicOp logic = FlowLogicOp.LD)
        => new() { Kind = FlowNodeKind.Condition, Type = type, Logic = logic };

    private static FlowNode Calendar(DateTime due)
    {
        var node = Contact(FlowNodeType.TrigSchedule);
        node.Set("time", due.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        return node;
    }

    private static async Task Await(Func<bool> ready)
    {
        var limit = Stopwatch.StartNew();
        while (!ready())
        {
            if (limit.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException("Fixture did not observe the expected signal.");
            await Task.Delay(1);
        }
    }

    private static void Require(bool valid, string failure)
    {
        if (!valid) throw new InvalidOperationException(failure);
    }
}
