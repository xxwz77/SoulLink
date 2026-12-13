using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal class DoorPrompt : IDisposable
{
    private static readonly Rect Prompt = new(840, 977, 240, 83);
    private readonly Mat template = GameVision.Load("RecognitionObject", "enter_game.png");
    internal Point? Detect(IGameFrame game, Mat frame)
    {
        var match = GameVision.Match(frame, template, Prompt, 0.78);
        if (match is { } point && Centered(point)) return point;

        // Low resolution, HDR or a translucent background can change the template.
        // Only accept the exact Chinese text and its expected size and location.
        var words = game.ReadText(frame, Prompt).OrderBy(w => w.X).ToArray();
        if (string.Concat(words.Select(w => w.Text)).Replace(" ", "") != "点击进入") return null;
        int left = words.Min(w => w.X), right = words.Max(w => w.X + w.Width);
        int top = words.Min(w => w.Y), bottom = words.Max(w => w.Y + w.Height);
        var center = new Point((left + right) / 2, (top + bottom) / 2);
        return right - left is >= 60 and <= 150 && bottom - top is >= 12 and <= 45 && Centered(center) ? center : null;
    }

    private static bool Centered(Point p) => Math.Abs(p.X - 960) <= 24 && Math.Abs(p.Y - 1020) <= 21;
    internal Point? Observed { get; private set; }
    internal Point? Observe(IGameFrame game, Mat frame) => Observed = Detect(game, frame);
    public void Dispose() => template.Dispose();
}
