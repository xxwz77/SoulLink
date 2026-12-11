using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;

if (args is [var realData])
{
    var a2 = CoopMojanRoleImport.ReadForUser(realData, "A2", CancellationToken.None);
    var a3 = CoopMojanRoleImport.ReadForUser(realData, "A3", CancellationToken.None);
    Console.WriteLine($"A2: {a2.Length} linked role(s), {a2.Count(role => role.NameImage != null)} validated image(s)");
    Console.WriteLine($"A3: {a3.Length} linked role(s), {a3.Count(role => role.NameImage != null)} validated image(s)");
    App.Config = new() { Accounts = [new("test-a2", "A2", true)] };
    using var profiles = JsonDocument.Parse(File.ReadAllText(Path.Combine(realData, "mojan-sessions-v2.json")));
    string install = profiles.RootElement.GetProperty("sessions").GetProperty("A2").GetProperty("profile")
        .GetProperty("sourceDirectory").GetString()!;
    var selected = await CoopMojanRoleImport.ReadSelectedFolderAsync("test-a2", install, CancellationToken.None);
    Require(selected.Length > 0 && selected.Any(role => role.NameImage != null &&
        a2.Any(managed => managed.Uid == role.Uid && managed.Name == role.Name)), "real A2 legacy installation role and PNG");
    Console.WriteLine($"A2 selected original installation: {selected.Length} linked role(s), {selected.Count(role => role.NameImage != null)} validated image(s)");
    return;
}

var root = Directory.CreateTempSubdirectory("sl-mojan-read-");
try
{
    AppIdentity.DataDir = root.FullName;
    App.Config = new()
    {
        Accounts = [new("one", "Alpha", true), new("two", "Bravo", true), new("remote", "Remote", false)]
    };
    string v2 = Path.Combine(root.FullName, "mojan-sessions-v2.json");
    string v1 = Path.Combine(root.FullName, "mojan-sessions.json");
    string old = Directory.CreateDirectory(Path.Combine(root.FullName, "old")).FullName;
    string common = Directory.CreateDirectory(Path.Combine(root.FullName, "mojan", "namePng")).FullName;
    string legacyImages = Directory.CreateDirectory(Path.Combine(old, "namePng")).FullName;
    MakePng(Path.Combine(common, "Nickname.png"));
    MakePng(Path.Combine(legacyImages, "Alternate.png"));
    File.WriteAllText(Path.Combine(common, "Invalid.png"), "not a png");
    string encoded = System.Text.Json.JsonSerializer.Serialize(old);
    File.WriteAllText(v2, $$$$"""
        {"login":{"passwordCipher":"fixture-redacted"},"sessions":{
          "Alpha":{"profile":{"user":"Alpha","gameName":"Nickname","uid":"112345678","noHost":false,"sourceDirectory":{{{{encoded}}}},
            "schedules":[
              {"trigger":"trigger-ride","triggerConfig":{"username":"Alternate","uid":"212345678","notHost":"true"}},
              {"trigger":"trigger-ride","triggerConfig":{"username":"Nickname","uid":"112345678"}},
              {"action":"auto-online","actionConfig":{"username":"Invalid","uid":"312345678","notHost":"false"}},
              {"action":"auto-online","actionConfig":{"username":"../escape","uid":"412345678"}},
              {"action":"execute-file","actionConfig":{"username":"Ignore","uid":"512345678"}}]}},
          "Bravo":{"profile":{"user":"Alpha","gameName":"DoNotBorrow","uid":"612345678"}},
          "Remote":{"profile":{"user":"Remote","gameName":"RemoteRole","uid":"712345678"}}
        }}
        """, new UTF8Encoding(true));
    var candidates = await CoopMojanRoleImport.ReadAsync("one", CancellationToken.None);
    Require(candidates.Length == 4, "exact profile and recognized role schedule sources");
    Require(candidates.Single(role => role.Name == "Nickname") is { Main: true, NameImage.Length: > 0 }, "profile image and role type");
    Require(candidates.Single(role => role.Name == "Alternate") is { Main: false, NameImage.Length: > 0 }, "multiple role candidates and original image fallback");
    Require(candidates.Single(role => role.Name == "Invalid").NameImage == null &&
        candidates.Single(role => role.Name == "../escape").NameImage == null, "bad and unsafe image names fail safely");
    Require((await CoopMojanRoleImport.ReadAsync("two", CancellationToken.None)).Length == 0 &&
        (await CoopMojanRoleImport.ReadAsync("remote", CancellationToken.None)).Length == 0, "reject mismatched and non-local accounts");
    var selectedManaged = await CoopMojanRoleImport.ReadSelectedFolderAsync("one", root.FullName, CancellationToken.None);
    Require(selectedManaged.Length == 4 && selectedManaged.Single(role => role.Name == "Alternate").NameImage != null,
        "selected managed-data root recognizes account and images inside the selected root");
    string copiedHost = Directory.CreateDirectory(Path.Combine(root.FullName, "host-copy")).FullName;
    string copiedData = Directory.CreateDirectory(Path.Combine(copiedHost, "data")).FullName;
    File.Copy(v2, Path.Combine(copiedData, Path.GetFileName(v2)));
    var copied = await CoopMojanRoleImport.ReadSelectedFolderAsync("one", copiedHost, CancellationToken.None);
    Require(copied.Length == 4 && copied.All(role => role.NameImage == null),
        "host folder recognizes fixed data child and skips images outside the selected directory");
    Require((await CoopMojanRoleImport.ReadSelectedFolderAsync("two", copiedHost, CancellationToken.None)).Length == 0,
        "selected shared folder remains scoped to the exact source session");

    string legacyConfig = Path.Combine(old, "config.json");
    var legacyFixture = """
        {"autoLogin":{"account":"fixture-only","password":"never imported"},"schedules":[
            {"trigger":{"type":"trigger-ride","config":{"username":"Alternate","uid":"212345678"}},
             "action":{"type":"auto-online","config":{"username":"Alternate","uid":"212345678","notHost":true}}},
            {"trigger":{"type":"trigger-ride","config":{"username":"Second","uid":312345678}},
             "action":{"type":"auto-online","config":{"username":"Third","uid":"412345678","notHost":false}}},
            {"action":{"type":"execute-file","config":{"username":"Unrelated","uid":"512345678"}}},
            {"action":{"type":"auto-online","config":{"username":"Invalid UID","uid":"012345678"}}}]}
        """;
    File.WriteAllText(legacyConfig, legacyFixture, new UTF8Encoding(true));
    File.WriteAllText(Path.Combine(old, "匹配信息.json"), """{"username":"Other player","uid":"612345678"}""");
    var standalone = await CoopMojanRoleImport.ReadSelectedFolderAsync("one", old, CancellationToken.None);
    Require(standalone is [{ Name: "Alternate", Main: false, NameImage.Length: > 0 },
                           { Name: "Second", Main: null, Uid: "312345678" }, { Name: "Third", Main: true }],
        "standalone config imports all recognized role bindings, dedupes UID, ignores credentials and transient matching files");
    Require(File.ReadAllText(legacyConfig) == legacyFixture, "directory import is read-only");
    Require((await CoopMojanRoleImport.ReadSelectedFolderAsync("remote", old, CancellationToken.None)).Length == 0 &&
        (await CoopMojanRoleImport.ReadSelectedFolderAsync("one", "relative-path", CancellationToken.None)).Length == 0,
        "selected folder cannot bind a remote account or a relative path");
    File.WriteAllText(Path.Combine(old, "mojan-sessions-v2.json"), "invalid json");
    Require((await CoopMojanRoleImport.ReadSelectedFolderAsync("one", old, CancellationToken.None)).Length == 0,
        "invalid managed settings cannot fall through to standalone data");
    App.Config.Accounts.Add(new("alias", "MACHINE\\Alpha", true));
    Require((await CoopMojanRoleImport.ReadAsync("one", CancellationToken.None)).Length == 0, "reject duplicated Windows identities");
    App.Config.Accounts.RemoveAt(3);
    File.WriteAllText(v1, """{"Alpha":{"profile":{"user":"Alpha","gameName":"Legacy","uid":"123456789"}}}""");
    File.WriteAllBytes(v2, new byte[2 * 1024 * 1024 + 1]);
    Require((await CoopMojanRoleImport.ReadAsync("one", CancellationToken.None)).Length == 0, "existing over-limit v2 fails closed");
    File.Delete(v2);
    Require((await CoopMojanRoleImport.ReadAsync("one", CancellationToken.None)) is [{ Name: "Legacy" }], "legacy fallback only when v2 is absent");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try
    {
        await CoopMojanRoleImport.ReadAsync("one", canceled.Token);
        throw new InvalidOperationException("canceled import completed");
    }
    catch (OperationCanceledException) { }
    Console.WriteLine("PASS Mojan exact-account role, standalone settings, selected data root, PNG bounds, and cancellation.");
}
finally { root.Delete(recursive: true); }

static void MakePng(string path)
{
    var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var file = File.Create(path);
    encoder.Save(file);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

namespace SoulLink
{
    internal static class App { internal static AppConfig Config { get; set; } = new(); }
}

namespace SoulLink.Models
{
    internal sealed record Account(string Id, string UserName, bool Local);
    internal sealed class AppConfig { internal List<Account> Accounts { get; init; } = []; }
}

namespace SoulLink.Services
{
    internal static class AccountScope
    {
        internal static List<Account> Accounts(AppConfig cfg) => cfg.Accounts;
        internal static bool UsesLocalDelivery(Account account) => account.Local;
    }

    internal static class SessionService
    {
        internal static string BareName(string user) => user.Split('\\')[^1];
    }

    internal static class AppIdentity
    {
        internal static string DataDir { get; set; } = "";
    }
}
