using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class BgiOnlineSources
{
    private static readonly HttpClient MirrorDownloads = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15), ConnectCallback = ConnectPublicMirrorAsync
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static bool IsPublicMirrorAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !address.IsIPv6Teredo && !(b[0] == 0x20 && b[1] == 2) &&
                !(b[0] == 0x20 && b[1] == 1 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8)));
        return b[0] is not (0 or 10 or 127) && b[0] < 224 &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127) && !(b[0] == 169 && b[1] == 254) &&
            !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
            !(b[0] == 192 && (b[1] == 168 || b[1] == 0 || (b[1] == 88 && b[2] == 99))) &&
            !(b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) &&
            !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    private static async ValueTask<Stream> ConnectPublicMirrorAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        foreach (var address in addresses)
        {
            if (!IsPublicMirrorAddress(address)) continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("无法连接公网下载地址。");
    }

    internal static async Task<string> DownloadTrustedMirrorAsync(Package release, Uri url, string folder, CancellationToken ct)
    {
        if (release.Size is not > 0 || release.Sha256 is not { Length: 64 }) throw new InvalidDataException("发布包校验信息不完整。");
        for (int i = 0; i <= 5; i++)
        {
            if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
                throw new InvalidDataException("安装包需要有效的 HTTPS 链接。");
            using var response = await MirrorDownloads.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } next) break;
                url = new Uri(url, next);
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("安装包下载失败。");
            if (response.Content.Headers.ContentLength is long size && size != release.Size)
                throw new InvalidDataException("安装包大小与发布记录不符。");
            string path = Path.Combine(folder, release.Name);
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await ReceivePackageAsync(stream, path, release.Size, release.Sha256, null, ct).ConfigureAwait(false);
            return path;
        }
        throw new InvalidDataException("安装包重定向无效。");
    }
}
