using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatVision
{
    // A white close button is shared by pins, tracking and the region drawer.
    // Require all map and action evidence on this frame, including on retries.
    internal Point? CheckedTeleportAction(IGameFrame game, Mat frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 ||
            Find(frame, "MapCloseButtonWhite.png", MapClose, minimum: .85) == null ||
            Find(frame, "MapScaleButton.png", MapSlider, minimum: .64) is not
                { X: >= 43 and <= 53, Y: >= 464 and <= 616 }) return null;
        return FindTeleportAction(game, frame);
    }

    // A template hit can be a substring of a longer action. Check one glyph
    // on either side of the two characters, inside the dark button itself.
    internal static bool PlainTeleportCaption(Mat frame, Point action)
    {
        if (action.X is < 1640 or > 1730 || action.Y is < 984 or > 1032) return false;
        int Ink(int offset, int width) => Pixels(frame, new(action.X + offset, action.Y - 12, width, 24),
            Scalar.All(170), Scalar.All(255));
        return Ink(-30, 60) >= 65 && Ink(-56, 23) < 32 && Ink(33, 23) < 32;
    }

    internal bool ConflictingPanelIcon(Mat frame, string kind) =>
        Find(frame, kind == "Goddess" ? "TeleportWaypoint.png" : "StatueOfTheSeven.png",
            new Rect(1430, 0, 64, 78), minimum: .84) != null;

    internal static string? ReadChoiceLabel(IGameFrame game, Mat frame, Point choice, string kind)
    {
        var area = new Rect(choice.X - 60, choice.Y - 22, 246, 44);
        var words = game.ReadText(frame, area);
        if (words.Count == 0 || words.Any(w => w.Width <= 0 || w.Height <= 0 ||
            w.X < area.Left || w.X + w.Width > area.Right ||
            Math.Abs(w.Y + w.Height / 2 - choice.Y) > 12)) return null;
        return ChoiceName(string.Concat(words.OrderBy(w => w.X).Select(w => w.Text)), kind);
    }

    // The route catalog exposes only these two selectable families. A
    // substring match could select a player label or a domain in the same list.
    internal static string? ChoiceName(string text, string kind)
    {
        string name = new(text.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '－' or '·')).ToArray());
        return kind switch
        {
            "TeleportWaypoint" when name == "传送锚点" => name,
            "Goddess" when name is "七天神像" or "新月神像" => name,
            "Goddess" when name.Length == 5 && name.StartsWith("七天神像", StringComparison.Ordinal)
                && "冰草风火雷水岩".Contains(name[4]) => name,
            _ => null
        };
    }
}
