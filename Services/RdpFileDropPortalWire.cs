using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record RdpFileDropPortalRequest(long Window, int X, int Y, string[] Paths);

internal static class RdpFileDropPortalWire
{
    internal const string PipePrefix = "SoulLink_RdpFileDrop_";
    internal const int MaxPaths = 512;
    private const int MaxMessage = 2 * 1024 * 1024;

    internal static async Task WriteAsync(Stream stream, RdpFileDropPortalRequest request)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(request);
        if (data.Length > MaxMessage) throw new InvalidDataException();
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await stream.WriteAsync(header).ConfigureAwait(false);
        await stream.WriteAsync(data).ConfigureAwait(false);
    }

    internal static async Task<RdpFileDropPortalRequest?> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[sizeof(int)];
        if (await stream.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), token).ConfigureAwait(false);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (count <= 0 || count > MaxMessage) throw new InvalidDataException();
        byte[] data = new byte[count];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<RdpFileDropPortalRequest>(data)
            ?? throw new InvalidDataException();
    }
}
