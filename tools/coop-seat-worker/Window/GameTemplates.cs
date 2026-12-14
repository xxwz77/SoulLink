using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal class GameTemplates(string bgiRoot) : IDisposable
{
    internal static readonly Rect MapClose = new(1840, 5, 80, 70);
    internal static readonly Rect MapSlider = new(30, 440, 45, 200);
    private readonly Dictionary<(string Name, bool Element, bool Green), Template> _templates = new();

    private readonly Dictionary<(string Name, bool PlayerOverlap), Template> _markers = new();
    private readonly Mat _compass = GameVision.Load("RecognitionObject", "MapCompass.png");

    // The cursor can cover the slider during a zoom. Accept a partial match only
    // alongside the compass. A details panel replaces the compass with a close button.
    public Point? Slider(Mat frame, bool canvasOnly = false)
    {
        var match = Find(frame, "MapScaleButton.png", MapSlider, minimum: 0.64);
        if (match is not { X: >= 43 and <= 53, Y: >= 464 and <= 616 }) return null;
        if (GameVision.Match(frame, _compass, new Rect(1790, 965, 100, 98), 0.79) != null)
            return match;
        if (canvasOnly || Find(frame, "MapCloseButtonWhite.png", MapClose, minimum: 0.85) == null)
            return null;
        return Find(frame, "MapScaleButton.png", MapSlider, minimum: 0.78);
    }

    public Point? Find(Mat frame, string name, Rect area, bool green = false, bool element = false, double minimum = 0.80)
    {
        var template = TemplateFor(name, green, element);
        if (template is null || template.Image.Width > area.Width || template.Image.Height > area.Height)
            return null;
        using var source = new Mat(frame, area);
        using var gray = new Mat();
        using var mask = template.Mask is null ? null : InputArray.Create(template.Mask);
        if (template.Mask is null)
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        using var scores = new Mat();
        if (name == "MapScaleButtonFastDrag.png")
        {
            Cv2.MatchTemplate(source, template.Image, scores, TemplateMatchModes.SqDiffNormed, mask);
            Cv2.MinMaxLoc(scores, out var difference, out _, out var location, out _);
            return double.IsFinite(difference) && 1 - difference >= minimum ? Center(location) : null;
        }
        Cv2.MatchTemplate(template.Mask is null ? gray : source, template.Image, scores, TemplateMatchModes.CCoeffNormed, mask);
        using var valid = new Mat();
        if (mask is not null)
            Cv2.InRange(scores, new Scalar(-1.01), new Scalar(1.01), valid);
        using var scoreMask = mask is null ? null : InputArray.Create(valid);
        Cv2.MinMaxLoc(scores, out _, out var coefficient, out _, out var best, scoreMask);
        return double.IsFinite(coefficient) && coefficient >= minimum ? Center(best) : null;

        Point Center(Point location) => new(area.X + location.X + template.Image.Width / 2, area.Y + location.Y + template.Image.Height / 2);
    }

    // Restrict the comparison to the icon, excluding every corner of the
    // rectangular crop. Cache only these tiny masks for this navigation task.
    internal Point? MapMarker(Mat frame, Rect area, bool statue, bool locked, bool playerOverlap = false)
    {
        string name = statue ? (locked ? "LockedStatue.png" : "StatueOfTheSeven.png")
            : (locked ? "LockedWaypoint.png" : "TeleportWaypoint.png");
        var key = (name, playerOverlap);
        if (!_markers.TryGetValue(key, out var marker))
        {
            using var image = locked ? GameVision.Load("RecognitionObject", name) :
                TemplateFor(name, false, false)?.Image.Clone();
            if (image == null) return null;
            var mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black);
            if (statue)
            {
                var center = new Point(image.Width / 2, image.Height / 2 - 3);
                Cv2.Circle(mask, center, image.Width / 2 - 2, Scalar.White, -1);
                Cv2.FillConvexPoly(mask, [new(5, center.Y + 7), new(image.Width - 6, center.Y + 7),
                    new(center.X, image.Height - 4)], Scalar.White);
            }
            else if (playerOverlap)
                Cv2.FillConvexPoly(mask, [new(14, 3), new(26, 13), new(28, 21),
                    new(15, 40), new(13, 37), new(13, 9)], Scalar.White);
            else
                Cv2.FillConvexPoly(mask, [new(15, 2), new(26, 13), new(28, 21),
                    new(15, 40), new(2, 21), new(4, 13)], Scalar.White);
            marker = new(locked ? image.CvtColor(ColorConversionCodes.BGR2GRAY) : image.Clone(), mask);
            _markers.Add(key, marker);
        }
        using var roi = new Mat(frame, area);
        using var gray = roi.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var scores = new Mat();
        using var valid = new Mat();
        Cv2.MatchTemplate(gray, marker.Image, scores, TemplateMatchModes.CCoeffNormed, marker.Mask!);
        Cv2.InRange(scores, new Scalar(playerOverlap ? 0.82 : locked ? 0.81 : 0.72), new Scalar(1.001), valid);
        Cv2.MinMaxLoc(scores, out _, out double peak, out _, out var best, valid);
        return peak > 0 ? new Point(area.X + best.X + marker.Image.Width / 2,
            area.Y + best.Y + marker.Image.Height / 2) : null;
    }

    private Template? TemplateFor(string name, bool green, bool element)
    {
        if (_templates.TryGetValue((name, element, green), out var cached))
            return cached;
        var task = element ? Path.Combine("Common", "Element") : "QuickTeleport";
        var relative = Path.Combine("GameTask", task, "Assets", "1920x1080");
        var packaged = Path.Combine(AppContext.BaseDirectory, relative);
        var path = Path.Combine(Directory.Exists(packaged) ? packaged : Path.Combine(bgiRoot, relative), name);
        if (!File.Exists(path))
            return null;
        var image = Cv2.ImDecode(File.ReadAllBytes(path), green ? ImreadModes.Color : ImreadModes.Grayscale);
        if (image.Empty())
        {
            image.Dispose();
            throw new InvalidDataException($"无法解码地图界面模板 {name}。");
        }
        Mat? mask = null;
        if (green)
        {
            mask = new Mat();
            Cv2.InRange(image, new Scalar(0, 255, 0), new Scalar(0, 255, 0), mask);
            Cv2.BitwiseNot(mask, mask);
        }
        var template = new Template(image, mask);
        _templates.Add((name, element, green), template);
        return template;
    }

    public virtual void Dispose()
    {
        foreach (var template in _templates.Values.Concat(_markers.Values))
        {
            template.Image.Dispose();
            template.Mask?.Dispose();
        }
        _templates.Clear();
        _markers.Clear();
        _compass.Dispose();
    }

    private sealed record Template(Mat Image, Mat? Mask);
}
