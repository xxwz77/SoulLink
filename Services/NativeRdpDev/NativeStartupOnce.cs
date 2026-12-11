using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal readonly record struct NativeStartupSlot(string AccountId,bool Native,bool Eligible,bool Requested,bool Occupied);

internal enum NativeStartupDecision
{
    WaitingForSavedApproval, NoReadySavedApproval, Submitted, ExistingPreview, ExistingLegacy,
    ScopeChanged, Cancelled, CouldNotPrepare, NeedsExplicitOptIn, PicturePageBusy
}

// Startup waits on local preparation only. An already-submitted transport is never
// restarted here; the existing verified lifecycle owns its own bounded retry.
internal sealed class NativeStartupOnce
{
    private static readonly TimeSpan[] PreflightWaits =
        [TimeSpan.Zero,TimeSpan.FromMilliseconds(250),TimeSpan.FromMilliseconds(600),
         TimeSpan.FromMilliseconds(1200),TimeSpan.FromMilliseconds(2400),TimeSpan.FromMilliseconds(4000)];
    private int _started;
    private readonly Channel<bool> _viewportChanges = Channel.CreateBounded<bool>(1);

    internal void ViewportChanged() => _viewportChanges.Writer.TryWrite(true);

    internal async Task RunAsync(Func<bool> current,Func<IReadOnlyList<NativeStartupSlot>> read,
        Func<string,Task<NativeStartupDecision>> prepareAndSubmit,Action<string,NativeStartupDecision> report,
        Func<TimeSpan,Task>? delay=null,CancellationToken cancellationToken=default)
    {
        if(!current() || Interlocked.Exchange(ref _started,1)!=0)return;
        delay??=static time=>Task.Delay(time);
        // Snapshot only existing explicit opt-ins; UI navigation may populate
        // account rows, but cannot enroll extra targets into this boot pass.
        var owners=Configured(read()).Take(2).Select(slot=>slot.AccountId).ToArray();
        var pending=owners.ToHashSet(StringComparer.Ordinal);
        var waitingForViewport = new HashSet<string>(StringComparer.Ordinal);
        for(int round=0;round<PreflightWaits.Length && pending.Count!=0;round++)
        {
            if(!current())break;
            await delay(PreflightWaits[round]);
            foreach(string id in owners)
            {
                if(!pending.Contains(id))continue;
                if(!current())break;
                var state = await PrepareAsync(id);
                report(id,state);
                if(state!=NativeStartupDecision.WaitingForSavedApproval)pending.Remove(id);
                if (state == NativeStartupDecision.PicturePageBusy) waitingForViewport.Add(id);
            }
        }
        foreach(string id in owners.Where(pending.Contains))
            report(id,current()?NativeStartupDecision.NoReadySavedApproval:NativeStartupDecision.Cancelled);

        // A viable GPU authorization can outlive the short startup probe. Wait
        // for actual window/layout changes without rearming the boot timer.
        while (waitingForViewport.Count != 0 && current())
        {
            await _viewportChanges.Reader.ReadAsync(cancellationToken);
            foreach (string id in owners.Where(waitingForViewport.Contains))
            {
                if (!current()) break;
                var state = await PrepareAsync(id);
                if (state == NativeStartupDecision.WaitingForSavedApproval)
                    state = NativeStartupDecision.NoReadySavedApproval;
                report(id, state);
                if (state != NativeStartupDecision.PicturePageBusy) waitingForViewport.Remove(id);
            }
        }
        foreach (string id in owners.Where(waitingForViewport.Contains))
            report(id, NativeStartupDecision.Cancelled);

        async Task<NativeStartupDecision> PrepareAsync(string id)
        {
            var slot = Configured(read()).FirstOrDefault(row => row.AccountId == id);
            if (slot.AccountId == null) return NativeStartupDecision.ScopeChanged;
            if (slot.Occupied) return NativeStartupDecision.ExistingLegacy;
            try { return await prepareAndSubmit(id); }
            catch (Exception) { return NativeStartupDecision.CouldNotPrepare; }
        }
    }

    private static IEnumerable<NativeStartupSlot> Configured(IReadOnlyList<NativeStartupSlot> rows)=>rows
        .GroupBy(row=>row.AccountId,StringComparer.Ordinal)
        .Where(group=>!string.IsNullOrWhiteSpace(group.Key) && group.Count()==1)
        .Select(group=>group.Single()).Where(row=>row.Native && row.Eligible && row.Requested);
}
