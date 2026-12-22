#nullable enable
using System;
using SoulLink.Models;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class AgentReadiness
{
    // An unknown receipt alone is insufficient to retire a process. It must
    // predate the verified replacement on disk. Never recycle a working channel.
    internal static bool ShouldReplaceGuard(bool guarded, bool hasLiveChannel, Version? running,
        Version? required, bool installationReady, bool imageReplaced) =>
        guarded && !hasLiveChannel && installationReady && required != null &&
        (running != null ? running < required : imageReplaced);

    internal readonly record struct Binding(AgentDeliveryMode? Mode, string? Account, int Session, string? Sid, long Login)
    {
        internal bool Matches(Binding active) => Mode != null && !string.IsNullOrEmpty(Account) &&
            Session > 0 && !string.IsNullOrEmpty(Sid) && Login > 0 && this == active;
    }

    internal static async Task<bool> WaitAsync(Func<bool> current, Func<Task<bool>> probe, Func<Task> restore,
        CancellationToken ct, Func<int, CancellationToken, Task>? delay = null)
    {
        int pause = 500;
        while (current())
        {
            ct.ThrowIfCancellationRequested();
            if (await probe().ConfigureAwait(false)) return current() && !ct.IsCancellationRequested;
            if (!current()) break;
            await restore().ConfigureAwait(false);
            if (!current()) break;
            if (await probe().ConfigureAwait(false)) return current() && !ct.IsCancellationRequested;
            await (delay ?? Task.Delay)(pause, ct).ConfigureAwait(false);
            pause = Math.Min(pause * 2, 4000);
        }
        return false;
    }
}
