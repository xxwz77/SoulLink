using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal bool RepeatedLoginPrompt { get; private set; }
    internal bool IsRemoteLoginPrompt()
    {
        try
        {
            using var screens = new GameScreens();
            using var frame = Capture(fresh: true, saveDebugScreenshot: false);
            return screens.ReadRemoteLoginPrompt(this, frame, out _);
        }
        catch (Exception error) when (CannotReadReloginScreen(error)) { return false; }
    }

    internal async Task<bool> TryReloginAfterRemoteLoginAsync(CancellationToken ct)
    {
        ReleaseAll();
        try
        {
            ct.ThrowIfCancellationRequested();
            using var screens = new GameScreens();
            if (ReadConfirmation(screens) is not { } first) return false;
            await Task.Delay(180, ct).ConfigureAwait(false);
            if (ReadConfirmation(screens) is not { } next ||
                Math.Abs(first.X - next.X) > 8 || Math.Abs(first.Y - next.Y) > 8) return false;

            ct.ThrowIfCancellationRequested();
            Click(next.X, next.Y);

            using var door = new WorldEntry();
            var wait = Stopwatch.StartNew();
            bool loading = false, worldSeen = false;
            while (wait.Elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                using var frame = CaptureReloginFrame();
                if (frame is null)
                {
                    door.ResetObservation();
                    worldSeen = false;
                    continue;
                }

                var screen = screens.Detect(this, frame, door);
                if (screen is GameScreen.Login or GameScreen.Verification or GameScreen.Server or
                    GameScreen.UpdateNotice or GameScreen.UpdateManual or GameScreen.Updating)
                    return false;

                if (screen == GameScreen.Prompt && (loading || door.Clicked))
                {
                    RepeatedLoginPrompt = screens.ReadRemoteLoginPrompt(this, frame, out _);
                    return false;
                }
                if (screen == GameScreen.Door && !door.Clicked)
                {
                    if (GameScreens.RequiresManualRelogin(this, frame)) return false;
                    door.TryOpen(this, frame, wait.Elapsed, ct);
                }
                if (screen != GameScreen.Door) door.ResetObservation();
                loading |= screen == GameScreen.Loading;
                if ((loading || door.Clicked) && screen == GameScreen.World)
                {
                    if (worldSeen) return true;
                    worldSeen = true;
                }
                else worldSeen = false;
            }
            return false;
        }
        catch (Exception error) when (CannotReadReloginScreen(error)) { return false; }
    }

    private Point? ReadConfirmation(GameScreens screens)
    {
        using var frame = Capture(fresh: true, saveDebugScreenshot: false);
        return screens.ReadRemoteLoginPrompt(this, frame, out var confirmation) ? confirmation : null;
    }

    private Mat? CaptureReloginFrame()
    {
        try { return Capture(fresh: true, saveDebugScreenshot: false); }
        catch (TimeoutException) { return null; }
    }

    private static bool CannotReadReloginScreen(Exception error) =>
        error is TimeoutException or InvalidOperationException or COMException or Win32Exception or OpenCVException;
}
