using System.Collections.Frozen;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    private sealed record Ink(int Width, int Height, byte[] Pixels)
    {
        internal static Ink Crop(ReadOnlySpan<byte> mask, int stride, int x, int y, int w, int h)
        {
            var pixels = new byte[w * h];
            for (int i = 0; i < h; i++) mask.Slice((y + i) * stride + x, w).CopyTo(pixels.AsSpan(i * w));
            return new(w, h, pixels);
        }
    }

    private readonly CancellationTokenSource stop = new();
    private Task<(Track Track, string? Name)[]>? pending;
    private long submitted;
    private volatile bool unavailable;
    private OcrEngine? engine;
    private static readonly FrozenDictionary<string, string> Monsters =
        Names(EnemyNames).ToFrozenDictionary(n => n.Replace(" ", ""), StringComparer.Ordinal);
    private static readonly FrozenDictionary<string, string> Items =
        Names(PickupNames).Concat(Names(AdditionalItems)).Append(CrystalName).Where(n => !Interaction(n)).Distinct()
            .ToFrozenDictionary(n => n.Replace(" ", ""), StringComparer.Ordinal);

    private void CompleteReads()
    {
        if (pending is not { IsCompletedSuccessfully: true }) return;
        foreach (var (track, name) in pending.Result) track.Record(name, submitted);
        pending = null;
    }

    private void SubmitReads(List<Hit> current, long now)
    {
        if (unavailable || pending != null || current.Count == 0 || now - submitted < 120) return;
        var batch = current.Where(h => h.Label != null && h.Name == null)
            .OrderBy(h => h.History.LastTry).Take(3).ToArray();
        if (batch.Length == 0) return;
        foreach (var hit in batch) hit.History.LastTry = now;
        submitted = now;
        pending = Task.Run(() => ReadAsync(batch, stop.Token));
    }

    private static string? Exact(string text, bool item, int width, int height, double start, double end)
    {
        if (start > height * .30 || end < width - height * .30) return null;
        string key = text.Replace(" ", "");
        return (item ? Items : Monsters).TryGetValue(key, out var name) &&
            width <= height * (key.Length * 1.25 + .2) && width >= height * key.Length * .65 ? name : null;
    }

    // Independent optional Windows recognizer. Only bounded copies of ink
    // reach the worker. It never retains a Mat or touches navigation OCR.
    private async Task<(Track Track, string? Name)[]> ReadAsync(Hit[] batch, CancellationToken ct)
    {
        try
        {
            if (engine == null)
            {
                var language = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(x =>
                    x.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
                    x.LanguageTag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase));
                if (language == null || (engine = OcrEngine.TryCreateFromLanguage(language)) == null)
                {
                    unavailable = true;
                    return [];
                }
            }

            var results = new (Track, string?)[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var hit = batch[i];
                var glyph = hit.Label!;
                const int pad = 24;
                int w = glyph.Width * 2 + pad * 2, h = glyph.Height * 2 + pad * 2;
                var bytes = new byte[w * h];
                Array.Fill(bytes, (byte)255);
                for (int y = 0; y < glyph.Height; y++)
                for (int x = 0; x < glyph.Width; x++)
                {
                    if (glyph.Pixels[y * glyph.Width + x] == 0) continue;
                    int k = (pad + 2 * y) * w + pad + 2 * x;
                    bytes[k] = bytes[k + 1] = bytes[k + w] = bytes[k + w + 1] = 0;
                }

                using var writer = new DataWriter();
                writer.WriteBytes(bytes);
                using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(),
                    BitmapPixelFormat.Gray8, w, h);
                var result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
                string? name = null;
                if (result.Lines.Count == 1 && result.Lines[0].Words is { Count: > 0 } words)
                    name = Exact(string.Concat(words.Select(x => x.Text)), hit.Source == Source.Pickup,
                        glyph.Width * 2, glyph.Height * 2, words[0].BoundingRect.X - pad,
                        words[^1].BoundingRect.Right - pad);
                results[i] = (hit.History, name);
            }
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception)
        {
            // A machine without the optional Chinese language pack still
            // supports native pickup templates and unlabelled health bars.
            unavailable = true;
            return [];
        }
    }
}
