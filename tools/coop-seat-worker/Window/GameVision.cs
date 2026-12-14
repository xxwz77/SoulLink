using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal static class GameVision
{
    internal static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "Assets");

    internal static Mat? CaptureIfAvailable(IGameFrame game, bool fresh = false)
    {
        try { return fresh && game is IGameWindow window ? window.CaptureFresh() : game.Capture(); }
        catch (TimeoutException) { return null; }
    }

    internal static Mat Load(params string[] relative)
    {
        string path = Path.Combine(Assets, Path.Combine(relative));
        if (!File.Exists(path)) throw new InvalidOperationException($"缺少原神识别资源 {Path.GetFileName(path)}。");
        var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        if (!image.Empty()) return image;
        image.Dispose();
        throw new InvalidOperationException($"原神识别资源 {Path.GetFileName(path)} 无法读取。");
    }

    internal static Point? Match(Mat frame, Mat template, Rect area, double threshold) =>
        Match(frame, template, area, threshold, out _);

    internal static Point? Match(Mat frame, Mat template, Rect area, double threshold, out double score)
    {
        score = 0;
        if (area.X < 0 || area.Y < 0 || area.Right > frame.Width || area.Bottom > frame.Height
            || template.Width > area.Width || template.Height > area.Height)
            return null;
        using var crop = new Mat(frame, area);
        using var map = new Mat();
        Cv2.MatchTemplate(crop, template, map, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(map, out _, out score, out _, out Point point);
        return score >= threshold
            ? new Point(area.X + point.X + template.Width / 2, area.Y + point.Y + template.Height / 2)
            : null;
    }
}
