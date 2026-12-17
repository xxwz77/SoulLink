using System;
using System.Threading;
using System.Windows.Threading;
using SoulLink.Services;

internal static class NativeRdpReadyCheckTest
{
    internal static void Run()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        bool current = true;
        bool Check() => NativeRdpReadyCheck.IsCurrentAsync(dispatcher,
            () => dispatcher.CheckAccess() && current, CancellationToken.None).GetAwaiter().GetResult();
        if (!Check()) throw new InvalidOperationException("Current viewport was rejected");
        current = false;
        if (Check()) throw new InvalidOperationException("Stale viewport was accepted");
        try
        {
            NativeRdpReadyCheck.IsCurrentAsync(dispatcher, () => true, new CancellationToken(true))
                .GetAwaiter().GetResult();
            throw new InvalidOperationException("Cancelled viewport was accepted");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: current, stale and cancelled RDP viewport checks");
    }
}
