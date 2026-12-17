using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Serialized by the assignment gate for one dispatch. A signed observation receipt
// confirms delivery but the guest's actual in-game position may not have arrived yet.
internal sealed class CoopHostSeatReports
{
    private int _delivered;

    internal async Task FlushAsync(int confirmedKicks, Func<string, CancellationToken, Task<bool>> send,
        CancellationToken ct, bool reconcile = false)
    {
        int previous = _delivered;
        while (_delivered < 4)
        {
            int stage = _delivered + 1;
            if (stage > 1 && (confirmedKicks & (1 << stage)) == 0) break;
            ct.ThrowIfCancellationRequested();
            if (!await send(stage == 1 ? "host-positioned" : $"host-kicked-{stage}", ct).ConfigureAwait(false)) return;
            _delivered = stage;
        }

        // Recheck late bindings only on the periodic pass. New kicks go first, and the
        // same ride/seat/stage always produces the same idempotent observation command.
        if (!reconcile) return;
        for (int stage = 2; stage <= previous; stage++)
        {
            if ((confirmedKicks & (1 << stage)) == 0) continue;
            ct.ThrowIfCancellationRequested();
            if (!await send($"host-kicked-{stage}", ct).ConfigureAwait(false)) return;
        }
    }
}
