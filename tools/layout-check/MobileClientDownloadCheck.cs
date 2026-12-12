using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SoulLink.Services;

static void Check(bool value) { if (!value) throw new InvalidOperationException("download contract"); }
static byte[] Package(string entry)
{
    using var data = new MemoryStream();
    using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
    using (var file = zip.CreateEntry(entry).Open()) file.WriteByte(1);
    return data.ToArray();
}
var root = Directory.CreateTempSubdirectory("SoulLink-download-check-");
AppIdentity.DataDir = root.FullName;
try
{
    if (args is ["--verify-android", var config])
    {
        using var json = JsonDocument.Parse(File.ReadAllText(config));
        CloudUpdater.OfficialDownloadEndpoint = new Uri(json.RootElement.GetProperty("endpoint").GetString()!);
        string saved = await MobileClientDownload.DownloadAsync(false, default);
        Console.WriteLine($"PASS official {Path.GetFileName(saved)}, {new FileInfo(saved).Length} bytes, SHA-256 and APK");
        return;
    }

    foreach (bool ios in new[] { false, true })
    {
        var origin = new Uri("https://example.invalid/");
        var dir = MobileClientDownload.DirectoryFor(ios);
        string prefix = ios ? "/api/ios-update/" : "/api/android-update/";
        string name = ios ? "SoulLink-10.21-277-unsigned.ipa" : "SoulLink-8.10.0.apk";
        byte[] good = Package(ios ? "Payload/SoulLink.app/Info.plist" : "AndroidManifest.xml");
        string Manifest(byte[] data) => $"{name}\r\nsha256={Convert.ToHexString(SHA256.HashData(data))}\r\n";
        string manifest = Manifest(good);
        var bytes = good;
        int downloads = 0;
        HttpStatusCode code = HttpStatusCode.OK;
        using var client = new HttpClient(new Reply(request =>
        {
            Check(request.Method == HttpMethod.Get && !request.Headers.Any() && request.RequestUri!.Host == origin.Host);
            if (request.RequestUri!.PathAndQuery == prefix + "update.txt")
                return new(code) { Content = new StringContent(manifest) };
            Check(request.RequestUri.PathAndQuery == prefix + name);
            downloads++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        Task<string> Get(CancellationToken token = default) =>
            MobileClientDownload.DownloadAsync(ios, client, origin, dir, token);
        var release = await MobileClientDownload.GetReleaseAsync(ios, client, origin, default);
        Check(release.FileName == name && release.Version == (ios ? "10.21" : "8.10.0")
            && release.Build == (ios ? "277" : null) && downloads == 0 && !Directory.Exists(dir));
        if (ios)
        {
            manifest = Manifest(good).Replace("10.21-277", "10.21.1-278");
            release = await MobileClientDownload.GetReleaseAsync(ios, client, origin, default);
            Check(release.Version == "10.21.1" && release.Build == "278" && downloads == 0 && !Directory.Exists(dir));
        }
        async Task Reject()
        {
            try { await Get(); throw new Exception("accepted invalid response"); }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException) { }
        }
        foreach (var invalid in new[] { "../" + name, "x.exe", "https://example.invalid/f.apk",
            "SoulLink-10.21-0-unsigned.ipa", ios ? "SoulLink-8.10.0.apk" : "SoulLink-10.21-277-unsigned.ipa" })
        {
            manifest = Manifest(good).Replace(name, invalid);
            await Reject();
        }
        manifest = new string('x', 513);
        await Reject();
        manifest = Manifest(good);
        foreach (var status in new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Redirect })
        {
            code = status;
            await Reject();
        }
        code = HttpStatusCode.OK;
        Check(downloads == 0);
        string saved = await Get();
        Check(saved == Path.Combine(dir, name) && await Get() == saved && downloads == 1);
        bytes = Package("Other.app/Info.plist");
        manifest = Manifest(bytes);
        await Reject();
        bytes = [1, 2];
        await Reject();
        try { await Get(new CancellationToken(true)); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { }
        Check(File.ReadAllBytes(saved).SequenceEqual(good) && Directory.GetFiles(dir).Length == 1);
        Console.WriteLine($"PASS {name} stable feed, no login/grant, cache, integrity, platform, cancellation and rollback");
    }
}
finally { root.Delete(true); }

sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(respond(request));
    }
}
namespace SoulLink.Services
{
    static class AppIdentity { public static string DataDir = ""; }
    static class CloudUpdater { public static Uri? OfficialDownloadEndpoint; }
}
