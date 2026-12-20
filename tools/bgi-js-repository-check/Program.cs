using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using SoulLink.Plugins.BgiJsRepository;

// Exercise the compiled plugin with a disposable BetterGI tree, without a login or a running game.
var plugin = typeof(BgiJsRepositoryPlugin).Assembly;
Type Service(string name) => plugin.GetType("SoulLink.Services." + name, true)!;
const BindingFlags Methods = BindingFlags.Static | BindingFlags.NonPublic;
var install = Service("BgiJsInstall").GetMethod("Install", Methods)!;
var upload = Service("BgiJsUpload").GetMethod("Open", Methods)!;
const string display = "AAA狗粮联机团购", folder = "ArtifactsGroupPurchasing";
var root = Directory.CreateTempSubdirectory("SoulLink-JsCheck-");
string Bgi(string id) => root.CreateSubdirectory(id).FullName;
string PathFor(string id, string leaf) => Path.Combine(Bgi(id), "User", "JsScript", leaf);
static void Check(bool valid)
{
    if (!valid) throw new InvalidDataException("BGI JS repository check failed.");
}
static void Reject(Action action)
{
    try { action(); }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { return; }
    throw new InvalidDataException("Unsafe installation accepted.");
}
static string Manifest(string version) => JsonSerializer.Serialize(new { name = display, version, main = "main.js" });
static byte[] Package(string prefix, string version)
{
    using var output = new MemoryStream();
    using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
    {
        using (var writer = new StreamWriter(zip.CreateEntry(prefix + "manifest.json").Open())) writer.Write(Manifest(version));
        using (var writer = new StreamWriter(zip.CreateEntry(prefix + "main.js").Open())) writer.Write(version);
    }
    return output.ToArray();
}
byte[] Upload(string path)
{
    using var stream = (Stream)upload.Invoke(null, [path, CancellationToken.None])!;
    using var output = new MemoryStream();
    stream.CopyTo(output);
    return output.ToArray();
}
string Apply(string id, byte[] bytes, string version = "2.8.4", string? pinned = null,
    bool automatic = false, string? blocked = null, string owner = "owner")
{
    var script = JsonSerializer.Deserialize(JsonSerializer.Serialize(new
    {
        Id = "script", Name = display, Author = "test", Description = "", Versions = new[] { new
            { Version = version, Size = bytes.Length, Sha256 = "", PublishedAt = DateTimeOffset.UnixEpoch } }
    }), Service("BgiJsScript"))!;
    var release = ((Array)script.GetType().GetProperty("Versions")!.GetValue(script)!).GetValue(0);
    var receipt = install.Invoke(null, [Bgi(id), owner, script, release, bytes, blocked, automatic,
        CancellationToken.None, pinned])!;
    // Save and reload the same subscription shape that the auto-updater uses on its next run.
    var repository = Service("BgiJsRepository");
    var apply = repository.GetMethod("ApplyReceipt", Methods)!;
    var stateType = apply.GetParameters()[0].ParameterType;
    var state = Activator.CreateInstance(stateType)!;
    var target = repository.GetNestedType("Target", BindingFlags.NonPublic)!;
    var selection = Array.CreateInstance(target, 1);
    selection.SetValue(Activator.CreateInstance(target, "account", "guest", Bgi(id)), 0);
    apply.Invoke(null, [state, "script", Bgi(id), receipt, selection]);
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    string file = Path.Combine(root.FullName, "subscriptions.json");
    File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(state, stateType, options));
    var loaded = JsonSerializer.Deserialize(File.ReadAllBytes(file), stateType, options)!;
    var resolve = repository.GetMethod("InstalledFolder", Methods)!;
    Check(resolve.Invoke(null, [loaded, "another", Bgi(id)]) == null);
    Check(resolve.Invoke(null, [loaded, "script", Bgi(id) + "-other"]) == null);
    return (string)resolve.Invoke(null, [loaded, "script", Bgi(id)])!;
}

try
{
    var flat = Package("", "2.8.4");
    var source = root.CreateSubdirectory("OriginalJS");
    File.WriteAllText(Path.Combine(source.FullName, "manifest.json"), Manifest("2.8.4"));
    File.WriteAllText(Path.Combine(source.FullName, "main.js"), "2.8.4");
    var original = Apply("folder", Upload(source.FullName));
    Check(original == source.Name && !Directory.Exists(PathFor("folder", display)));
    var target = PathFor("folder", original);
    Check(File.ReadAllText(Path.Combine(target, "manifest.json")) == Manifest("2.8.4"));
    File.WriteAllText(Path.Combine(target, "local.txt"), "keep");
    var next = Package("AnotherName/", "2.8.5");
    Check(Apply("folder", next, "2.8.5", original, true) == original);
    Check(File.ReadAllText(Path.Combine(target, "main.js")) == "2.8.5");
    Check(Apply("folder", flat, pinned: original, blocked: "2.8.5") == original);
    Apply("folder", next, "2.8.5", original, true);
    Check(File.ReadAllText(Path.Combine(target, "main.js")) == "2.8.4" &&
        File.ReadAllText(Path.Combine(target, "local.txt")) == "keep" &&
        Directory.GetDirectories(Path.GetDirectoryName(target)!).Length == 1);
    Console.WriteLine("PASS folder upload, Chinese manifest, update, rollback, pin and local files");

    var zip = Path.Combine(root.FullName, "Unwrapped.zip");
    File.WriteAllBytes(zip, flat);
    Check(Apply("flat-zip", Upload(zip)) == "Unwrapped");
    File.WriteAllBytes(zip, Package("InnerScript/", "2.8.4"));
    Check(Apply("zip", Upload(zip)) == "InnerScript");
    var tool = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "7za.exe"))
        { WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true };
    tool.ArgumentList.Add("a");
    tool.ArgumentList.Add("wrapped.7z");
    tool.ArgumentList.Add(source.Name);
    using var process = Process.Start(tool)!;
    process.WaitForExit();
    Check(process.ExitCode == 0 && Apply("7z", Upload(Path.Combine(root.FullName, "wrapped.7z"))) == source.Name);
    Console.WriteLine("PASS ZIP and 7z preserve original folder");

    // Version 1.0.1 left a backup in the display name's work directory when interrupted.
    string InterruptLegacy(string id)
    {
        Check(Apply(id, flat, pinned: display) == display);
        string installed = PathFor(id, display);
        string receipt = Path.Combine(installed, ".soullink-js-release.json");
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(receipt))!.AsObject();
        record.Remove("folder");
        File.WriteAllText(receipt, record.ToJsonString());
        File.WriteAllText(Path.Combine(installed, "local.txt"), "saved");
        string workspace = Directory.GetDirectories(Path.Combine(Bgi(id), "User", ".soullink-bgi-js")).Single();
        string backup = Path.Combine(workspace, "previous");
        Directory.Move(installed, backup);
        return backup;
    }
    string previous = InterruptLegacy("interrupted");
    Check(Apply("interrupted", next, "2.8.5", automatic: true) == "AnotherName");
    Check(!Directory.Exists(previous) && File.ReadAllText(Path.Combine(PathFor("interrupted", "AnotherName"), "local.txt")) == "saved");
    string conflict = InterruptLegacy("interrupted-conflict");
    string occupied = Directory.CreateDirectory(PathFor("interrupted-conflict", folder)).FullName;
    File.WriteAllText(Path.Combine(occupied, "main.js"), "manual");
    Reject(() => Apply("interrupted-conflict", flat, owner: "other"));
    Check(File.Exists(Path.Combine(conflict, "local.txt")));
    Reject(() => Apply("interrupted-conflict", flat));
    Check(File.ReadAllText(Path.Combine(occupied, "main.js")) == "manual" &&
        File.ReadAllText(Path.Combine(PathFor("interrupted-conflict", display), "local.txt")) == "saved");
    Console.WriteLine("PASS interrupted legacy update, ownership and recovery conflict");

    // A valid ZIP path component can exceed the manifest name limit of 80.
    string longName = new string('A', 100);
    File.WriteAllBytes(zip, Package(longName + "/", "2.8.4"));
    Check(Apply("long-zip", Upload(zip)) == longName);
    Check(Apply("long-zip", next, "2.8.5", longName, true) == longName);
    Check(File.ReadAllText(Path.Combine(PathFor("long-zip", longName), "main.js")) == "2.8.5");
    Reject(() => Apply("invalid", flat, pinned: longName + "B"));
    Reject(() => Apply("invalid", flat, pinned: "NUL." + new string('A', 90)));
    Reject(() => Apply("invalid", flat, pinned: "../" + new string('A', 90)));
    Console.WriteLine("PASS long folder upload, install, update and invalid folder rejection");


    Check(Apply("legacy", flat) == folder);
    string old = PathFor("legacy", display), canonical = PathFor("legacy", folder);
    Directory.Move(canonical, old);
    File.WriteAllText(Path.Combine(old, "local.txt"), "keep");
    Reject(() => Apply("legacy", flat, owner: "other"));
    Check(Directory.Exists(old) && !Directory.Exists(canonical));
    Check(Apply("legacy", flat) == folder && !Directory.Exists(old));
    Check(File.ReadAllText(Path.Combine(canonical, "local.txt")) == "keep");
    Directory.Move(canonical, old);
    Directory.CreateDirectory(canonical);
    File.WriteAllText(Path.Combine(canonical, "main.js"), "manual");
    Reject(() => Apply("legacy", flat));
    Check(File.ReadAllText(Path.Combine(canonical, "main.js")) == "manual" && Directory.Exists(old));
    // An old receipt has no folder field. An upgrade must keep local edits and not re-create the alias.
    Check(Apply("upgrade", flat) == folder);
    string chinese = PathFor("upgrade", display);
    Directory.Move(PathFor("upgrade", folder), chinese);
    var receiptFile = Path.Combine(chinese, ".soullink-js-release.json");
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(receiptFile))!.AsObject();
    legacy.Remove("folder");
    File.WriteAllText(receiptFile, legacy.ToJsonString());
    File.WriteAllText(Path.Combine(chinese, "local.txt"), "keep");
    Check(Apply("upgrade", Package(folder + "/", "2.8.5"), "2.8.5", automatic: true) == folder);
    Check(!Directory.Exists(chinese) && File.ReadAllText(Path.Combine(PathFor("upgrade", folder), "local.txt")) == "keep");
    Reject(() => Apply("invalid", Package("../", "2.8.4")));
    Reject(() => Apply("invalid", Package("NUL/", "2.8.4")));
    Reject(() => Apply("invalid", Package("Fake/", "2.8.5")));
    Console.WriteLine("PASS legacy repair, owner mismatch, duplicate copies, unsafe paths and version mismatch");
}
finally
{
    root.Delete(true);
}
