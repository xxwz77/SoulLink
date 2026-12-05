using System;
using System.Collections.Generic;
using System.Threading;

namespace SoulLink.Plugins.BgiAnomaly;

/// <summary>Tightly packed, straight-alpha BGRA pixels. Ownership of the buffer transfers to this image.</summary>
internal sealed class AnomalyImage
{
    internal const int MaxPixels = 8 * 1024 * 1024;
    internal const int MaxDimension = 8192;
    private readonly byte[] _pixels;

    internal AnomalyImage(int width, int height, byte[] bgra32)
    {
        ArgumentNullException.ThrowIfNull(bgra32);
        if (!IsSupportedSize(width, height))
            throw new ArgumentOutOfRangeException(nameof(width), "图片尺寸超过识别上限。");
        if (bgra32.Length != width * height * 4)
            throw new ArgumentException("像素缓冲区必须是连续的 BGRA32。", nameof(bgra32));
        Width = width;
        Height = height;
        _pixels = bgra32;
    }

    internal static bool IsSupportedSize(int width, int height) =>
        width is > 0 and <= MaxDimension && height is > 0 and <= MaxDimension &&
        (long)width * height <= MaxPixels;

    internal int Width { get; }
    internal int Height { get; }
    internal ReadOnlySpan<byte> Pixels => _pixels;
}

internal readonly record struct AnomalyMatch(int X, int Y, int Width, int Height, double Score)
{
    internal int CenterX => X + Width / 2;
    internal int CenterY => Y + Height / 2;
}

internal sealed class AnomalyTemplate(int width, int height, AnomalyTemplate.Sample[] samples)
{
    internal readonly record struct Sample(int X, int Y, byte Blue, byte Green, byte Red, byte Alpha);

    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal ReadOnlySpan<Sample> Samples => samples;
}

internal static class AnomalyTemplateMatcher
{
    private const int DenseSampleLimit = 384;
    private const int ScreeningSamples = 12;
    private const int ComparisonBudget = 24 * 1024 * 1024;
    private const int RegionCountPerAxis = 8;
    private const int GlobalCandidates = 32;
    private const int MaxChannelError = 255;

    private readonly record struct Probe(int Offset, byte Blue, byte Green, byte Red, byte Alpha);
    private readonly record struct Candidate(int X, int Y, int Error);

    internal static AnomalyTemplate? Prepare(AnomalyImage template, CancellationToken cancellationToken = default)
    {
        var pixels = template.Pixels;
        int visible = 0;
        long sumBlue = 0, sumGreen = 0, sumRed = 0, totalOpacity = 0;
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            if ((offset & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
            int alpha = pixels[offset + 3];
            if (alpha == 0) continue;
            visible++;
            totalOpacity += alpha;
            sumBlue += pixels[offset] * alpha;
            sumGreen += pixels[offset + 1] * alpha;
            sumRed += pixels[offset + 2] * alpha;
        }
        if (visible == 0) return null;

        // Draw evenly spaced quantiles of the visible pixels. Small templates retain every pixel.
        int sampleCount = Math.Min(DenseSampleLimit, visible);
        var dense = new AnomalyTemplate.Sample[sampleCount];
        int index = 0;
        int quantile = SampleIndex(0, visible, sampleCount);
        for (int offset = 0, ordinal = 0; index < dense.Length; offset += 4)
        {
            if ((offset & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
            byte alpha = pixels[offset + 3];
            if (alpha == 0 || ordinal++ != quantile) continue;
            int position = offset / 4;
            dense[index++] = new(position % template.Width, position / template.Width,
                pixels[offset], pixels[offset + 1], pixels[offset + 2], alpha);
            quantile = SampleIndex(index, visible, sampleCount);
        }

        int blue = (int)(sumBlue / totalOpacity);
        int green = (int)(sumGreen / totalOpacity);
        int red = (int)(sumRed / totalOpacity);
        var ordered = new AnomalyTemplate.Sample[sampleCount];
        int screening = Math.Min(ScreeningSamples, dense.Length);
        var used = new bool[dense.Length];
        // Give screening geographically distinct samples with color contrast against the template's average.
        for (int bucket = 0; bucket < screening; bucket++)
        {
            int start = bucket * dense.Length / screening;
            int end = (bucket + 1) * dense.Length / screening;
            int chosen = start, greatest = -1;
            for (int sample = start; sample < end; sample++)
            {
                var point = dense[sample];
                int contrast = (1 + ColorError(blue, green, red, point.Blue, point.Green, point.Red)) * point.Alpha;
                if (contrast <= greatest) continue;
                greatest = contrast;
                chosen = sample;
            }
            used[chosen] = true;
            ordered[bucket] = dense[chosen];
        }
        for (int sample = 0, rest = screening; sample < dense.Length; sample++)
            if (!used[sample]) ordered[rest++] = dense[sample];
        return new(template.Width, template.Height, ordered);
    }

    internal static AnomalyMatch? Find(AnomalyImage frame, AnomalyTemplate template, double threshold,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1) return null;
        int columns = frame.Width - template.Width + 1;
        int rows = frame.Height - template.Height + 1;
        if (columns <= 0 || rows <= 0) return null;

        int stride = frame.Width * 4;
        var probes = new Probe[template.Samples.Length];
        int maximumError = 0;
        for (int i = 0; i < probes.Length; i++)
        {
            var sample = template.Samples[i];
            probes[i] = new(sample.Y * stride + sample.X * 4, sample.Blue, sample.Green, sample.Red, sample.Alpha);
            maximumError += sample.Alpha * MaxChannelError;
        }
        int cutoff = (int)Math.Floor(maximumError * (1 - threshold) + 1e-8);
        var pixels = frame.Pixels;
        long comparisons = (long)columns * rows * probes.Length;
        Candidate? best = comparisons <= ComparisonBudget || probes.Length <= ScreeningSamples
            ? Search(pixels, stride, columns, rows, probes, cutoff, cancellationToken)
            : ScreenAndRefine(pixels, stride, columns, rows, probes, cutoff, cancellationToken);
        return best is { } match
            ? new(match.X, match.Y, template.Width, template.Height, 1 - (double)match.Error / maximumError)
            : null;
    }

    private static Candidate? Search(ReadOnlySpan<byte> frame, int stride, int columns, int rows,
        ReadOnlySpan<Probe> probes, int cutoff, CancellationToken cancellationToken)
    {
        Candidate? best = null;
        for (int y = 0; y < rows; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < columns; x++)
            {
                int error = Measure(frame, y * stride + x * 4, probes, cutoff);
                if (error > cutoff) continue;
                best = new(x, y, error);
                if (error == 0) return best;
                cutoff = error - 1; // On a tie, keep the uppermost, leftmost match.
            }
        }
        return best;
    }

    private static Candidate? ScreenAndRefine(ReadOnlySpan<byte> frame, int stride, int columns, int rows,
        ReadOnlySpan<Probe> probes, int cutoff, CancellationToken cancellationToken)
    {
        // Visit every valid native-pixel position. On large images, keep the strongest
        // screening candidates globally and in spatial regions, then score them with all probes.
        int screening = Math.Min(probes.Length, Math.Clamp(ComparisonBudget / (columns * rows), 3, ScreeningSamples));
        var firstProbes = probes[..screening];
        var local = new Candidate?[RegionCountPerAxis * RegionCountPerAxis];
        var global = new PriorityQueue<Candidate, int>(GlobalCandidates);
        int exactChecksLeft = ComparisonBudget / (8 * probes.Length);
        for (int y = 0; y < rows; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int regionRow = y * RegionCountPerAxis / rows * RegionCountPerAxis;
            for (int x = 0; x < columns; x++)
            {
                int offset = y * stride + x * 4;
                int error = Measure(frame, offset, firstProbes, cutoff);
                if (error > cutoff) continue;
                var candidate = new Candidate(x, y, error);
                // A fully verified zero-error match is optimal. Cap these checks in repetitive frames.
                if (error == 0 && exactChecksLeft > 0)
                {
                    exactChecksLeft--;
                    if (Measure(frame, offset, probes[screening..], 0) == 0) return candidate;
                }
                int region = regionRow + x * RegionCountPerAxis / columns;
                if (local[region] is not { } regional || error < regional.Error)
                    local[region] = candidate;

                if (global.Count < GlobalCandidates)
                    global.Enqueue(candidate, -error);
                else if (global.TryPeek(out var weakest, out _) && error < weakest.Error)
                    global.DequeueEnqueue(candidate, -error);
            }
        }

        Candidate? best = null;
        var visited = new HashSet<(int X, int Y)>();
        foreach (var candidate in local)
            if (candidate is { } item)
                Refine(item, frame, stride, probes, cutoff, visited, ref best);
        foreach (var (candidate, _) in global.UnorderedItems)
            Refine(candidate, frame, stride, probes, cutoff, visited, ref best);
        cancellationToken.ThrowIfCancellationRequested();
        return best;
    }

    private static void Refine(Candidate candidate, ReadOnlySpan<byte> frame, int stride,
        ReadOnlySpan<Probe> probes, int cutoff, HashSet<(int X, int Y)> visited, ref Candidate? best)
    {
        if (!visited.Add((candidate.X, candidate.Y))) return;
        int limit = best?.Error ?? cutoff;
        int error = Measure(frame, candidate.Y * stride + candidate.X * 4, probes, limit);
        if (error > limit) return;
        if (best is { } prior && error == prior.Error &&
            (candidate.Y > prior.Y || candidate.Y == prior.Y && candidate.X >= prior.X)) return;
        best = candidate with { Error = error };
    }

    private static int Measure(ReadOnlySpan<byte> frame, int origin, ReadOnlySpan<Probe> probes, int limit)
    {
        int error = 0;
        foreach (var probe in probes)
        {
            int offset = origin + probe.Offset;
            error += probe.Alpha * ColorError(frame[offset], frame[offset + 1], frame[offset + 2],
                probe.Blue, probe.Green, probe.Red);
            if (error > limit) break;
        }
        return error;
    }

    private static int SampleIndex(int index, int visible, int count) =>
        (int)(((2L * index + 1) * visible) / (2 * count));

    private static int ColorError(int blue, int green, int red, int otherBlue, int otherGreen, int otherRed) =>
        Math.Max(Math.Abs(blue - otherBlue), Math.Max(Math.Abs(green - otherGreen), Math.Abs(red - otherRed)));
}
