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
    internal const string GuestAction = "轻量执行器 · 正式占位";
    internal const string SoloAction = "轻量执行器 · 单人调试";
    internal const string PotsAction = "轻量执行器 · 盗罐";

    internal static string ActionFor(string task) => task switch
    {
        Guest => GuestAction,
        Solo => SoloAction,
        Pots => PotsAction,
        _ => throw new ArgumentOutOfRangeException(nameof(task))
    };

    internal sealed class Observation(IDisposable? registration) : IDisposable
    {
        private IDisposable? registration = registration;
        internal bool Active => registration != null;
        public void Dispose() => Interlocked.Exchange(ref registration, null)?.Dispose();
    }

    internal static Observation Observe(IDesktopTaskModule? engine, string accountId, Guid? role, string task)
    {
        string action = ActionFor(task);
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
