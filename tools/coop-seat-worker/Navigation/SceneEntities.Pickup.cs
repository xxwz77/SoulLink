using System.IO.Compression;
using System.Numerics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    private static readonly Rect PromptArea = new(1090, 325, 67, 430);
    private sealed record Glyph(string Name, int Width, int Height, int Count, ulong[] Bits);
    private static readonly Lazy<Glyph[]> Templates = new(ReadTemplates);

    private static bool Interaction(string name) => name is "调查" or "镇压沙暴" or "七天神像" or "烹饪";
    private static string[] Names(string table) =>
        table.Split(['|', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private static Glyph[] ReadTemplates()
    {
        using var bytes = new MemoryStream(Convert.FromBase64String(PickupMasks));
        using var reader = new ZLibStream(bytes, CompressionMode.Decompress);
        List<Glyph> bank = [];
        Span<byte> buffer = stackalloc byte[18 * 26];
        foreach (string name in Names(PickupNames))
        {
            int w = reader.ReadByte(), h = reader.ReadByte(), stride = (w + 7) / 8;
            if (w is < 1 or > 140 || h is < 1 or > 26) throw new InvalidDataException("拾取模板尺寸异常。");
            reader.ReadExactly(buffer[..(stride * h)]);
            ulong[] bits = new ulong[h * 3];
            int count = 0;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if ((buffer[y * stride + x / 8] & (128 >> (x & 7))) == 0) continue;
                bits[3 * y + x / 64] |= 1UL << (x & 63);
                count++;
            }
            bank.Add(new(name, w, h, count, bits));
        }
        if (reader.ReadByte() != -1) throw new InvalidDataException("拾取模板名称与字形数量不符。");
        return bank.ToArray();
    }

    private bool PickupRows(Mat frame, List<Hit> output)
    {
        using var area = new Mat(frame, PromptArea);
        using var light = new Mat();
        Cv2.InRange(area, Scalar.All(200), Scalar.All(255), light);
        if (Cv2.CountNonZero(light) < 320) return false;
        var key = prompt ??= GameVision.Load("F_Dialogue.png");
        if (GameVision.Match(frame, key, PromptArea, .925, out double keyScore) is not Point hit) return false;
        int top = hit.Y - key.Height / 2, bottom = top + key.Height;
        if (GameVision.Match(frame, key, new Rect(PromptArea.X, PromptArea.Y,
                PromptArea.Width, top - PromptArea.Y), .925) != null ||
            GameVision.Match(frame, key, new Rect(PromptArea.X, bottom,
                PromptArea.Width, PromptArea.Bottom - bottom), .925) != null)
            return true;

        // Anchor every line to the measured key, not to a route's expected
        // item. Duplicate names in two adjacent rows remain two observations.
        for (int offset = -5; offset <= 5; offset++)
        {
            int center = hit.Y + offset * 72;
            if (center is < 325 or > 755) continue;
            var line = new Rect(hit.X - key.Width / 2 + 116, center - 21, 272, 42);
            if (ReadRow(frame, line, keyScore) is { } row) output.Add(row);
        }
        return true;
    }

    private static int Stroke(Vec3b p)
    {
        int b = p.Item0, g = p.Item1, r = p.Item2;
        if (g >= 165 && g - b >= 62 && g - r >= 23 && r >= 85) return 1;
        if (b >= 175 && g >= 158 && Math.Min(b, g) - r >= 68) return 2;
        if (b >= 165 && r >= 160 && Math.Min(b, r) - g >= 39) return 3;
        int min = Math.Min(r, Math.Min(g, b));
        return min >= 150 && Math.Max(r, Math.Max(g, b)) - min <= 35 ? 4 : 0;
    }

    private static unsafe Hit? ReadRow(Mat frame, Rect line, double keyScore)
    {
        Span<int> counts = stackalloc int[5];
        counts.Clear();
        Span<byte> mask = stackalloc byte[line.Width * line.Height];
        for (int y = 0; y < line.Height; y++)
        {
            var row = (Vec3b*)frame.Ptr(line.Y + y) + line.X;
            for (int x = 0; x < line.Width; x++)
            {
                int tone = Stroke(row[x]);
                mask[y * line.Width + x] = (byte)tone;
                if (x < 56) counts[tone]++;
            }
        }
        int color = 4;
        for (int i = 1; i <= 3; i++) if (counts[i] > counts[color]) color = i;
        if (counts[color] < 64) return null;

        int left = line.Width, right = -1, top = line.Height, bottom = -1, count = 0;
        for (int y = 0; y < line.Height; y++)
        for (int x = 0; x < line.Width; x++)
        {
            ref byte bit = ref mask[y * line.Width + x];
            bit = bit == color ? (byte)1 : (byte)0;
            if (bit == 0) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
            count++;
        }
        int w = right - left + 1, h = bottom - top + 1;
        if (left > 15 || right >= line.Width - 1 || w < 32 || h is < 17 or > 30 ||
            Math.Abs(top + h / 2 - 21) > 4 || count < w * h * .16 || count > w * h * .78) return null;

        var box = new Rect(line.X + left, line.Y + top, w, h);
        var ink = Ink.Crop(mask, line.Width, left, top, w, h);
        var (name, score, margin) = MatchGlyph(ink, count);
        if (name != null && Interaction(name)) return null;
        return new(Source.Pickup, box, name == null ? ink : null, name, score)
        {
            Immediate = name != null && keyScore >= .94 &&
                (score >= .94 && margin >= .13 || score >= .915 && margin >= .20)
        };
    }

    private static (string? Name, double Score, double Margin) MatchGlyph(Ink ink, int count)
    {
        // A number of the original samples end halfway through a long
        // label. Send the complete line to OCR instead of matching a prefix.
        if (ink.Width > 140) return default;
        Span<ulong> bits = stackalloc ulong[3 * ink.Height];
        bits.Clear();
        for (int y = 0; y < ink.Height; y++)
        for (int x = 0; x < ink.Width; x++)
            if (ink.Pixels[y * ink.Width + x] != 0) bits[3 * y + x / 64] |= 1UL << (x & 63);

        string? name = null;
        double best = 0, second = 0;
        foreach (var sample in Templates.Value)
        {
            if (sample.Name.Length > 5 || Math.Abs(sample.Width - ink.Width) > 6 ||
                Math.Abs(sample.Height - ink.Height) > 4 ||
                Math.Min(sample.Count, count) < .66 * Math.Max(sample.Count, count)) continue;
            int peak = 0;
            for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                int end = 3 * Math.Min(ink.Height, sample.Height - dy);
                int overlap = 0;
                for (int i = 3 * Math.Max(0, -dy); i < end; i++)
                {
                    ulong moved = dx < 0 ? bits[i] >> -dx : bits[i] << dx;
                    overlap += BitOperations.PopCount(moved & sample.Bits[i + dy * 3]);
                }
                peak = Math.Max(peak, overlap);
            }
            double score = 2d * peak / (sample.Count + count);
            if (score > best)
            {
                if (name != sample.Name) second = best;
                best = score;
                name = sample.Name;
            }
            else if (name != sample.Name) second = Math.Max(second, score);
        }
        return best >= .90 && best - second >= .08 ? (name, best, best - second) : default;
    }
}
