using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.RdpRemoteMask;

// The pipe can renew the lifetime even while the desktop thread is painting.
// Only the completed operation for this exact request can acknowledge rendering.
internal sealed class DeferredMaskRenewal<T>(TimeSpan replyBudget) where T : struct
{
    private Task<T?>? _work;
    private (RdpMaskAppearance.Renewal Renewal, long RepaintId) _active;

    internal async Task<(bool Painting, T? Evidence)> ReadAsync(RdpMaskAppearance.Renewal renewal,
        long repaintId, Func<RdpMaskAppearance.Renewal, Task<T?>> queue, CancellationToken lifetime)
    {
        var request = (renewal, repaintId);
        if (_work != null && _active != request)
        {
            if (!_work.IsCompleted) return (true, null);
            await _work.ConfigureAwait(false);
            _work = null;
        }
        if (_work == null)
        {
            _active = request;
            _work = queue(renewal with { Repaint = repaintId != 0 });
        }
        try
        {
            var evidence = await _work.WaitAsync(replyBudget, lifetime).ConfigureAwait(false);
            _work = null;
            return (false, evidence);
        }
        catch (TimeoutException) { return (true, null); }
    }
}
