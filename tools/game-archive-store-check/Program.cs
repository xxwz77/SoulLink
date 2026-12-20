using System.Text.Json;
using Microsoft.Data.Sqlite;
using SoulLink.Plugins.GameArchive;
using static SoulLink.Services.BgiDataCenter;
using static SoulLink.Services.GameArchiveEngine;

// Dedicated, newly created fixture only. Never attach to a host or an existing game archive.
var dir = Directory.CreateTempSubdirectory("game-archive-store-check-");
const string first = "100000001", second = "1000000002";
var owner = new Owner("profile-A", "session-A", "sample-user");
var store = Open(owner);
int checks = 0;

ArchiveStore Open(Owner scope, Action? check = null) => new(dir.FullName, scope, check ?? (() => { }));
void Assert(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("Failed: " + description);
    checks++;
}
void Reject<T>(Action action, string description) where T : Exception
{
    try { action(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + description);
}
static ArchiveFile ImportMaterials(ArchiveFile file, object materials)
{
    var copy = file.Copy();
    var uid = copy.Data.Uid;
    var json = JsonSerializer.Serialize(new { format = "GOOD", version = 3, uid, materials });
    copy.Data = Import(json, uid, copy.Data).Data;
    return copy;
}
static ArchiveFile Save(ArchiveStore db, string uid, object materials)
{
    var file = ImportMaterials(db.Load(uid), materials);
    db.Save(file, true);
    return file;
}
static InventoryFeed Read(ArchiveStore db) => JsonSerializer.Deserialize<InventoryFeed>(db.Snapshot())!;
static InventoryItem Item(InventoryScan scan, string name) =>
    scan.Categories.SelectMany(c => c.Items).Single(i => i.Name == name);
ArchiveStore RevokeAfterWrite()
{
    int calls = 0;
    return Open(owner, () => { if (++calls >= 2) throw new UnauthorizedAccessException("revoked"); });
}

try
{
    var path = Path.Combine(dir.FullName, "game-archive.sqlite");
    Assert(store.List() is { Roles.Length: 0, Published: "" } && store.Snapshot().Length == 0, "missing database");
    var missing = store.Load(first);
    Assert(missing.Data.Uid == first && missing.Revision == "" && !File.Exists(path), "read-only absent role");
    Reject<InvalidDataException>(() => store.Load("1234"), "invalid uid");
    missing.Goals.Add(new Goal("Salt", 7));
    store.Save(missing, false);
    Assert(store.Load(first).Goals.Single().Target == 7, "goal-only archive persists");
    Reject<InvalidDataException>(() => store.Publish(first, ""), "no materials imported");
    Assert(store.Snapshot().Length == 0, "no synthetic scan on metadata save");

    store.Save(missing, true);
    Reject<InvalidDataException>(() => store.Publish(first, ""), "missing materials cannot publish an empty snapshot");
    Assert(store.Load(first).Revision == missing.Revision, "missing materials still persists metadata");
    var one = Save(store, first, new Dictionary<string, int> {
        ["Mora"] = 100, ["Salt"] = 3, ["Apple"] = 0, ["「乐园」的哲学"] = 1, ["FixtureOnly"] = 7 });
    var other = Save(store, second, new { Mora = 900 });
    Assert(store.List().Roles.ToHashSet().SetEquals([first, second]), "two independent UIDs");
    Assert(store.List().Published == "" && store.Snapshot().Length == 0, "default private");
    store.Publish(first, "");
    Reject<InvalidOperationException>(() => store.Publish(second, ""), "stale preferred uid");
    Reject<InvalidDataException>(() => store.Publish("100000004", first), "unavailable role");
    Assert(store.List().Published == first, "failed switch preserves preferred uid");
    var revoked = Open(owner, () => throw new UnauthorizedAccessException("revoked"));
    Reject<UnauthorizedAccessException>(() => revoked.List(), "revoked role list");
    Reject<UnauthorizedAccessException>(() => revoked.Load(first), "revoked role load");
    Reject<UnauthorizedAccessException>(() => revoked.Snapshot(), "revoked snapshot");
    var feed = Read(store);
    Assert(feed is { Version: 1, IsDefault: true, Scans.Length: 1 } &&
        feed.AccountId == owner.Id && feed.Profile == new InventoryProfile("archive:" + first, "游戏档案 · " + first),
        "feed identity");
    var scan = feed.Scans.Single();
    Assert(scan.Id == one.Revision && scan.ScannedAt != default && scan.DurationSeconds == 0, "scan identity");
    Assert(Item(scan, "苹果") is { Count: 0, Change: null }, "zero remains zero");
    Assert(scan.Categories.All(c => c.Total == c.Items.Count && c.Found == c.Total), "category totals");
    Assert(scan.Categories.Single(c => c.Name == "抽卡资源&摩拉").Items.Single().Name == "摩拉", "currency override");
    Assert(scan.Categories.Single(c => c.Name == "养成道具").Items.Single().Name == "「乐园」的哲学", "catalog mapping");
    Assert(scan.Categories.Single(c => c.Name == "材料").Items.Any(i => i.Name == "FixtureOnly"), "unknown material");
    using (var document = JsonDocument.Parse(store.Snapshot()))
    {
        void Shape(JsonElement obj, params string[] names) =>
            Assert(obj.EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(names), "shape " + string.Join(",", names));
        var obj = document.RootElement;
        Shape(obj, "Version", "AccountId", "Profile", "IsDefault", "Scans");
        Shape(obj.GetProperty("Profile"), "Id", "Name");
        var row = obj.GetProperty("Scans")[0];
        Shape(row, "Id", "Name", "ScannedAt", "DurationSeconds", "Categories");
        var group = row.GetProperty("Categories")[0];
        Shape(group, "Name", "Found", "Total", "Items");
        Shape(group.GetProperty("Items")[0], "Name", "Count", "Change");
    }

    var scopes = new[] { owner with { Profile = "profile-B" }, owner with { Id = "session-B" },
        owner with { User = "other-user" } };
    foreach (var scope in scopes)
    {
        var separate = Open(scope);
        Assert(separate.List().Roles.Length == 0 && separate.Snapshot().Length == 0 &&
            separate.Load(first).Revision == "", "separate role/preference/history");
        Save(separate, first, new { Mora = 503 });
        separate.Publish(first, "");
        Assert(Item(Read(separate).Scans.Single(), "摩拉").Count == 503, "scope write");
    }
    Assert(Open(owner with { User = owner.User.ToUpperInvariant() }).Load(first).Revision == one.Revision,
        "account identity is case insensitive");
    Assert(Item(Read(store).Scans.Single(), "摩拉").Count == 100, "other scope cannot overwrite");
    store.Publish(second, first);
    Assert(Item(Read(store).Scans.Single(), "摩拉").Count == 900, "switch uid");
    store.Publish("", second);
    Assert(store.Snapshot().Length == 0 && store.List().Published == "", "withdraw");
    store.Publish(first, "");
    var two = Save(store, first, new { Mora = 40, Salt = 7, Wheat = 10 });
    var scans = Read(store).Scans;
    Assert(scans.Select(s => s.Id).SequenceEqual([two.Revision, one.Revision]), "newest first");
    Assert(Item(scans[0], "盐").Change == 4 && Item(scans[0], "摩拉").Change == -60, "delta both signs");
    Assert(Item(scans[0], "小麦").Change == null && !scans[0].Categories.SelectMany(c => c.Items).Any(i => i.Name == "苹果"),
        "new and omitted items are not inferred");
    Assert(Item(scans[1], "盐").Change == null, "first scan has no prior");
    var metadata = two.Copy();
    metadata.Goals.Clear();
    store.Save(metadata, false);
    Assert(Read(store).Scans.Length == 2 && store.Load(first).Goals.Count == 0, "metadata does not append history");
    Reject<InvalidOperationException>(() => store.Save(two, true), "stale update");
    Reject<InvalidOperationException>(() => store.Delete(two), "stale delete");
    Assert(two.Revision == scans[0].Id, "restore rejected revision");
    var invalid = ImportMaterials(metadata, new Dictionary<string, int> { ["Mora"] = 1, ["摩拉"] = 2 });
    Reject<InvalidDataException>(() => store.Save(invalid, true), "duplicate localized material");
    Reject<InvalidDataException>(() => ImportMaterials(metadata, new { Salt = -1 }), "reject invalid count");

    var candidate = ImportMaterials(metadata, new { Mora = 888 });
    var before = store.Snapshot();
    Reject<UnauthorizedAccessException>(() => RevokeAfterWrite().Save(candidate, true), "revoke after snapshot insert");
    Reject<UnauthorizedAccessException>(() => RevokeAfterWrite().Publish(second, first), "revoke after preference update");
    Reject<UnauthorizedAccessException>(() => RevokeAfterWrite().Delete(metadata), "revoke after cascade delete");
    Assert(candidate.Revision == metadata.Revision && store.Load(first).Revision == metadata.Revision &&
        before.SequenceEqual(store.Snapshot()), "transaction rollback including revision and preference");
    using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
    {
        sql.Open();
        using var command = sql.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_fixture BEFORE INSERT ON archive_snapshots BEGIN SELECT RAISE(ABORT, 'fixture'); END;";
        command.ExecuteNonQuery();
        Reject<SqliteException>(() => store.Save(candidate, true), "database error during append");
        command.CommandText = "DROP TRIGGER reject_fixture";
        command.ExecuteNonQuery();
    }
    Assert(store.Load(first).Revision == metadata.Revision && before.SequenceEqual(store.Snapshot()),
        "failed snapshot insert rolls back role write");

    var versions = new[] { ImportMaterials(metadata, new { Mora = 42 }), ImportMaterials(metadata, new { Mora = 43 }) };
    using var start = new ManualResetEventSlim();
    var writers = versions.Select(version => Task.Run(() =>
    {
        start.Wait();
        try { Open(owner).Save(version, true); return true; }
        catch (InvalidOperationException) { return false; }
    })).ToArray();
    start.Set();
    var winners = await Task.WhenAll(writers);
    Assert(winners.Count(x => x) == 1, "only one concurrent writer wins");
    var winner = versions[Array.IndexOf(winners, true)];
    Assert(store.Load(first).Revision == winner.Revision && Read(store).Scans is { Length: 3 } latest &&
        latest[0].Id == winner.Revision, "concurrent role and history agree");

    for (int i = 1; i <= 35; i++) Save(store, first, new { Salt = i });
    scans = Read(store).Scans;
    Assert(scans.Length == 31 && scans.Select(s => Item(s, "盐").Count).SequenceEqual(
        Enumerable.Range(5, 31).Reverse().Select(x => (long?)x)), "rolling history limit");
    Assert(Item(scans[^1], "盐").Change == null && scans.Take(30).All(s => Item(s, "盐").Change == 1),
        "pruned baseline");
    store.Delete(other);
    Assert(store.List().Published == first && Read(store).Scans.Length == 31, "delete unpublished role");
    var removed = store.Load(first);
    store.Delete(removed);
    Assert(store.Snapshot().Length == 0 && store.List() is { Roles.Length: 0, Published: "" }, "delete published role");
    Reject<InvalidOperationException>(() => store.Save(removed, true), "cannot resurrect a stale revision");
    Reject<InvalidDataException>(() => store.Publish(first, ""), "deleted scans cannot be republished");
    Assert(scopes.All(scope => Item(Read(Open(scope)).Scans.Single(), "摩拉").Count == 503),
        "delete preserves other scopes");
    Save(store, first, new { Salt = 0 });
    store.Publish(first, "");
    Assert(Item(Read(store).Scans.Single(), "盐") is { Count: 0, Change: null }, "recreated uid has no history");
    Save(store, first, new Dictionary<string, int>());
    Assert(Read(store).Scans[0].Categories.Count == 0, "explicit empty materials is a valid empty scan");
    Save(store, first, new { Salt = 12 });
    Assert(Item(Read(store).Scans[0], "盐").Change == null, "empty scan breaks comparison baseline");
    Console.WriteLine($"PASS game archive storage: {checks} checks");
}
finally
{
    // This newly allocated fixture has only SQLite files, no user-selected paths.
    foreach (var name in new[] { "game-archive.sqlite", "game-archive.sqlite-shm", "game-archive.sqlite-wal", "game-archive.sqlite-journal" })
        File.Delete(Path.Combine(dir.FullName, name));
    dir.Delete();
}
