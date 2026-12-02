using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using SoulLink.Services;

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var server = builder.Build();
byte[] first = MakeArchiveHeader(0x01);
byte[] second = MakeArchiveHeader(0x02);
string digest = Convert.ToHexString(SHA256.HashData(second));
int requests = 0;
server.Use(async (context, next) =>
{
    Interlocked.Increment(ref requests);
    await next(context);
});
server.MapGet("/files/BetterGI_v1.2.3.7z", () => Results.Bytes(first, entityTag: new EntityTagHeaderValue("\"one\"")));
server.MapGet("/files/BetterGI_v2.3.4.7z", () => Results.Bytes(second, enableRangeProcessing: true));
server.MapGet("/custom/release.json", () => Manifest(digest));
server.MapGet("/mirror/bgi-update/latest.json", () => Manifest(digest));
server.MapGet("/custom/invalid-hash.json", () => Manifest(new string('0', 64)));
server.MapGet("/wrong.7z", () => Results.Text(new string('x', 128)));
server.MapGet("/redirect.7z", () => Results.Redirect("http://localhost:1/test.7z"));
await server.StartAsync();
var origin = new Uri(server.Urls.Single());
var root = Directory.CreateTempSubdirectory("SoulLink-BgiManualSource-");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

try
{
    Require(BgiOnlineSources.TryNormalizeManualSource("  https://mirror.example.test/releases  ", true, out var offline)
        && offline == "https://mirror.example.test/releases", "Accept a syntactically valid address without contacting it.");
    Require(BgiOnlineSources.TryNormalizeManualSource("", true, out var empty) && empty.Length == 0, "Permit clearing the address.");
    Require(!BgiOnlineSources.TryNormalizeManualSource("file:///tmp/package.7z", false, out _)
        && !BgiOnlineSources.TryNormalizeManualSource("https://user:secret@mirror.example.test/", false, out _)
        && !BgiOnlineSources.TryNormalizeManualSource("https://mirror.example.test/release.json#ignore", false, out _),
        "Reject non-HTTP addresses, embedded credentials and fragments.");
    int beforePublicCheck = requests;
    await RejectAsync<InvalidOperationException>(() => Load("/files/BetterGI_v1.2.3.7z", requirePublic: true));
    Require(requests == beforePublicCheck, "Mobile does not connect to a desktop-only loopback URL.");
    Require(!BgiOnlineSources.TryNormalizeManualSource("https://127.0.0.1/a.7z", true, out _)
        && !BgiOnlineSources.TryNormalizeManualSource("https://[::ffff:127.0.0.1]/a.7z", true, out _)
        && !BgiOnlineSources.TryNormalizeManualSource("https://test.local/a.7z", true, out _), "Mobile disallows private and local URLs.");

    var direct = await Load("/files/BetterGI_v1.2.3.7z?attachment=1");
    Require(direct is { Version: "1.2.3", Size: 128, Tag.Tag: "\"one\"" }, "Read installer identity and size without HTTP range support.");
    await VerifyDownload(direct, first, "direct");
    var ranged = await Load("/files/BetterGI_v2.3.4.7z");
    Require(ranged is { Version: "2.3.4", Size: 128 }, "Read installer size from a partial HTTP response.");
    await VerifyDownload(ranged, second, "range");
    foreach (string address in new[] { "/custom/release.json", "/mirror/" })
    {
        var release = await Load(address);
        Require(release is { Version: "2.3.4", Size: 128 } && release.Sha256 == digest
            && release.Url.AbsolutePath == "/files/BetterGI_v2.3.4.7z", "Resolve explicit and coordinator manifests to the selected asset.");
        await VerifyDownload(release, second, address.StartsWith("/custom", StringComparison.Ordinal) ? "manifest" : "coordinator");
    }

    var invalidHash = await Load("/custom/invalid-hash.json");
    await RejectAsync<InvalidDataException>(() => VerifyDownload(invalidHash, second, "invalid-hash"));
    await RejectAsync<InvalidDataException>(() => Load("/wrong.7z"));
    await RejectAsync<InvalidDataException>(() => Load("/redirect.7z"));
    Console.WriteLine("BGI manual source checks passed.");
}
finally { root.Delete(recursive: true); }

async Task<BgiOnlineSources.Package> Load(string address, bool requirePublic = false) =>
    (await BgiOnlineSources.GetCatalogAsync(BgiOnlineSources.Source.Manual, new Uri(origin, address).AbsoluteUri,
        deadline.Token, requirePublicManualSource: requirePublic)).Single();

async Task VerifyDownload(BgiOnlineSources.Package package, byte[] expected, string test)
{
    string directory = root.CreateSubdirectory(test).FullName;
    string path = await BgiOnlineSources.DownloadAsync(package, directory, null, deadline.Token);
    Require(Path.GetFileName(path) == package.Name && (await File.ReadAllBytesAsync(path)).SequenceEqual(expected),
        "Download the selected archive and preserve its contents.");
}

IResult Manifest(string sha256) => Results.Json(new
{
    fileName = "BetterGI_v2.3.4.7z",
    url = "/files/BetterGI_v2.3.4.7z",
    sizeBytes = second.Length,
    sha256,
});

static byte[] MakeArchiveHeader(byte tag)
{
    byte[] bytes = new byte[128];
    new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }.CopyTo(bytes, 0);
    bytes[^1] = tag;
    return bytes;
}

static async Task RejectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected update source rejection.");
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}
