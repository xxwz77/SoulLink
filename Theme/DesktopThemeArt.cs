using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Theme;

internal static class DesktopThemeArt
{
    private static readonly Dictionary<string, BitmapSource?> Previews = new(StringComparer.Ordinal);

    internal static BitmapSource? Portrait(string id, int decodeWidth = 0)
        => Still(id, decodeWidth);

    internal static BitmapSource? Still(string id, int decodeWidth = 0)
    {
        using Stream? stream = Open(id);
        return stream == null ? null : Decode(stream, decodeWidth);
    }

    internal static BitmapSource? Preview(DesktopPalette palette)
    {
        if (palette.IsPlain) return null;
        if (!Previews.TryGetValue(palette.Id, out BitmapSource? preview))
        {
            preview = Still(palette.Id, 320);
            Previews.Add(palette.Id, preview);
        }
        return preview;
    }

    internal static Stream? Open(string id) =>
        Resource(id, ".jpg") ?? Resource(id, ".png");

    private static Stream? Resource(string id, string suffix) =>
        typeof(DesktopThemeArt).Assembly.GetManifestResourceStream("SoulLink.DesktopThemes." + id + suffix);

    private static BitmapSource Decode(Stream stream, int decodeWidth = 0)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (decodeWidth > 0) bitmap.DecodePixelWidth = decodeWidth;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

}
