using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    internal static readonly string[] ArtifactNames = ["冒险家", "幸运儿", "游医", "教官", "战狂", "流放者"];

    private void EnsureArtifactTemplates()
    {
        if (_items.Count == ArtifactNames.Length) return;
        foreach (var name in ArtifactNames)
        {
            if (_items.ContainsKey(name)) continue;
            using var source = GameVision.Load("targetItems", name + ".png");
            var gray = new Mat();
            _items.Add(name, gray);
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        }
    }

    // A bounded collection window after the group action. No background captures
    // during map operations, team waits, movement or a change of world.
    internal async Task PickupAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var clock = Stopwatch.StartNew();
        long active = 0;
        var scan = new PickupScan();
        while (clock.ElapsedMilliseconds < 6500)
        {
            ct.ThrowIfCancellationRequested();
            int delay = 100;
            using (var frame = _game.Capture())
            {
                var decision = scan.Next(InspectLoot(frame));
                ct.ThrowIfCancellationRequested();
                if (decision != 0)
                {
                    active = clock.ElapsedMilliseconds;
                    if (decision == 1)
                    {
                        _game.Press("F");
                        delay = 270;
                    }
                    else
                    {
                        _game.Wheel(decision);
                        delay = 200;
                    }
                }
                else if (scan.Confirming) active = clock.ElapsedMilliseconds;
            }
            if (clock.ElapsedMilliseconds >= 1150 && clock.ElapsedMilliseconds - active >= 550) return;
            await Task.Delay(delay, ct);
        }
    }

    internal readonly record struct Loot(string? Name, int Y, int Offset, bool Scrollable, bool HasF = true);
    internal sealed class PickupScan
    {
        private Loot? previous;
        private int searches, scrolls;
        internal bool Confirming => previous.HasValue;

        // 1 = verified F row, +/-120 = one wheel detent, 0 = no input.
        internal int Next(Loot? observation)
        {
            var last = previous;
            previous = null;
            if (observation is not { } now) return 0;
            if ((!now.HasF || now.Offset != 0) && scrolls >= 14 ||
                now.Name == null && (!now.Scrollable || searches >= 12 || scrolls >= 14)) return 0;
            if (last is not { } prior || prior.Name != now.Name || prior.Scrollable != now.Scrollable || prior.HasF != now.HasF ||
                Math.Abs(prior.Y - now.Y) > 3 || Math.Abs(prior.Offset - now.Offset) > 3)
            {
                previous = now;
                return 0;
            }
            if (now.HasF && now.Name != null && now.Offset == 0)
            {
                searches = scrolls = 0;
                return 1;
            }
            scrolls++;
            // Wheel-only lists reveal the selection by scrolling. Even a label
            // exactly at the wheel's height cannot authorize an F press.
            if (!now.HasF && now.Offset == 0 && now.Name != null) return scrolls % 2 == 1 ? -120 : 120;
            if (now.Name == null) return searches++ < 4 ? -120 : 120;
            return now.Offset > 0 ? -120 : 120;
        }
    }

    internal Loot? InspectLoot(Mat frame)
    {
        var selected = SinglePrompt(frame, out bool ambiguous);
        if (ambiguous) return null;
        var wheel = GameVision.Match(frame, PartyAsset("拾取滚轮"), new Rect(1017, 496, 82, 85), 0.82);
        if ((selected ?? wheel) is not Point prompt || !IsMain(frame)) return null;
        // When F is hidden, require the vertical thumb in addition to the wheel glyph.
        if (selected == null && !ListThumbVisible(frame)) return null;
        EnsureArtifactTemplates();
        using var column = new Mat(frame, new Rect(1208, 315, 114, 450));
        using var gray = new Mat();
        Cv2.CvtColor(column, gray, ColorConversionCodes.BGR2GRAY);
        var visible = new List<(string Name, int Y)>();
        foreach (var (name, template) in _items)
        {
            // Scan the text column once per template. No assumption on row height
            // or sorting. Suppress duplicate peaks but retain same-name drops.
            using var strip = new Mat(gray, new Rect(0, 0, template.Width + 24, gray.Height));
            using var scores = new Mat();
            Cv2.MatchTemplate(strip, template, scores, TemplateMatchModes.CCoeffNormed);
            for (int i = 0; i < 12; i++)
            {
                Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
                if (score < 0.85) break;
                visible.Add((name, 315 + peak.Y + template.Height / 2));
                using var rows = scores.RowRange(Math.Max(0, peak.Y - 18), Math.Min(scores.Rows, peak.Y + 19));
                rows.SetTo(Scalar.All(0));
            }
        }
        if (visible.Count == 0)
            return wheel == null ? null : new Loot(null, prompt.Y, 0, true, selected != null);
        var nearest = visible.MinBy(item => Math.Abs(item.Y - prompt.Y));
        if (visible.Count(item => Math.Abs(item.Y - nearest.Y) < 22) != 1) return null;
        int offset = nearest.Y - prompt.Y;
        if (Math.Abs(offset) <= 3) offset = 0;
        else if (Math.Abs(offset) < 30) return null; // between rows, animation in progress
        return new Loot(nearest.Name, prompt.Y, offset, wheel != null, selected != null);
    }

    private static bool ListThumbVisible(Mat frame)
    {
        using var region = new Mat(frame, new Rect(1487, 350, 31, 380));
        using var light = new Mat();
        Cv2.InRange(region, Scalar.All(170), Scalar.All(255), light);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 28));
        Cv2.Erode(light, light, kernel);
        return Cv2.CountNonZero(light) > 0;
    }

    private Point? SinglePrompt(Mat frame, out bool ambiguous)
    {
        ambiguous = false;
        var icon = _templates["F"];
        if (GameVision.Match(frame, icon, FIconArea, 0.95) is not Point hit) return null;
        int top = hit.Y - icon.Height / 2, bottom = top + icon.Height;
        var above = new Rect(FIconArea.X, FIconArea.Y, FIconArea.Width, top - FIconArea.Y);
        var below = new Rect(FIconArea.X, bottom, FIconArea.Width, FIconArea.Bottom - bottom);
        ambiguous = GameVision.Match(frame, icon, above, 0.95) != null ||
            GameVision.Match(frame, icon, below, 0.95) != null;
        return ambiguous ? null : hit;
    }

}
