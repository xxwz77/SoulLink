using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    // A nested battle runs on another SeatNavigation but observes this same
    // window. Scope the tap to the action's async call chain, never globally.
    internal readonly ActionFrameSource ActionFrames = new();

    internal sealed class ActionFrameSource
    {
        private readonly AsyncLocal<Scope?> current = new();

        private sealed class Scope(AsyncLocal<Scope?> slot, Scope? previous, Action<Mat, long>? handler) : IDisposable
        {
            internal volatile Action<Mat, long>? Handler = handler;

            public void Dispose()
            {
                // A continuation may have captured this scope before it ended.
                Handler = null;
                slot.Value = previous;
            }
        }

        internal IDisposable Observe(Action<Mat, long> handler) =>
            current.Value = new Scope(current, current.Value, handler);

        internal IDisposable? Pause() => current.Value?.Handler == null ? null :
            current.Value = new Scope(current, current.Value, null);

        internal void Offer(Mat frame, long receivedAt)
        {
            // A shared 70 ms cache hit has no new WGC timestamp.
            var handler = current.Value?.Handler;
            if (handler == null || receivedAt <= 0 || Environment.TickCount64 - receivedAt is < 0 or > 250) return;
            try { handler(frame, receivedAt); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An optional display failure cannot fail an action's capture.
            }
        }
    }
}

internal sealed partial class SeatNavigation
{
    private IDisposable? ObserveActionFrames(SeatWaypoint node, bool loot)
    {
        if (_scene is not { } scene || _game is not GameWindow window || node.Action == "stop_flying" ||
            !loot && node.Commands.Count == 0 && node.Strategy == null && node.Action != "fight") return null;
        return ObserveActionFrames(window.ActionFrames,
            (frame, at) => scene.SampleAction(frame, at, _lastPosition, _mapRotation), scene.Reset);
    }

    // Borrow the normalized frame only until the capture returns. SampleAction
    // copies accepted pixels before returning and cannot create a movement fix.
    // Reject a covered minimap or party menu immediately. The worker checks
    // the full HUD including dimming and revival before any recognition.
    private static IDisposable ObserveActionFrames(GameWindow.ActionFrameSource source,
        Action<Mat, long> show, Action clear) => source.Observe((frame, at) =>
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3 ||
            PartyOpening(frame) || SeatArrow.Heading(frame) == null && SeatCameraSector.Heading(frame) == null) clear();
        else show(frame, at);
    });
}
