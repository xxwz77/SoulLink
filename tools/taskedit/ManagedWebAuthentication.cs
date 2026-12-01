using System;
using System.IO;
using System.Text.Json;

namespace SoulLink;

internal sealed record ManagedWebAuthentication(string Password, string Token)
{
    internal const string EnvironmentName = "SOULLINK_TASKEDIT_AUTH_V1";
    internal const string ReadySignal = "SOULLINK_TASKEDIT_READY_V1";

    internal string Encode() => JsonSerializer.Serialize(this);

    internal static ManagedWebAuthentication Decode(string value)
    {
        var authentication = JsonSerializer.Deserialize<ManagedWebAuthentication>(value);
        if (authentication?.Password == null || string.IsNullOrWhiteSpace(authentication.Token))
            throw new InvalidDataException("网页鉴权配置无效");
        return authentication;
    }
}
