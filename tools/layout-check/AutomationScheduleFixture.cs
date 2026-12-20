using System.Runtime.InteropServices;
using SoulLink.Models;

namespace SoulLink.Models
{
    public sealed class AppConfig
    {
        public List<AutomationFlow> Automations { get; } = [];
    }
}

namespace SoulLink.Services
{
    // The scheduler checks this receipt when deciding whether to wake for reconciliation.
    internal static class CoopMainOnlinePlan
    {
        internal const string RunAfterHostedRide = "coop-after-hosted-ride";
    }

    public static class FlowRunner
    {
        internal static event Action<AutomationFlow>? ManualScanCompleted;
        internal static void ReportManualScan(AutomationFlow flow) => ManualScanCompleted?.Invoke(flow);
        internal static bool TryEditIdleFlow(string id, Action action) { action(); return true; }
        internal static Task<RunResult> RunScheduledAsync(AutomationFlow flow, int session, AppConfig config, DateTime? sample, bool changed)
            => throw new InvalidOperationException("Supply the fixture executor.");
        internal static AutomationFlow[] SnapshotScheduleFlows(AppConfig cfg, AutomationFlow[] previous)
            => previous.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(cfg.Automations)) ? previous : cfg.Automations.ToArray();

        public sealed class RunResult
        {
            public bool Triggered;
            public bool Passed;
            internal bool OutcomeUnknown;
            public string Message = "";
            public List<string> Steps = [];
            public Dictionary<string, bool> ContactLit { get; } = new(StringComparer.OrdinalIgnoreCase);
            internal FlowScanSchedule? NextScan;
            internal string? ValidationError = null;
        }
    }

    internal static class TickHub
    {
        private sealed class Registration : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref _subscribers);
        }

        private static int _subscribers;
        public static int Subscribers => Volatile.Read(ref _subscribers);
        public static IDisposable RegisterBackground(string key, int seconds, Action tick)
        {
            Interlocked.Increment(ref _subscribers);
            return new Registration();
        }
    }

    internal static class BgiLogCenter
    {
        public static event Action? Changed;
        public static void Publish() => Changed?.Invoke();
    }

    internal static class AccountStateCenter
    {
        internal sealed record State(int SessionId);
        public static event Action? Changed;
        public static State? Get(string id) => null;
        public static void Publish() => Changed?.Invoke();
    }

    internal static class WorkingSetTrim
    {
        private static int _busy;
        public static int Busy => Volatile.Read(ref _busy);
        public static void BeginTask() => Interlocked.Increment(ref _busy);
        public static void EndTask() => Interlocked.Decrement(ref _busy);
    }

    internal enum LogLevel { Ok, Info }

    internal static class LogBus
    {
        private static int _warnings;
        public static int Warnings => Volatile.Read(ref _warnings);
        public static void Warn(string message, string detail) => Interlocked.Increment(ref _warnings);
        public static void Write(LogLevel level, string message, string detail) { }
        public static void Error(string message, string detail = "") { }
    }
}
