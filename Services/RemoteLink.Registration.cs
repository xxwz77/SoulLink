using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal sealed record RegistrationReceipt(string Challenge);
    internal sealed record AccountEmailReply(bool Ok, string? Email, bool Available, string? Error);
    private sealed record ChallengeReply(bool Ok, string? Challenge, string? Error);

    internal static async Task<RegistrationReceipt> SendRegistrationCodeAsync(Uri endpoint, string username, string email)
    {
        var reply = await RequestAsync<ChallengeReply>(endpoint, "register/code", HttpMethod.Post, null,
            new { username, email }, default).ConfigureAwait(false);
        if (!reply.Ok || string.IsNullOrWhiteSpace(reply.Challenge))
            throw new InvalidOperationException(reply.Error ?? "验证码发送失败。");
        return new(reply.Challenge);
    }

    internal static Task<AccountReply> RegisterAsync(Uri endpoint, string username, string password, string code,
        RegistrationReceipt receipt)
        => RequestAsync<AccountReply>(endpoint, "register", HttpMethod.Post, null,
            new { username, password, code, challenge = receipt.Challenge }, default);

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

}
