using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record RdpFileDropPortalRequest(long Window, int X, int Y, string[] Paths);

internal enum RdpFileDropPortalStatus : byte
{
    Ready = 1,
    DropTargetUnavailable = 2,
    ExplorerTrackingUnavailable = 3,
}

internal static class RdpFileDropPortalWire
{
    internal const string PipePrefix = "SoulLink_RdpFileDrop_";
    internal const int AccessDeniedExitCode = 5; // ERROR_ACCESS_DENIED
    internal const int MaxPaths = 512;
    private const int MaxMessage = 2 * 1024 * 1024;
    private const byte StartupMarker = 0xA6;

    internal static Task WriteStartupAsync(Stream stream, RdpFileDropPortalStatus status)
        => stream.WriteAsync(new byte[] { StartupMarker, (byte)status }).AsTask();

    internal static async Task<RdpFileDropPortalStatus> ReadStartupAsync(Stream stream, CancellationToken ct)
    {
        byte[] bytes = new byte[2];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var status = (RdpFileDropPortalStatus)bytes[1];
        if (bytes[0] != StartupMarker || !Enum.IsDefined(status))
            throw new InvalidDataException("文件拖放组件与当前版本不匹配，请重新安装完整更新包。");
        return status;
    }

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
