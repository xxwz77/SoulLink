using System;
using System.Threading;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal static class CoopExecutorActivity
{
    internal const string Guest = ExecutionDiagnostics.Guest;
    internal const string Solo = ExecutionDiagnostics.Solo;
    internal const string Pots = ExecutionDiagnostics.Pots;
    internal const string ReleaseAction = "轻量执行器 · 退队核验";
    internal const string GuestAction = "轻量执行器 · 正式占位";
    internal const string LegacySoloAction = "轻量执行器 · 单人调试";
    internal const string SeatDebugAction = "轻量执行器 · 占位调试";
    internal const string PotDebugAction = "轻量执行器 · 盗罐单人调试";
    internal const string PotsAction = "轻量执行器 · 盗罐";

    internal static string ActionFor(string task, bool testGuest = false) => task switch
    {
        Guest => GuestAction,
        Solo => testGuest ? SeatDebugAction : PotDebugAction,
        Pots => PotsAction,
        _ => throw new ArgumentOutOfRangeException(nameof(task))
    };

    internal static bool MatchesLog(string action, bool pots, int filter)
    {
        if (pots) return action is PotsAction or PotDebugAction;
        if (action == LegacySoloAction) return filter == 3;
        if (action is PotsAction or PotDebugAction) return false;
        return filter switch
        {
            1 => action.StartsWith("发车", StringComparison.Ordinal),
            2 => action is SeatDebugAction or GuestAction or ReleaseAction,
            3 => false,
            _ => true
        };
    }

    internal sealed class Observation(IDisposable? registration) : IDisposable
    {
        private IDisposable? registration = registration;
        internal bool Active => registration != null;
        public void Dispose() => Interlocked.Exchange(ref registration, null)?.Dispose();
    }

    internal static Observation Observe(IDesktopTaskModule? engine, string accountId, Guid? role, string task,
        bool testGuest = false, bool releasing = false)
    {
        string action = releasing ? ReleaseAction : ActionFor(task, testGuest);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((engine as IServiceProvider)?.GetService(typeof(ObserveExecutionV1)) is ObserveExecutionV1 register)
            return new(register(accountId, task, (result, reason) =>
            {
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                string duration = $"累计 {elapsed.TotalSeconds:F1} 秒";
                CoopModuleActivity.Write(accountId, role, action, result,
                    string.IsNullOrWhiteSpace(reason) ? duration : $"{reason} · {duration}");
            }));
        return new(null);
    }
}
