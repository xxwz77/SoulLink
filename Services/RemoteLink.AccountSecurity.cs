using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal enum CredentialChange { Username, Password }

    internal sealed record AccountSecurityReply(bool Ok, string? Error);

    internal static Task<string> SendCredentialChangeCodeAsync(CredentialChange change, string password)
    {
        var (_, endpoint, token) = SignedIn();
        return SendAccountSecurityCodeAsync(endpoint, "account/credentials/code", token,
            new { action = CredentialAction(change), password });
    }

    internal static async Task<AccountSecurityReply> ChangeCredentialAsync(CredentialChange change, string challenge,
        string code, string value)
    {
        var (_, endpoint, token) = SignedIn();
        var result = await RequestAsync<AccountSecurityReply>(endpoint, "account/credentials", HttpMethod.Post, token,
            new { challenge, code, action = CredentialAction(change), value }, default).ConfigureAwait(false);
        if (!result.Ok) return result;

        lock (Sync)
        {
            if (_activeAccount is not { } account || account.Endpoint != endpoint || account.Token != token)
                return result;
            if (change == CredentialChange.Password)
                ClearAccountLocked();
            else
                Commit(_profile with { Username = value.Trim(), BindingName = account.BindingName });
        }
        Changed?.Invoke();
        return result;
    }

    internal static Task<string> SendPasswordResetCodeAsync(Uri endpoint, string email) =>
        SendAccountSecurityCodeAsync(endpoint, "account/password-reset/code", null, new { email });

    internal static Task<AccountSecurityReply> ResetPasswordAsync(Uri endpoint, string challenge, string code,
        string password) =>
        RequestAsync<AccountSecurityReply>(endpoint, "account/password-reset", HttpMethod.Post, null,
            new { challenge, code, password }, default);

    private static async Task<string> SendAccountSecurityCodeAsync(Uri endpoint, string path, string? token, object body)
    {
        var result = await RequestAsync<ChallengeReply>(endpoint, path, HttpMethod.Post, token, body, default)
            .ConfigureAwait(false);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.Challenge))
            throw new InvalidOperationException(result.Error ?? "验证码发送失败。");
        return result.Challenge;
    }

    private static string CredentialAction(CredentialChange change) =>
        change == CredentialChange.Username ? "username" : "password";
}
