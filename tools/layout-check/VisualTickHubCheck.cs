using System;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

internal static class App
{
    internal static void AppendErrorLog(string context, Exception error) =>
        Console.Error.WriteLine($"{context} {error}");

    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                await CheckAsync();
                Console.WriteLine("PASS: shared visual callbacks stop when disposed and resume on a new subscription.");
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    private static async Task CheckAsync()
    {
        int fastFrames = 0;
        var slowTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fast = TickHub.RegisterVisualFrames(8, _ =>
        {
            fastFrames++;
            fastTick.TrySetResult();
        });
        int slowFrames = 0;
        using var slow = TickHub.RegisterVisualFrames(4, _ =>
        {
            slowFrames++;
            slowTick.TrySetResult();
        });
        await Task.WhenAll(fastTick.Task, slowTick.Task).WaitAsync(TimeSpan.FromSeconds(5));

        fast.Dispose();
        int stoppedFast = fastFrames;
        slowTick = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await slowTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (fastFrames != stoppedFast) throw new InvalidOperationException("The removed visual subscriber ran again.");

        slow.Dispose();
        int stoppedSlow = slowFrames;
        var resumedTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumed = TickHub.RegisterVisualFrames(20, _ => resumedTick.TrySetResult());
        await resumedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        int activeFrames = 0, normalFrames = 0;
        using var normal = TickHub.RegisterVisualFrames(30, _ => normalFrames++);
        var animated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var active = TickHub.RegisterVisualFrames(60, delta =>
        {
            if (delta > TimeSpan.Zero && ++activeFrames >= 120) animated.TrySetResult();
        });
        await animated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (normalFrames == 0) throw new InvalidOperationException("Mixed cadence starved the artwork.");
        Console.WriteLine($"Motion callbacks: {activeFrames}, artwork: {normalFrames} in {elapsed.ElapsedMilliseconds}ms");
        active.Dispose();
        int frozen = activeFrames;
        normal.Dispose();
        resumedTick = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await resumedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (activeFrames != frozen) throw new InvalidOperationException("The animation subscription survived disposal.");
        if (fastFrames != stoppedFast || slowFrames != stoppedSlow)
            throw new InvalidOperationException("A new registration revived a disposed visual subscriber.");
    }
}
