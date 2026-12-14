using OpenCvSharp;

namespace SoulLink.CoopSeat;

// OldTeaBag BvStatus.FindReviveButton uses the bottom 10% band. Do not accept
// the item-based revive dialog or a sentence that merely mentions revival.
internal static class Revival
{
    // The gold button glyph at x=811 is often read as a leading "0".
    private static readonly Rect Bottom = new(850, 950, 215, 108);
    internal static readonly Rect ConfirmGlyph = new(735, 940, 150, 125);

    internal static readonly Rect ButtonArea = new(835, 950, 250, 108);

    internal static bool ItemPrompt(IGameFrame game, Mat frame)
    {
        string Text(Rect area) => string.Concat(game.ReadText(frame, area).Select(w => w.Text)).Replace(" ", "");
        return Text(new(752, 212, 416, 83)) == "使用道具复苏角色" &&
            Text(new(570, 760, 320, 96)) == "取消" && Text(new(1042, 760, 320, 96)) == "确认";
    }

    internal static Point? Find(IGameFrame game, Mat frame)
    {
        using var template = GameVision.Load("RecognitionObject", "revive.png");
        if (GameVision.Match(frame, template, ButtonArea, 0.93) is { } hit)
            return hit;
        using var wide = GameVision.Load("RecognitionObject", "ReviveWide.png");
        if (GameVision.Match(frame, wide, ButtonArea, 0.93) is { } alternate) return alternate;
        var words = game.ReadText(frame, Bottom).OrderBy(w => w.X).ToArray();
        if (string.Concat(words.Select(w => w.Text)).Replace(" ", "") != "复苏") return null;
        int left = words.Min(w => w.X), right = words.Max(w => w.X + w.Width);
        int top = words.Min(w => w.Y), bottom = words.Max(w => w.Y + w.Height);
        int x = (left + right) / 2, y = (top + bottom) / 2;
        return right - left is >= 23 and <= 110 && bottom - top is >= 13 and <= 52 &&
            Math.Abs(x - 960) <= 95 && y is >= 957 and <= 1048 ? new(x, y) : null;
    }

    internal static async Task<bool> TryAsync(IGameWindow game, Point first, Action<string>? report, CancellationToken ct)
    {
        await Task.Delay(280, ct);
        using (var second = GameVision.CaptureIfAvailable(game))
        {
            if (second is null || Find(game, second) is not { } button || Math.Abs(button.X - first.X) > 8 || Math.Abs(button.Y - first.Y) > 8)
                return false;
            ct.ThrowIfCancellationRequested();
            game.ReleaseAll();
            game.Click(button.X, button.Y);
        }
        report?.Invoke("已点击复苏，等待主界面");
        using var screens = new GameScreens();
        int stable = 0;
        long started = Environment.TickCount64;
        while (Environment.TickCount64 - started < 150_000)
        {
            await Task.Delay(550, ct);
            using var frame = GameVision.CaptureIfAvailable(game);
            if (frame is not null && screens.Detect(game, frame) == GameScreen.World)
            {
                if (++stable == 2)
                {
                    if (game is GameWindow live)
                    {
                        live.NeedsStatue = false;
                        live.RevivedNearby = true;
                    }
                    report?.Invoke("已复苏，重新核对位置");
                    return true;
                }
            }
            else stable = 0;
        }
        throw new TimeoutException("复苏后未确认主界面。");
    }
}
