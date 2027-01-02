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
        // Exercise a busy dispatcher without a real worker, socket, or account.
        using var until=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        foreach(bool revoke in new[]{false,true})
        {
            current=true;
            var pending=System.Threading.Tasks.Task.Factory.StartNew(()=>
                NativeRdpReadyCheck.IsCurrentAsync(dispatcher,()=>dispatcher.CheckAccess() && current,until.Token),
                CancellationToken.None,System.Threading.Tasks.TaskCreationOptions.LongRunning,System.Threading.Tasks.TaskScheduler.Default)
                .GetAwaiter().GetResult();
            if(!revoke)Thread.Sleep(750);
            if(pending.IsCompleted)throw new InvalidOperationException("Queued check returned before UI resumed");
            current=!revoke;
            var frame=new DispatcherFrame();
            dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
            if(pending.GetAwaiter().GetResult()==revoke)throw new InvalidOperationException("Delayed check ignored current state");
        }
        Console.WriteLine("PASS: delayed bootstrap, revoked, current, stale and cancelled RDP viewport checks");
    }
}
