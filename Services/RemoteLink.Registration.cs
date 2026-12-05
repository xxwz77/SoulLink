using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal sealed record RegistrationReceipt(string Challenge, string Thumbprint);
    internal sealed record AccountEmailReply(bool Ok, string? Email, bool Available, string? Error);
    private sealed record ChallengeReply(bool Ok, string? Challenge, string? Error);

    internal static async Task<RegistrationReceipt> SendRegistrationCodeAsync(Uri endpoint, string username, string email)
    {
        string label = DeviceCertificateLabel(endpoint);
        using var cached = await Task.Run(() => FindRegistrationCertificate(null, label)).ConfigureAwait(false);
        if (cached is not null)
        {
            var (reply, status) = await RequestChallengeAsync(cached).ConfigureAwait(false);
            if (status != HttpStatusCode.Forbidden) return await SendCodeAsync(reply, cached).ConfigureAwait(false);
        }
        using var issued = await EnrollDeviceAsync(endpoint, label).ConfigureAwait(false);
        var (challenge, _) = await RequestChallengeAsync(issued).ConfigureAwait(false);
        return await SendCodeAsync(challenge, issued).ConfigureAwait(false);

        Task<(ChallengeReply Reply, HttpStatusCode Status)> RequestChallengeAsync(X509Certificate2 identity) =>
            RequestWithStatusAsync<ChallengeReply>(endpoint, "register/challenge", HttpMethod.Post, null,
                new { email, certificate = Convert.ToBase64String(identity.RawData) }, default);

        async Task<RegistrationReceipt> SendCodeAsync(ChallengeReply challenge, X509Certificate2 identity)
        {
            if (!challenge.Ok || string.IsNullOrEmpty(challenge.Challenge))
                throw new InvalidOperationException(challenge.Error ?? "无法验证注册设备。");
            var receipt = new RegistrationReceipt(challenge.Challenge, identity.Thumbprint);
            string signature = await SignRegistrationAsync(receipt, "email").ConfigureAwait(false);
            var reply = await RequestAsync<AccountReply>(endpoint, "register/code", HttpMethod.Post, null,
                new { challenge = receipt.Challenge, signature, username }, default).ConfigureAwait(false);
            if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "验证码发送失败。");
            return receipt;
        }
    }

    internal static async Task<AccountReply> RegisterAsync(Uri endpoint, string username, string password, string code,
        RegistrationReceipt receipt)
    {
        string signature = await SignRegistrationAsync(receipt, "complete").ConfigureAwait(false);
        return await RequestAsync<AccountReply>(endpoint, "register", HttpMethod.Post, null,
            new { username, password, code, challenge = receipt.Challenge, signature }, default).ConfigureAwait(false);
    }

    internal static Task<AccountEmailReply> GetAccountEmailAsync()
    {
        var (_, endpoint, token) = SignedIn();
        return RequestAsync<AccountEmailReply>(endpoint, "account/email", HttpMethod.Get, token, null, default);
    }

    internal static async Task<string> SendEmailBindingCodeAsync(string email, string password)
    {
        var (_, endpoint, token) = SignedIn();
        var response = await RequestAsync<ChallengeReply>(endpoint, "account/email/code", HttpMethod.Post,
            token, new { email, password }, default).ConfigureAwait(false);
        if (!response.Ok || string.IsNullOrWhiteSpace(response.Challenge))
            throw new InvalidOperationException(response.Error ?? "验证码发送失败。");
        return response.Challenge;
    }

    internal static Task<AccountEmailReply> BindAccountEmailAsync(string challenge, string code)
    {
        var (_, endpoint, token) = SignedIn();
        return RequestAsync<AccountEmailReply>(endpoint, "account/email", HttpMethod.Post,
            token, new { challenge, code }, default);
    }

    private static Task<string> SignRegistrationAsync(RegistrationReceipt receipt, string action) => Task.Run(() =>
    {
        using var certificate = FindRegistrationCertificate(receipt.Thumbprint, null)
            ?? throw new InvalidOperationException("设备的注册凭据已失效，请重新获取验证码。");
        using var key = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("设备凭据缺少私钥。");
        var message = Encoding.UTF8.GetBytes("SoulLink/register/" + action + "/" + receipt.Challenge);
        return Convert.ToBase64String(key.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    });

    private static X509Certificate2? FindRegistrationCertificate(string? thumbprint, string? label)
    {
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var certificates = store.Certificates;
            try
            {
                foreach (var certificate in certificates.OrderByDescending(certificate => certificate.FriendlyName == label)
                             .ThenByDescending(certificate => certificate.NotAfter))
                {
                    if (thumbprint != null && certificate.Thumbprint != thumbprint || !certificate.HasPrivateKey)
                        continue;
                    if (label != null && certificate.FriendlyName.StartsWith(DeviceCertificatePrefix, StringComparison.Ordinal)
                        && certificate.FriendlyName != label)
                        continue;
                    var id = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
                    if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) ||
                        !certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                            .Any(extension => extension.EnhancedKeyUsages.Cast<Oid>()
                                .Any(oid => oid.Value == "1.3.6.1.5.5.7.3.2")))
                        continue;
                    try
                    {
                        using var key = certificate.GetRSAPrivateKey();
                        if (key is RSACng cng && cng.Key.Provider == CngProvider.MicrosoftPlatformCryptoProvider)
                            return new X509Certificate2(certificate);
                    }
                    catch (CryptographicException) { /* This account cannot use the private key. */ }
                }
            }
            finally
            {
                foreach (var certificate in certificates) certificate.Dispose();
            }
        }
        return null;
    }
}
