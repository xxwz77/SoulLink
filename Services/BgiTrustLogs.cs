using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    private static readonly HttpClient TrustTransfers = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(115) };

    internal static async Task TransferTrustLogAsync(string path, Stream stream, bool upload, CancellationToken token)
    {
        ActiveAccount account;
        lock (Sync) account = _activeAccount ?? throw new InvalidOperationException("请先登录 SoulLink。");
        using var life = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token, token);
        life.CancelAfter(TimeSpan.FromSeconds(115));
        using var request = CreateCloudRequest(account.Endpoint, "bgi-trust/" + path, upload ? HttpMethod.Post : HttpMethod.Get, account.Token);
        if (upload)
        {
            request.Content = new StreamContent(stream);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        }
        using var response = await TrustTransfers.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, life.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Forbidden => "日志授权已关闭或设备已离线。",
                HttpStatusCode.NotFound => "该日期没有可下载的日志，或设备尚未支持日志下载。",
                HttpStatusCode.Conflict => "设备正在处理另一份日志，请稍后重试。",
                HttpStatusCode.GatewayTimeout => "设备未及时响应，请检查设备和模块是否在线。",
                _ => $"日志传输失败（HTTP {(int)response.StatusCode}）。"
            });
        if (upload) return;
        if (response.Content.Headers.ContentType?.MediaType != "application/zip" ||
            response.Content.Headers.ContentLength is not long length || length is <= 0 or > BgiTrustLogs.MaxZip)
            throw new InvalidDataException("设备返回的日志格式或大小无效。");
        await using var input = await response.Content.ReadAsStreamAsync(life.Token).ConfigureAwait(false);
        await BgiTrustLogs.CopySnapshotAsync(input, stream, length, life.Token).ConfigureAwait(false);
    }
}

internal static class BgiTrustLogs
{
    internal const int MaxZip = 24 * 1024 * 1024;
    private const int MaxRaw = 96 * 1024 * 1024;

    private static (bool Lan, string Path)? Binding(string id)
    {
        var account = AccountScope.Accounts().FirstOrDefault(a => a.Id == id);
        if (account == null || !BgiTrust.Enabled) return null;
        if (AccountScope.IsLanAgentPaired(account)) return account.LanAgentBinding?.Length == 64 ? (true, id) : null;
        return MobileUpdateService.TrustedBgiTarget(id) is { } target ? (false, target.Path) : null;
    }

    internal static async Task SendAsync(string device, string id, string account, string? dayText, CancellationToken token)
    {
        string route = $"logs-result/{device}/{id}";
        try
        {
            var binding = await Application.Current.Dispatcher.InvokeAsync(() => Binding(account));
            if (binding == null || !DateTime.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new InvalidDataException();
            using var zipFile = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            string[] files;
            if (binding.Value.Lan)
                files = LanAgentLogs.Snapshot(account).Files.Where(f => f.Day == day).Select(f => f.Path).ToArray();
            else
            {
                string expected = BgiDailyLogProbe.ExpectedPath(binding.Value.Path, day);
                files = Directory.EnumerateFiles(Path.GetDirectoryName(expected)!, LanBgiLogName.SearchPattern)
                    .Where(f => LanBgiLogName.TryParse(Path.GetFileName(f), out var date, out _) && date == day)
                    .Take(257).ToArray();
            }
            if (files.Length is 0 or > 256) throw new InvalidDataException();
            int count = 0;
            long total = 0;
            using (var archive = new ZipArchive(zipFile, ZipArchiveMode.Create, true))
                foreach (var path in files)
                {
                    token.ThrowIfCancellationRequested();
                    using var input = BgiDataCenter.OpenTrustedLogFile(path, MaxRaw)
                        ?? throw new InvalidDataException();
                    long size = input.Length;
                    total += size;
                    if (total > MaxRaw) throw new InvalidDataException();
                    string name = Path.GetFileName(path);
                    if (!LanBgiLogName.TryParse(name, out var fileDay, out _) || fileDay != day) throw new InvalidDataException();
                    using var entry = archive.CreateEntry($"{++count:D3}/{name}", CompressionLevel.Fastest).Open();
                    await CopySnapshotAsync(input, entry, size, token).ConfigureAwait(false);
                }
            if (zipFile.Length > MaxZip || RemoteLink.BgiTrustDevice != device ||
                await Application.Current.Dispatcher.InvokeAsync(() => Binding(account)) != binding)
                throw new InvalidDataException();
            zipFile.Position = 0;
            await RemoteLink.TransferTrustLogAsync(route, zipFile, true, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (RemoteLink.BgiTrustDevice == device)
                await RemoteLink.TransferTrustLogAsync(route, Stream.Null, true, token).ConfigureAwait(false);
        }
    }

    internal static async Task CopySnapshotAsync(Stream input, Stream output, long bytes, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        while (bytes > 0)
        {
            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytes)), token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
            bytes -= n;
        }
    }
}

public static partial class BgiDataCenter
{
    internal static FileStream? OpenTrustedLogFile(string path, int limit) =>
        OpenInventoryFile(Path.GetFullPath(path), out _, limit, FileShare.ReadWrite | FileShare.Delete, allowEmpty: true);
}
