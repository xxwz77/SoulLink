using System;
using System.Numerics;

namespace SoulLink.CoopSeat;

// Inputs are min(B,G,R) for the normalized HUD rectangle (1679,985,44,14).
// Null preserves the distinction between a read and an absent/unknown timer.
internal static partial class CooldownGlyphs
{
    internal const int X = 1679;
    internal const int Y = 985;
    internal const int Width = 44;
    internal const int Height = 14;
    private const int GlyphWidth = 8;
    private const double MaxDistance = .27;
    private const double MinimumMargin = .045;

    private readonly record struct Span(int Left, int Right, int Top, int Bottom);
    private readonly record struct Template(int Width, UInt128 Pixels);

    internal static int? Read(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != Width * Height) return null;
        System.Span<Span> spans = stackalloc Span[4];
        int count = 0;
        int left = -1, top = Height, bottom = 0, ink = 0;
        for (int x = 0; x <= Width; x++)
        {
            int columnTop = Height, columnBottom = 0, columnInk = 0;
            if (x < Width)
                for (int y = 0; y < Height; y++)
                    if (pixels[y * Width + x] >= 205)
                    {
                        columnTop = Math.Min(columnTop, y);
                        columnBottom = y + 1;
                        columnInk++;
                    }
            if (columnInk > 0)
            {
                if (left < 0) left = x;
                top = Math.Min(top, columnTop);
                bottom = Math.Max(bottom, columnBottom);
                ink += columnInk;
            }
            else if (left >= 0)
            {
                if (x - left > 1 || ink > 1)
                {
                    if (count == spans.Length) return null;
                    spans[count++] = new(left, x, top, bottom);
                }
                left = -1;
                top = Height;
                bottom = ink = 0;
            }
        }
        if (count is not (3 or 4)) return null;
        int tenths = 0;
        for (int i = 0; i < count; i++)
        {
            var span = spans[i];
            int width = span.Right - span.Left;
            int height = span.Bottom - span.Top;
            if (i == count - 2)
            {
                int minimumLeft = count == 3 ? 15 : 20;
                int maximumLeft = count == 3 ? 22 : 26;
                if (span.Left < minimumLeft || span.Left > maximumLeft || width is < 2 or > 4 ||
                    span.Top < 10 || height > 4 || span.Bottom < 13)
                    return null;
                continue;
            }
            if (width is < 3 or > 12 || height is < 11 or > 14 || span.Top > 2 || span.Bottom < 13)
                return null;
            UInt128 bits = 0;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < GlyphWidth; x++)
                {
                    int sourceX = span.Left + (2 * x + 1) * width / (2 * GlyphWidth);
                    int sourceY = span.Top + (2 * y + 1) * height / (2 * Height);
                    bits = (bits << 1) | (pixels[sourceY * Width + sourceX] >= 205 ? UInt128.One : UInt128.Zero);
                }
            int? digit = ReadDigit(width, bits);
            if (digit is null || i == 0 && count == 4 && digit == 0) return null;
            tenths = tenths * 10 + digit.Value;
        }
        return tenths is >= 1 and <= 165 ? tenths * 100 : null;
    }

    private static int PopCount(UInt128 value) =>
        BitOperations.PopCount((ulong)(value >> 64)) + BitOperations.PopCount((ulong)value);

    private static int? ReadDigit(int width, UInt128 bits)
    {
        int selected = -1;
        double best = double.PositiveInfinity, second = double.PositiveInfinity;
        for (int digit = 0; digit < Templates.Length; digit++)
        {
            double score = double.PositiveInfinity;
            foreach (var template in Templates[digit])
                score = Math.Min(score, (double)PopCount(bits ^ template.Pixels) / PopCount(bits | template.Pixels)
                    + Math.Abs(width - template.Width) * .023);
            if (score < best)
            {
                second = best;
                best = score;
                selected = digit;
            }
            else if (score < second)
                second = score;
        }
        return best <= MaxDistance && second - best >= MinimumMargin ? selected : null;
    }
}
