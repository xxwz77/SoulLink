using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SoulLink.Services;

internal static class CoopPresenceResponse
{
    internal const string Header = "X-SoulLink-Coop-Response";
    internal static byte[] PinnedKey() => Convert.FromBase64String(
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEdA30NSk2oAiKG6GJXzeRdLQ7BJZYZzFrckO+VCCXEVliWunyvBient7AXSP38+XCURxMx2FekFTGDWoogs3zGQ==");

    internal static bool Verify(ReadOnlySpan<byte> publicKey, Guid room, string action, int status, byte[] challenge,
        byte[] body, string header)
    {
        Span<byte> signature = stackalloc byte[64];
        if (header.Length != 88 || !Convert.TryFromBase64String(header, signature, out int written) || written != signature.Length)
            return false;
        var material = string.Join('\n', "SoulLink-Coop-Response/1", room.ToString("N"), action,
            status.ToString(CultureInfo.InvariantCulture), Convert.ToHexStringLower(SHA256.HashData(challenge)),
            Convert.ToHexStringLower(SHA256.HashData(body)));
        try
        {
            using var verify = ECDsa.Create();
            verify.ImportSubjectPublicKeyInfo(publicKey, out int consumed);
            return consumed == publicKey.Length && verify.VerifyData(Encoding.ASCII.GetBytes(material), signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }
}
