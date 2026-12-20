using System;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal static class NativeRdpClipboardData
{
    internal const uint UnicodeText = 13, Dib = 8;
    internal const int TextLimit = 1024 * 1024;

    internal static int ValidLength(uint format, ReadOnlySpan<byte> data, bool fromWindows)
    {
        if (format == Dib)
        {
            int size = NativeRdpDib.ValidLength(data);
            return size > 0 ? size : -1;
        }
        if (format != UnicodeText || data.Length > TextLimit + (fromWindows ? 2 : 0) || (data.Length & 1) != 0)
            return -1;
        var chars = MemoryMarshal.Cast<byte, char>(data);
        int end = chars.IndexOf('\0');
        if (fromWindows ? end < 0 : end >= 0) return -1;
        if (fromWindows) chars = chars[..end];
        for (int i = 0; i < chars.Length; i++)
        {
            if (!char.IsSurrogate(chars[i])) continue;
            if (i + 1 == chars.Length || !char.IsSurrogatePair(chars[i], chars[i + 1])) return -1;
            i++;
        }
        return chars.Length * 2;
    }
}
