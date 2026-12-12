using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class StandaloneDownload
{
    internal static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = TimeSpan.FromMinutes(5) };

    internal static Uri DirectoryFor(string client, string version)
    {
        var origin = CloudUpdater.OfficialDownloadEndpoint;
        if (origin?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("未找到官方下载地址，请使用完整安装包更新电脑端。");
        return new Uri(origin, $"/api/windows-update/clients/{client}/{version}/");
    }

    internal enum Phase { Connecting, Downloading, Verifying }
    internal readonly record struct Transfer(Phase Phase, long Received, long Total, double BytesPerSecond = 0);

    internal static async Task CopyAsync(Stream source, Stream destination, long size,
        CancellationTokenSource idle, TimeSpan timeout, IProgress<Transfer>? progress)
    {
        byte[] buffer = new byte[65536];
        long received = 0, lastBytes = 0;
        long lastTick = Stopwatch.GetTimestamp();
        idle.CancelAfter(timeout);
        progress?.Report(new(Phase.Downloading, 0, size));
        while (received < size)
        {
            int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(size - received, buffer.Length)),
                idle.Token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("独立客户端未下载完整。");
            idle.CancelAfter(timeout);
            await destination.WriteAsync(buffer.AsMemory(0, n), idle.Token).ConfigureAwait(false);
            received += n;
            var elapsed = Stopwatch.GetElapsedTime(lastTick);
            if (elapsed.TotalMilliseconds < 250 && received < size) continue;
            double speed = (received - lastBytes) / Math.Max(0.001, elapsed.TotalSeconds);
            progress?.Report(new(Phase.Downloading, received, size, speed));
            lastTick = Stopwatch.GetTimestamp();
            lastBytes = received;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), idle.Token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("下载文件超过签名声明大小。");
    }
}
