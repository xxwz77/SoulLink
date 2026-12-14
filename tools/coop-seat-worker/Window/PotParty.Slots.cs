using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    private readonly record struct PartyRow(int Slot, Point Center, double White);

    private static double KeyWhiteFraction(Mat frame, Point center)
    {
        using var key = new Mat(frame, new Rect(center.X - 13, center.Y - 10, 26, 20));
        using var white = new Mat();
        Cv2.InRange(key, Scalar.All(242), Scalar.All(255), white);
        return Cv2.CountNonZero(white) / (double)key.Total();
    }

    private List<PartyRow>? ReadPartyRows(Mat frame, out int active)
    {
        active = 0;
        int capacity = _round?.Members.Count switch
        {
            2 => 2,
            3 => _round.Self == _round.Host ? 2 : 1,
            4 => 1,
            _ => 4
        };
        var rows = new List<PartyRow>(capacity);
        for (int slot = 1; slot <= capacity; slot++)
        {
            if (GameVision.Match(frame, PartyAsset($"index_{slot}"), new Rect(1845, 140, 59, 630), 0.87) is not { } p)
                continue;
            if (rows.Count > 0 && p.Y - rows[^1].Center.Y < 60) return null;
            rows.Add(new(slot, p, KeyWhiteFraction(frame, p)));
        }
        if (rows.Count == 0) return null;
        if (capacity == 1) active = 1;
        if (rows.Count == capacity && rows.Count(r => r.White >= 0.35) == capacity - 1)
        {
            var dim = rows.Single(r => r.White < 0.35);
            if (dim.White < 0.18) active = dim.Slot;
        }
        if (active != 0) return rows;

        // As in BetterGI's PartyAvatarSideIndexHelper, a dim active key may be
        // unreadable. Locate the missing row from a neighbour and the actual arrow.
        // In co-op, never infer an unnumbered row: it may belong to another player.
        using var arrow = new Mat();
        Cv2.CvtColor(PartyAsset("current_avatar_threshold"), arrow, ColorConversionCodes.BGR2GRAY);
        using var threshold = new Mat();
        PartyRow? recovered = null;
        for (int slot = 1; slot <= capacity; slot++)
        {
            var near = rows.MinBy(r => Math.Abs(r.Slot - slot));
            bool missing = near.Slot != slot;
            if (missing && capacity != 4) continue;
            int y = near.Center.Y + 96 * (slot - near.Slot);
            if (y is < 140 or >= 770) continue;
            using var crop = new Mat(frame, new Rect(1724, y - 16, 42, 32));
            Cv2.InRange(crop, Scalar.All(200), Scalar.All(255), threshold);
            if (GameVision.Match(threshold, arrow, new Rect(0, 0, 42, 32), UiThreshold) is not { } hit) continue;
            if (active != 0) return null;
            active = slot;
            if (missing)
            {
                var center = new Point(near.Center.X, y - 16 + hit.Y);
                double white = KeyWhiteFraction(frame, center);
                if (white >= 0.18 || rows.Any(r => Math.Abs(r.Center.Y - center.Y - 96 * (r.Slot - slot)) > 18))
                    return null;
                recovered = new(slot, center, white);
            }
        }
        if (active == 0) return null;
        if (recovered is { } row) rows.Add(row);
        if (capacity == 4 && rows.Max(r => r.Slot) != rows.Count) return null;
        return rows;
    }
}
