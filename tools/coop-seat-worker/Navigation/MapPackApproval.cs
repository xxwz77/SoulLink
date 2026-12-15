using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.CoopSeat;

// Maps are data-only extensions of the reviewed executor. The existing SoulLink
// release review key authorizes a distinct author key for a specific map index.
internal sealed class MapPackApproval
{
    internal const string FileName = "map-release.json";
    internal const string Format = "soullink-map-release-v1";
    internal const string Author = "SoulLink";
    private const string ReviewKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2vchljk8KK+HWVDug18m/WK6ZiNDWFjzbNqG7+sAF26FhjfJFK3rFbos54RPffyJp8xO5zUvtrXAFvb0yOgevQ==";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal sealed record Entry(string Format, string Author, string IndexSha256, string AuthorPublicKey,
        string AuthorSignature, string ReviewSignature);

    private readonly byte[] reviewer;

    private MapPackApproval(string digest, string authorFingerprint, byte[] payload, ReadOnlySpan<byte> trustedReviewer)
        => (IndexDigest, AuthorFingerprint, Payload, reviewer) = (digest, authorFingerprint, payload, trustedReviewer.ToArray());

    internal string IndexDigest { get; }
    internal string AuthorFingerprint { get; }
    internal ReadOnlyMemory<byte> Payload { get; }

    internal static MapPackApproval Read(string folder) => Read(folder, Convert.FromBase64String(ReviewKey));

    internal MapPackApproval ReadPrevious(string folder) => Read(folder, reviewer);

    internal static MapPackApproval Read(string folder, ReadOnlySpan<byte> trustedReviewer)
    {
        string path = Path.Combine(folder, FileName);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is <= 0 or > 2048) throw new InvalidDataException("地图审批记录大小无效。");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("地图审批记录已变更。");
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(bytes, Json);
            if (entry is not { Format: Format, Author: Author, AuthorPublicKey.Length: <= 160,
                AuthorSignature.Length: 88, ReviewSignature.Length: 88 }) throw InvalidApproval();
            _ = MapPack.FileName(entry.IndexSha256);
            var authorKey = Convert.FromBase64String(entry.AuthorPublicKey);
            if (authorKey.AsSpan().SequenceEqual(trustedReviewer) ||
                !Verify(trustedReviewer, ReviewMessage(entry.IndexSha256, MapPack.Digest(authorKey)), entry.ReviewSignature) ||
                !Verify(authorKey, AuthorMessage(entry.IndexSha256), entry.AuthorSignature)) throw InvalidApproval();
            return new MapPackApproval(entry.IndexSha256, MapPack.Digest(authorKey), bytes, trustedReviewer);
        }
        catch (Exception error) when (error is JsonException or CryptographicException or FormatException)
        {
            throw new InvalidDataException("地图作者签名或审核记录无效。", error);
        }
    }

    internal static byte[] AuthorMessage(string digest)
    {
        _ = MapPack.FileName(digest);
        return Encoding.ASCII.GetBytes(string.Join('\n', "SoulLink-Map-Pack-Author/1", Author, MapPack.Format, digest));
    }

    internal static byte[] ReviewMessage(string digest, string authorFingerprint)
    {
        _ = MapPack.FileName(digest);
        _ = MapPack.FileName(authorFingerprint);
        return Encoding.ASCII.GetBytes(string.Join('\n', "SoulLink-Map-Pack-Review/1", Author, MapPack.Format, digest, authorFingerprint));
    }

    private static bool Verify(ReadOnlySpan<byte> publicKey, byte[] message, string encoded)
    {
        var signature = Convert.FromBase64String(encoded);
        if (signature.Length != 64 || Convert.ToBase64String(signature) != encoded) return false;
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out int consumed);
        return consumed == publicKey.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value &&
            publicKey.SequenceEqual(key.ExportSubjectPublicKeyInfo()) && key.VerifyData(message, signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static InvalidDataException InvalidApproval() => new("地图作者签名或审核记录无效。");
}
