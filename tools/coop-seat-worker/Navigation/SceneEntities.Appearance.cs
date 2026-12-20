using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    private sealed class Pattern
    {
        internal readonly string Name;
        internal readonly bool Monster;
        internal readonly int Radius;
        internal readonly byte[] Features;
        internal readonly int Energy;

        internal Pattern(string name, bool monster, int radius, string data)
        {
            Name = name;
            Monster = monster;
            Radius = radius;
            Features = Convert.FromBase64String(data);
            for (int c = 0; c < 3; c++)
            {
                int sum = 0, squares = 0;
                for (int j = c; j < Features.Length; j += 3)
                {
                    int v = Features[j];
                    sum += v;
                    squares += v * v;
                }
                Energy += squares - sum * sum / 81;
            }
        }
    }

    // A red bar restricts the search to the area directly below it. For a
    // pickup, the row only selects references to test. It provides no bearing.
    // A match requires the entire spatial pattern, with a residual small
    // relative to its own contrast. A flat patch at the mean colour scores 0.
    private static void Appearances(Mat frame, List<Hit> hits, bool menu)
    {
        if (hits.Count == 0) return;
        using var field = new Mat(frame, new Rect(320, 140, 1280, 800));
        using var small = new Mat();
        Cv2.Resize(field, small, new Size(320, 200), interpolation: InterpolationFlags.Area);
        int initial = hits.Count;
        for (int i = 0; i < initial; i++)
        {
            var hint = hits[i];
            bool monster = hint.Source == Source.Bar;
            if (hint.Label != null || !monster && (hint.Source != Source.Pickup || hint.Name == null)) continue;

            double best = 0, other = 0;
            Rect box = default;
            string? name = null;
            foreach (var sample in Patterns)
            {
                if (monster != sample.Monster || !monster && sample.Name != hint.Name) continue;
                var (score, region) = Locate(small, sample, hint.Box, menu, hits);
                if (score > best)
                {
                    if (name != sample.Name) other = best;
                    name = sample.Name;
                    box = region;
                    best = score;
                }
                else if (name != sample.Name) other = Math.Max(other, score);
            }
            if (best < .90 || best - other < .07 || name == null) continue;
            if (monster)
            {
                // Reject overlapping bars. No label is lent to another body.
                if (hits.Any(h => h != hint && h.Source == Source.Bar &&
                    Math.Abs(h.Box.X + h.Box.Width / 2 - box.X - box.Width / 2) <= box.Width / 2 &&
                    h.Box.Y >= hint.Box.Y - 80 && h.Box.Y <= box.Bottom)) continue;
                hits[i] = new(Source.MonsterShape, box, null, "疑似" + name, best);
            }
            else hits.Add(new(Source.ItemShape, box, null, "疑似" + name, best));
        }
    }

    private static unsafe (double Score, Rect Region) Locate(Mat small, Pattern sample, Rect hint, bool menu,
        List<Hit> hits)
    {
        var pixels = (Vec3b*)small.Data;
        int best = sample.Energy / 5;
        Rect box = default;
        Span<int> offsets = stackalloc int[81];
        ReadOnlySpan<int> scales = [0, -1, 1];
        foreach (int step in scales)
        {
            int radius = sample.Radius + step * Math.Max(1, sample.Radius / 5);
            int side = 2 * radius + 1;
            int x0 = radius, x1 = 320 - radius, y0 = radius, y1 = 200 - radius;
            if (sample.Monster)
            {
                if (side * 4 > hint.Width * 2 || side * 4 < hint.Width / 2) continue;
                int xBar = (hint.X + hint.Width / 2 - 320) / 4;
                int yBar = (hint.Bottom - 140) / 4;
                x0 = Math.Max(x0, xBar - hint.Width / 7);
                x1 = Math.Min(x1, xBar + hint.Width / 7);
                y0 = Math.Max(y0, yBar + radius);
                y1 = Math.Min(y1, yBar + hint.Width / 2);
            }
            // Check the centre, then a permutation of all 80 neighbours.
            // Most background candidates terminate after a few comparisons.
            for (int k = 0; k < 81; k++)
            {
                int i = (40 + k * 31) % 81;
                offsets[k] = (int)Math.Round((i / 9 - 4) * radius / 4d) * 320 +
                             (int)Math.Round((i % 9 - 4) * radius / 4d);
            }
            var f = sample.Features;
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                var center = pixels + y * 320 + x;
                var p = *center;
                if (Math.Abs(p.Item0 - f[120]) + Math.Abs(p.Item1 - f[121]) + Math.Abs(p.Item2 - f[122]) > 68)
                    continue;
                int error = 0;
                for (int k = 0; k < 81 && error < best; k++)
                {
                    int j = 3 * ((40 + k * 31) % 81);
                    p = center[offsets[k]];
                    int b = p.Item0 - f[j], g = p.Item1 - f[j + 1], r = p.Item2 - f[j + 2];
                    error += b * b + g * g + r * r;
                }
                if (error >= best) continue;
                var region = new Rect(320 + 4 * (x - radius), 140 + 4 * (y - radius), side * 4, side * 4);
                if (menu && (region & InteractionPanel).Width > 0) continue;
                bool claimed = false;
                foreach (var hit in hits)
                    if (hit.Source is Source.ItemShape or Source.MonsterShape && (hit.Box & region).Width > 0)
                    {
                        claimed = true;
                        break;
                    }
                if (claimed) continue;
                box = region;
                best = error;
            }
        }
        GC.KeepAlive(small);
        return box.Width == 0 ? default : (1d - (double)best / sample.Energy, box);
    }
}
