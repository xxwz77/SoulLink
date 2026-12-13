using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.CoopSeat;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SoulLink.Plugins.BgiAnomaly;

// All per-image data and OCR results are scoped to this call.
internal static class ScreenAnalysis
{
    internal static GameScreen Analyze(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var original = AnomalyStore.Decode(bytes);
        return Analyze(original, ct);
    }

    internal static GameScreen Analyze(BitmapSource original, CancellationToken ct)
    {
        if (Math.Abs(original.PixelWidth * 9 - original.PixelHeight * 16) > 16)
            throw new InvalidDataException("请提供 16:9 的完整游戏画面，去掉桌面和窗口边框。");
        BitmapSource scaled = original.PixelWidth == 1920 && original.PixelHeight == 1080 ? original :
            new TransformedBitmap(original, new ScaleTransform(1920d / original.PixelWidth, 1080d / original.PixelHeight));
        var frame = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        OcrEngine? ocr = null;
        AnomalyImage Crop(ScreenRules.Area area)
        {
            ct.ThrowIfCancellationRequested();
            byte[] pixels = new byte[area.Width * area.Height * 4];
            frame.CopyPixels(new Int32Rect(area.X, area.Y, area.Width, area.Height), pixels, area.Width * 4, 0);
            return new(area.Width, area.Height, pixels);
        }

        bool Match(string name, ScreenRules.Area area, double threshold)
        {
            ct.ThrowIfCancellationRequested();
            using var input = typeof(ScreenAnalysis).Assembly.GetManifestResourceStream("Screen." + name + ".png")
                ?? throw new InvalidDataException("缺少游戏界面识别模板。");
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            var image = AnomalyStore.Pixels(AnomalyStore.Decode(buffer.ToArray()));
            if (name == "MapScaleButtonFastDrag")
            {
                var data = image.Pixels.ToArray();
                for (int i = 0; i < data.Length; i += 4)
                    if (data[i] == 0 && data[i + 1] == 255 && data[i + 2] == 0) data[i + 3] = 0;
                image = new(image.Width, image.Height, data);
            }
            var template = AnomalyTemplateMatcher.Prepare(image, ct);
            if (template == null) return false;
            // The managed matcher measures absolute colour error, not normalized correlation.
            return AnomalyTemplateMatcher.Find(Crop(area), template, threshold, ct) != null;
        }

        string Text(ScreenRules.Area area)
        {
            var image = Crop(area);
            if (area.Width < 600 && area.Height < 850)
            {
                var source = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null, image.Pixels.ToArray(), image.Width * 4);
                image = AnomalyStore.Pixels(new TransformedBitmap(source, new ScaleTransform(2, 2)));
            }
            ocr ??= OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) is { } zh
                ? OcrEngine.TryCreateFromLanguage(zh) : OcrEngine.TryCreateFromUserProfileLanguages();
            if (ocr == null) return "";
            using var writer = new DataWriter();
            writer.WriteBytes(image.Pixels.ToArray());
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, image.Width, image.Height);
            var result = ocr.RecognizeAsync(bitmap).AsTask(ct).GetAwaiter().GetResult();
            return string.Concat(result.Lines.SelectMany(line => line.Words).Select(word => word.Text)).Replace(" ", "");
        }

        var slider = new ScreenRules.Area(30, 440, 45, 200);
        var prompt = new ScreenRules.Area(840, 977, 240, 83);
        return ScreenRules.Detect((name, area, _) => Match(name, area, name.StartsWith("bag_", StringComparison.Ordinal) ? 0.90 : 0.94),
            () => Match("MapScaleButton", slider, 0.91) || Match("MapScaleButtonFastDrag", slider, 0.94),
            () => Match("enter_game", prompt, 0.93) || Text(prompt) == "点击进入", Text,
            () => Match("revive", new(835, 950, 250, 108), 0.94) || Text(new(850, 950, 215, 108)) == "复苏");
    }
}
