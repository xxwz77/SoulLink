using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SoulLink.Services;

// The worker has already authenticated. Queue one live check on the UI owner
// instead of turning a busy Dispatcher into a failed tab or enrollment check.
// The caller's bootstrap/frame deadline and tab cancellation still apply.
internal static class NativeRdpReadyCheck
{
    internal static async Task<bool> IsCurrentAsync(Dispatcher dispatcher, Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (dispatcher.HasShutdownStarted) return false;
        bool Check() => !token.IsCancellationRequested && !dispatcher.HasShutdownStarted && current();
        bool valid = dispatcher.CheckAccess() ? Check() :
            await dispatcher.InvokeAsync(Check, DispatcherPriority.Send, token).Task.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return valid && !dispatcher.HasShutdownStarted;
    }
}
