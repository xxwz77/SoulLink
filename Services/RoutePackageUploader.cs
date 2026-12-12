using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    internal static class RoutePackageUploader
    {
        private const long MaxArchiveBytes = 64L * 1024 * 1024;

        private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(30)
        };

        internal static async Task<(bool Ok, string Message)> PublishAsync(
            Uri endpoint, string archivePath, string token, CancellationToken cancellationToken)
        {
            await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 65536, useAsync: true);
            if (stream.Length == 0 || stream.Length > MaxArchiveBytes)
                return (false, "请选择不超过 64 MB 的非空 ZIP 文件。");

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add(RemoteLink.PlatformHeader, RemoteLink.ClientPlatform);
            request.Headers.Add(RemoteLink.VersionHeader, RemoteLink.ClientVersion);
            request.Content = new StreamContent(stream);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");

            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            bool plainText = response.Content.Headers.ContentType?.MediaType == "text/plain";
            return response.StatusCode switch
            {
                HttpStatusCode.OK when plainText => (true, "路线包已发布。"),
                HttpStatusCode.Unauthorized => (false, "SoulLink 登录已失效，请重新登录。"),
                HttpStatusCode.Forbidden => (false, "此 SoulLink 账号未获路线上传权限，或权限已撤回。"),
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => (false, "服务器尚未启用路线包上传。"),
                HttpStatusCode.Conflict => (false, "服务器正在处理另一份路线包，请稍后重试。"),
                HttpStatusCode.RequestEntityTooLarge => (false, "路线 ZIP 上传不能超过 64 MB。"),
                HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType => (false,
                    "服务器未能校验 ZIP。请确认压缩包完好，并且路线文件放在包内的文件夹中。"),
                _ => (false, "服务器未确认发布（HTTP " + (int)response.StatusCode + "）。")
            };
        }
    }
}
