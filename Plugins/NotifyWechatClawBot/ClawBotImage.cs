using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static partial class ChannelProvider
{
    private const string CdnUpload = "https://novac2c.cdn.weixin.qq.com/c2c/upload";

    private static async Task SendImageAsync(ChannelContext c, Account account, string contextToken, byte[] image,
        CancellationToken ct)
    {
        try
        {
            var fileKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            using var aes = Aes.Create();
            aes.Key = RandomNumberGenerator.GetBytes(16);
            var keyHex = Convert.ToHexStringLower(aes.Key);
            var ciphertext = aes.EncryptEcb(image, PaddingMode.PKCS7);

            var upload = await PostAsync(c, account.BaseUrl, "getuploadurl", account.BotToken, new
            {
                filekey = fileKey,
                media_type = 1,
                to_user_id = account.UserId,
                rawsize = image.Length,
                rawfilemd5 = Convert.ToHexStringLower(MD5.HashData(image)),
                filesize = ciphertext.Length,
                no_need_thumb = true,
                aeskey = keyHex,
                base_info = BaseInfo(),
            }, ct).ConfigureAwait(false);
            EnsureSuccess(upload, "准备截图上传");

            var url = ReadString(upload, "upload_full_url");
            if (url.Length == 0)
            {
                var parameter = ReadString(upload, "upload_param");
                if (parameter.Length == 0)
                    throw new InvalidOperationException("微信 ClawBot 响应缺少上传地址。");
                url = $"{CdnUpload}?encrypted_query_param={Uri.EscapeDataString(parameter)}&filekey={fileKey}";
            }
            var downloadParameter = await UploadToCdnAsync(c, url, ciphertext, ct).ConfigureAwait(false);

            await SendItemAsync(c, account, contextToken, new
            {
                type = 2,
                image_item = new
                {
                    media = new
                    {
                        encrypt_query_param = downloadParameter,
                        aes_key = Convert.ToBase64String(Encoding.ASCII.GetBytes(keyHex)),
                        encrypt_type = 1,
                    },
                    mid_size = ciphertext.Length,
                },
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException)
        {
            if (c.IsFlowNotification) throw new InvalidOperationException("微信 ClawBot 已提交文本，截图发送失败。");
            Trace.TraceWarning("微信 ClawBot 文本已发送，截图发送失败。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (c.IsFlowNotification) throw new InvalidOperationException("微信 ClawBot 已提交文本，截图发送超时。");
            Trace.TraceWarning("微信 ClawBot 文本已发送，截图发送超时。");
        }
    }

    private static async Task<string> UploadToCdnAsync(ChannelContext c, string url, byte[] ciphertext,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 ||
            !uri.IdnHost.EndsWith(".qq.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("微信 ClawBot 返回了无效的截图上传地址。");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(ciphertext) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await c.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"微信 ClawBot 上传截图失败（HTTP {(int)response.StatusCode}）。");
        if (!response.Headers.TryGetValues("x-encrypted-param", out var values) || values.FirstOrDefault() is not { Length: > 0 } parameter)
            throw new InvalidOperationException("微信 ClawBot 响应缺少截图引用。");
        return parameter;
    }
}
