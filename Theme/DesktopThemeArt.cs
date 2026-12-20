using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Theme;

internal static class DesktopThemeArt
{
    private static readonly Dictionary<string, BitmapSource?> Previews = new(StringComparer.Ordinal);

    // WPF callers run on the UI dispatcher. Only successful, fixed-size embedded resources
    // are keyed here. A theme switch can release its full-resolution images immediately.
    private static readonly Dictionary<string, WeakReference<BitmapSource>> Originals = new(StringComparer.Ordinal);

    internal static BitmapSource? Portrait(string id, int decodeWidth = 0)
        => Still(id, decodeWidth);

    internal static BitmapSource? Still(string id, int decodeWidth = 0)
    {
        if (decodeWidth == 0 && Originals.TryGetValue(id, out var weak) && weak.TryGetTarget(out var current))
            return current;
        using Stream? stream = Open(id);
        if (stream == null) return null;
        var bitmap = Decode(stream, decodeWidth);
        if (decodeWidth == 0) Originals[id] = new(bitmap);
        return bitmap;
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
