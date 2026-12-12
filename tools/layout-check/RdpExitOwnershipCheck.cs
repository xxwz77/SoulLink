using System.Drawing;
using SoulLink.Services;

int pointerDisables = 0, pointerRestorations = 0;
bool restorePointer = true;
PointerAcceleration.Ownership CreatePointer() => new(
    () => { pointerDisables++; return true; },
    () => { pointerRestorations++; return restorePointer; });
var activePointer = CreatePointer();
var idlePointer = CreatePointer();
int firstToken = activePointer.PushDisabled();
int secondToken = activePointer.PushDisabled();
idlePointer.ForceRestore();
activePointer.PopRestore(firstToken);
Check(pointerDisables == 1 && pointerRestorations == 0 && activePointer.IsDisabled,
    "inactive instance exit leaves the other instance's pointer setting in use");
activePointer.ForceRestore();
activePointer.PopRestore(secondToken);
activePointer.ForceRestore();
Check(pointerRestorations == 1 && !activePointer.IsDisabled,
    "exit restores the acquired pointer setting once and invalidates old tokens");

bool failedAcquisitionRestored = false;
var failedPointer = new PointerAcceleration.Ownership(() => false, () =>
{
    failedAcquisitionRestored = true;
    return true;
});
Check(failedPointer.PushDisabled() < 0, "a failed pointer acquisition leaves no active claim");
failedPointer.ForceRestore();
Check(!failedAcquisitionRestored, "exit performs no restore after a failed pointer acquisition");
int retryToken = activePointer.PushDisabled();
restorePointer = false;
activePointer.PopRestore(retryToken);
restorePointer = true;
activePointer.ForceRestore();
Check(pointerRestorations == 3, "exit retries a failed restoration that belongs to this instance");

Rectangle firstRegion = new(20, 30, 400, 300);
Rectangle secondRegion = new(70, 90, 640, 480);
Rectangle? currentClip = null;
int clipRestorations = 0;
bool restoreClip = true;
CursorClip.Ownership CreateClip() => new(() => currentClip, area =>
{
    if (area == null)
    {
        clipRestorations++;
        if (!restoreClip) return false;
    }
    currentClip = area;
    return true;
});
var firstClip = CreateClip();
var secondClip = CreateClip();
var idleClip = CreateClip();
Check(firstClip.Apply(firstRegion), "the active instance can claim its cursor region");
idleClip.Release();
Check(currentClip == firstRegion && clipRestorations == 0, "inactive exit leaves the active cursor region");
Check(secondClip.Apply(secondRegion), "a second instance can take over the cursor region");
firstClip.Release();
Check(currentClip == secondRegion && !firstClip.IsClipped && clipRestorations == 0,
    "the old owner preserves the replacement region");
restoreClip = false;
secondClip.Release();
Check(secondClip.IsClipped, "an unsuccessful release preserves the claim for exit recovery");
restoreClip = true;
secondClip.Release();
secondClip.Release();
Check(currentClip == null && !secondClip.IsClipped && clipRestorations == 2,
    "only the current owner retries and releases the cursor region");

var firstMask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var secondMask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var otherInstanceMask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var masks = new RdpRemoteMaskRetirements();
var otherInstanceMasks = new RdpRemoteMaskRetirements();
Task unloaded = masks.Track([firstMask.Task]);
Task exiting = masks.Track([secondMask.Task]);
Task otherRetirement = otherInstanceMasks.Track([otherInstanceMask.Task]);
secondMask.SetResult();
Check(!unloaded.IsCompleted && !exiting.IsCompleted, "exit still waits for a mask already retiring after unload");
firstMask.SetResult();
await exiting.WaitAsync(TimeSpan.FromSeconds(1));
Check(masks.Completion.IsCompletedSuccessfully && !otherInstanceMasks.Completion.IsCompleted,
    "exit waits for every local mask and leaves another console's retirement independent");
otherInstanceMask.SetResult();
await otherRetirement.WaitAsync(TimeSpan.FromSeconds(1));

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
