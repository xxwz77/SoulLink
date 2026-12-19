using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using SoulLink.Models;
using System.Threading;

namespace SoulLink.Services
{
    /// <summary>
    /// 全局自动化调度器。窗口重建沿用同一个实例。
    /// </summary>
    public static class ScheduleRunnerHost
    {
        private static ScheduleRunner? _instance;
        private static readonly Lock _lock = new();

        /// <summary>
        /// 全局取消：应用退出时置位。
        /// 正在跑的流程会尽快中止，不再往下执行节点。
        /// </summary>
        public static readonly System.Threading.CancellationTokenSource ShutdownCts
            = new System.Threading.CancellationTokenSource();

        public static bool IsShuttingDown => ShutdownCts.IsCancellationRequested;

        public static void StartOnce(Func<AppConfig> getter)
        {
            lock (_lock)
            {
                if (IsShuttingDown) return;
                if (_instance != null) { _instance.Start(); return; }
                _instance = new ScheduleRunner(getter);
            }
        }

        public static void Shutdown()
        {
            lock (_lock)
            {
                try { ShutdownCts.Cancel(); } catch { }   // 中断正在执行的流程
                try { _instance?.Dispose(); } catch { }
                _instance = null;
            }
        }
    }

    [Flags]
    internal enum FlowWake { None = 0, Accounts = 1, Logs = 2 }

    internal readonly record struct FlowScanSchedule(DateTime At, DateTime? CalendarAt = null, FlowWake Wake = FlowWake.None,
        Func<bool>? AccountInputsChanged = null, DateTime? HoldEventsUntil = null)
    {
        internal static DateTime NextSecond(DateTime time) => time.AddTicks(TimeSpan.TicksPerSecond - time.Ticks % TimeSpan.TicksPerSecond);

        // Keep bounded checks for notifications which may be suppressed or incomplete.
        internal static FlowScanSchedule AfterScan(AutomationFlow flow, PlcExecutionGraph graph, DateTime now, bool triggered,
            Func<bool>? accountInputsChanged = null)
        {
            DateTime nextSecond = NextSecond(now);
            DateTime due = triggered ? nextSecond : DateTime.MaxValue;
            DateTime? calendar = null;
            FlowWake wake = FlowWake.None;
            var blocked = PlcLogic.BlockedPaths(flow, now, graph.Paths);
            foreach (var end in graph.Ends)
            {
                if (!PlcLogic.IsEndComplete(flow, end, now)) continue;
                var reopen = PlcLogic.BusinessDay(now, end.DayBoundaryHour).AddDays(1).AddHours(end.DayBoundaryHour);
                Earlier(reopen);
                // A strict timer can coincide with END reopening. Retain the continuous tick
                // sample even when this branch was asleep for the entire business day.
                foreach (var node in graph.Contacts)
                {
                    if (node.Type != FlowNodeType.TrigSchedule || !graph.Paths[end.Id].Contains(node.Id)) continue;
                    if (PlcSchedule.Next(flow, node, reopen) is { } next && next.At >= reopen &&
                        (calendar == null || next.At < calendar))
                        calendar = next.At;
                }
            }
            foreach (var node in graph.Contacts)
            {
                if (blocked.Contains(graph.Paths[node.Id])) continue;
                switch (node.Type)
                {
                    case FlowNodeType.TrigSchedule:
                        if (PlcSchedule.Next(flow, node, now) is { } occurrence)
                        {
                            if (calendar == null || occurrence.At < calendar) calendar = occurrence.At;
                            Earlier(occurrence.At);
                        }
                        FollowPulse(node);
                        break;
                    case FlowNodeType.TrigInterval:
                        int interval = Math.Max(1, node.GetInt("intervalSeconds", 600));
                        if (flow.ContactPulseAt.TryGetValue(node.Id, out var last))
                            Earlier(last.Ticks > DateTime.MaxValue.Ticks - (long)interval * TimeSpan.TicksPerSecond
                                ? DateTime.MaxValue : last.AddSeconds(interval));
                        else Earlier(nextSecond);
                        FollowPulse(node);
                        break;
                    case FlowNodeType.CondTimeRange:
                        if (TimeSpan.TryParse(node.Get("from", "00:00"), out var from) && from >= TimeSpan.Zero && from.TotalDays < 1 &&
                            TimeSpan.TryParse(node.Get("to", "23:59"), out var to) && to >= TimeSpan.Zero && to.TotalDays < 1)
                        {
                            NextDayTime(from);
                            NextDayTime(to.Add(TimeSpan.FromTicks(1)));
                        }
                        else Earlier(nextSecond);
                        break;
                    case FlowNodeType.CondCompare:
                        if (node.Get("left", "now") is "now" or "nowTime")
                            Earlier(now.AddTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute));
                        break;
                    case FlowNodeType.TrigLogMatch:
                    case FlowNodeType.TrigScriptGroup:
                    case FlowNodeType.CondScriptGroupState:
                    case FlowNodeType.CondLogContains:
                    case FlowNodeType.CondLogMissing:
                    case FlowNodeType.CondLogHasError:
                        wake |= FlowWake.Logs | FlowWake.Accounts;
                        Earlier(nextSecond);
                        break;
                    case FlowNodeType.CondBgiTaskCompleted:
                    case FlowNodeType.CondCoopLogAfterBulk:
                    case FlowNodeType.CondCoopHostFinished:
                    case FlowNodeType.CondCoopHostFailed:
                        if (flow.ActionResults.TryGetValue(node.Get("task"), out var upstream) && upstream.Ok)
                        {
                            wake |= FlowWake.Logs | FlowWake.Accounts;
                            Earlier(nextSecond);
                        }
                        break;
                    case var type when IsAccountContact(type):
                        wake |= FlowWake.Accounts;
                        if (accountInputsChanged == null) Earlier(nextSecond);
                        break;
                    case FlowNodeType.TrigManual:
                        // A manual run can also leave a negated manual contact or a wait to reset.
                        break;
                    case FlowNodeType.CondChoice:
                    case FlowNodeType.CondLastResult:
                        break;
                    default:
                        // Window/process queries and time-sensitive live state have no complete notification.
                        wake |= FlowWake.Accounts;
                        Earlier(nextSecond);
                        break;
                }
            }
            foreach (var (node, until) in flow.DelayUntil)
            {
                if (graph.Paths.TryGetValue(node, out var path) && !blocked.Contains(path) && !flow.ActionResults.ContainsKey(node)) Earlier(until);
            }
            if (flow.RunningActions.Any(item => item.Value.IsUnconfirmed &&
                    (graph.Find(item.Key)?.Type == FlowNodeType.ActCoopWaitRoomJoin ||
                     item.Key == CoopMainOnlinePlan.RunAfterHostedRide && item.Value.BgiRun != null)))
                Earlier(now.AddSeconds(15));
            return new(due, calendar, wake, accountInputsChanged, triggered ? nextSecond : null);

            void Earlier(DateTime candidate)
            {
                // An unresolved catch-up condition can remain due for several scans.
                if (candidate <= now) candidate = nextSecond;
                if (candidate < due) due = candidate;
            }
            void NextDayTime(TimeSpan time)
            {
                DateTime next = now.Date.Add(time);
                Earlier(next > now ? next : next.AddDays(1));
            }
            void FollowPulse(FlowNode node)
            {
                if (flow.RuntimeStates.TryGetValue(node.Id, out var state) && state.Available && state.Value != node.Negated)
                    Earlier(nextSecond);
            }
        }
        internal static bool IsAccountContact(FlowNodeType type) => type is FlowNodeType.TrigSessionOnline
            or FlowNodeType.CondSessionState or FlowNodeType.CondBgiRunning or FlowNodeType.TrigDogfoodRoute
            or FlowNodeType.CondDogfoodRoute;
    }

    public sealed class ScheduleRunner : IDisposable
    {
        public const int TickSeconds = 1;

        private sealed class Entry(AutomationFlow flow)
        {
            public AutomationFlow Flow { get; } = flow;
            public FlowScanSchedule Plan = new(DateTime.MinValue);
            public bool Eligible;
            public long AccountVersion;
            public long LogVersion;
            public long ClockVersion;
        }

        private readonly Func<AppConfig> _configGetter;
        private readonly Func<AutomationFlow, int, AppConfig, DateTime?, bool, Task<FlowRunner.RunResult>> _run;
        private readonly Lock _sync = new();
        private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _invalidLogged = new(StringComparer.OrdinalIgnoreCase);
        private AutomationFlow[] _flows = [];
        private Entry[] _entries = [];
        private volatile IDisposable? _tickSub;
        private bool _disposed;
        private int _queued;
        private bool _startupCleaned;
        private int _generation;
        private long _accountVersion, _logVersion, _clockVersion;
        private volatile FlowWake _activeWake;
        private DateTime? _lastTick;
        private long _lastTimestamp;
#if WINDOWS
        private int _clockSignals;
        private const int SystemClockChanged = 1;
        private const int RegionalSettingsChanged = 2;
#endif

        public ScheduleRunner(Func<AppConfig> configGetter) : this(configGetter, FlowRunner.RunScheduledAsync) { }

        internal ScheduleRunner(Func<AppConfig> configGetter,
            Func<AutomationFlow, int, AppConfig, DateTime?, bool, Task<FlowRunner.RunResult>> run)
        {
            _configGetter = configGetter;
            _run = run;
            Start();
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed || _tickSub != null || ScheduleRunnerHost.IsShuttingDown) return;
                _lastTick = null;
                _clockVersion++;
                _tickSub = TickHub.RegisterBackground("ScheduleRunner", TickSeconds, Tick);
                AccountStateCenter.Changed += AccountChanged;
                BgiLogCenter.Changed += LogsChanged;
                FlowRunner.ManualScanCompleted += ManualScan;
#if WINDOWS
                try
                {
                    Microsoft.Win32.SystemEvents.TimeChanged += OnSystemClockChanged;
                    Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnRegionalSettingsChanged;
                }
                catch (InvalidOperationException)
                {
                    // A noninteractive host may not have a system message pump.
                    // The shared tick still detects discontinuities in the sampled wall clock.
                }
#endif
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (_tickSub == null) return;
                AccountStateCenter.Changed -= AccountChanged;
                BgiLogCenter.Changed -= LogsChanged;
                FlowRunner.ManualScanCompleted -= ManualScan;
#if WINDOWS
                Microsoft.Win32.SystemEvents.TimeChanged -= OnSystemClockChanged;
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnRegionalSettingsChanged;
#endif
                _tickSub.Dispose();
                _tickSub = null;
                _activeWake = FlowWake.None;
                _generation++;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                Stop();
            }
        }

        private void AccountChanged() => Signal(FlowWake.Accounts);
        private void LogsChanged() => Signal(FlowWake.Logs);

        private void Signal(FlowWake wake)
        {
            // Publishers may hold data or configuration locks. Only mark work here.
            if (_tickSub == null) return;
            if ((wake & FlowWake.Accounts) != 0) Interlocked.Increment(ref _accountVersion);
            if ((wake & FlowWake.Logs) != 0) Interlocked.Increment(ref _logVersion);
            if ((_activeWake & wake) != 0) QueueWake();
        }

        private void ManualScan(AutomationFlow flow)
        {
            lock (_sync)
            {
                if (_tickSub == null) return;
                foreach (var entry in _entries)
                    if (ReferenceEquals(entry.Flow, flow))
                    {
                        entry.Plan = entry.Plan with { At = DateTime.MinValue };
                        QueueWake();
                        break;
                    }
            }
        }

        private void QueueWake()
        {
            if (Interlocked.CompareExchange(ref _queued, 1, 0) != 0) return;
            if (!ThreadPool.UnsafeQueueUserWorkItem(static runner => runner.PumpWake(), this, preferLocal: false))
                Volatile.Write(ref _queued, 0);
        }

#if WINDOWS
        private void OnSystemClockChanged(object? sender, EventArgs args) => SignalClock(SystemClockChanged);

        private void OnRegionalSettingsChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs args)
        {
            if (args.Category is Microsoft.Win32.UserPreferenceCategory.Locale or Microsoft.Win32.UserPreferenceCategory.General)
                SignalClock(RegionalSettingsChanged);
        }

        private void SignalClock(int signal)
        {
            if (_tickSub == null) return;
            Interlocked.Or(ref _clockSignals, signal);
            QueueWake();
        }

        private void ApplyClockNotifications()
        {
            var signals = Interlocked.Exchange(ref _clockSignals, 0);
            if (signals == 0) return;

            // DateTime.Now also uses the cached Windows timezone data.
            var previousZone = TimeZoneInfo.Local;
            TimeZoneInfo.ClearCachedData();
            if ((signals & SystemClockChanged) != 0 || !previousZone.Equals(TimeZoneInfo.Local))
            {
                _clockVersion++;
                _lastTick = null;
            }
        }
#endif

        private void PumpWake() => Pump(tick: false);
        private void Tick() => Pump(tick: true);

        private void Pump(bool tick)
        {
            lock (_sync)
            {
                if (!tick) Volatile.Write(ref _queued, 0);
                if (_tickSub == null) return;
#if WINDOWS
                ApplyClockNotifications();
#endif
                Dispatch(DateTime.Now, Stopwatch.GetTimestamp(), tick);
            }
        }

        internal bool IsIdle
        {
            get { lock (_sync) return _running.Count == 0 && Volatile.Read(ref _queued) == 0; }
        }

        internal void DispatchAt(DateTime now, long timestamp)
        {
            lock (_sync) Dispatch(now, timestamp, tick: true);
        }

        private void Dispatch(DateTime now, long timestamp, bool tick)
        {
            if (_tickSub == null || ScheduleRunnerHost.IsShuttingDown) return;
            try
            {
                DateTime? previous = _lastTick;
                if (previous.HasValue &&
                    Math.Abs((now - previous.Value - Stopwatch.GetElapsedTime(_lastTimestamp, timestamp)).TotalSeconds) > 0.5)
                {
                    _clockVersion++;
                    _lastTick = previous = null;
                }
                if (tick || _lastTick == null)
                {
                    _lastTick = now;
                    _lastTimestamp = timestamp;
                }
                var cfg = _configGetter();
                if (cfg == null) return;
                var flows = FlowRunner.SnapshotScheduleFlows(cfg, _flows);
                if (!ReferenceEquals(flows, _flows)) RefreshEntries(flows);
                if (!_startupCleaned)
                {
                    _startupCleaned = true;
                    foreach (var flow in _flows)
                        FlowRunner.TryEditIdleFlow(flow.Id, () => { flow.EnsurePlcModel(); flow.Disarm(); });
                }
                FlowWake activeWake = FlowWake.None;
                long accountVersion = Interlocked.Read(ref _accountVersion);
                long logVersion = Interlocked.Read(ref _logVersion);
                foreach (var entry in _entries)
                {
                    var flow = entry.Flow;
                    if (!flow.Enabled || flow.Paused)
                    {
                        entry.Eligible = false;
                        continue;
                    }

                    var plan = entry.Plan;
                    activeWake |= plan.Wake;
                    bool clockChanged = entry.ClockVersion != _clockVersion;
                    bool needsNewSample = plan.CalendarAt.HasValue && !flow.HasScheduleScan;
                    bool allowWake = plan.HoldEventsUntil == null || now >= plan.HoldEventsUntil.Value;
                    bool accountChanged = allowWake && (plan.Wake & FlowWake.Accounts) != 0
                        && (entry.AccountVersion != accountVersion || tick && plan.AccountInputsChanged != null)
                        && (plan.AccountInputsChanged?.Invoke() ?? true);
                    bool wake = accountChanged || (allowWake && (plan.Wake & FlowWake.Logs) != 0 && entry.LogVersion != logVersion);
                    if (entry.Eligible && plan.At > now && !clockChanged && !needsNewSample && !wake &&
                        !flow.RunResetRequested && flow.ToggleTodayRequested == null)
                    {
                        if (allowWake) entry.AccountVersion = accountVersion;
                        continue;
                    }
                    if (!_running.Add(flow.Id)) continue;

                    // A cached calendar deadline crossed during normal ticks is equivalent to a
                    // continuous time sample. A clock step or a long pause must use actual catch-up rules.
                    DateTime? scheduleSample = !clockChanged && !needsNewSample && entry.Eligible && previous is { } before &&
                        plan.CalendarAt is { } calendar && before < calendar && calendar <= now &&
                        now - before <= TimeSpan.FromSeconds(5) ? before : null;
                    entry.Eligible = true;
                    entry.AccountVersion = accountVersion;
                    entry.LogVersion = logVersion;
                    entry.ClockVersion = _clockVersion;
                    QueueRun(entry, cfg, _generation, scheduleSample, clockChanged);
                }
                _activeWake = activeWake;
            }
            catch (Exception ex) { LogBus.Error("定时调度异常：" + ex.Message); }
        }

        private void RefreshEntries(AutomationFlow[] flows)
        {
            var prior = new Dictionary<AutomationFlow, Entry>();
            foreach (var entry in _entries) prior.TryAdd(entry.Flow, entry);
            _flows = flows;
            _entries = Array.ConvertAll(flows, flow => prior.GetValueOrDefault(flow) ?? new Entry(flow));
            _invalidLogged.RemoveWhere(id => !Array.Exists(flows, flow => string.Equals(flow.Id, id, StringComparison.OrdinalIgnoreCase)));
        }

        private void QueueRun(Entry entry, AppConfig cfg, int generation, DateTime? scheduleSample, bool clockChanged)
        {
            try { _ = Task.Run(() => RunAsync(entry, cfg, generation, scheduleSample, clockChanged)); }
            catch { _running.Remove(entry.Flow.Id); throw; }
        }

        private async Task RunAsync(Entry entry, AppConfig cfg, int generation, DateTime? scheduleSample, bool clockChanged)
        {
            var flow = entry.Flow;
            bool busy = false;
            try
            {
                lock (_sync)
                    if (generation != _generation || _tickSub == null || !flow.Enabled || flow.Paused) return;
                WorkingSetTrim.BeginTask();
                busy = true;
                int sid = AccountStateCenter.Get(flow.AccountId)?.SessionId ?? 0;
                var result = await _run(flow, sid, cfg, scheduleSample, clockChanged).ConfigureAwait(false);
                bool logInvalid;
                lock (_sync)
                {
                    if (generation == _generation)
                    {
                        entry.Plan = result.NextScan ?? entry.Plan with { At = FlowScanSchedule.NextSecond(DateTime.Now) };
                        _activeWake |= entry.Plan.Wake;
                    }
                    logInvalid = result.ValidationError != null ? _invalidLogged.Add(flow.Id) : false;
                    if (result.NextScan.HasValue && result.ValidationError == null) _invalidLogged.Remove(flow.Id);
                }
                if (logInvalid)
                    LogBus.Warn("自动化「" + flow.DisplayName + "」结构不完整，已跳过", result.ValidationError!);
                if (result.Triggered)
                    LogBus.Write(result.Passed ? LogLevel.Ok : LogLevel.Info,
                        "自动化「" + flow.DisplayName + "」" + (result.OutcomeUnknown ? "结果待确认" : result.Passed ? "已执行" : "执行未全部成功"),
                        result.Message + "\n" + string.Join("\n", result.Steps));
            }
            catch (Exception ex)
            {
                lock (_sync)
                    entry.Plan = entry.Plan with { At = FlowScanSchedule.NextSecond(DateTime.Now) };
                LogBus.Error("自动化「" + flow.DisplayName + "」异常：" + ex.Message);
            }
            finally
            {
                try { if (busy) WorkingSetTrim.EndTask(); }
                finally
                {
                    lock (_sync)
                    {
                        _running.Remove(flow.Id);
                        if (_tickSub != null && ((entry.Plan.Wake & FlowWake.Accounts) != 0 && entry.AccountVersion != Interlocked.Read(ref _accountVersion) ||
                            (entry.Plan.Wake & FlowWake.Logs) != 0 && entry.LogVersion != Interlocked.Read(ref _logVersion))) QueueWake();
                    }
                }
            }
        }
    }
}
