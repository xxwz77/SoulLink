using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using SoulLink.RemoteProtocol;
using SoulLink.Services;

const string account = "inventory-test-one";
const string otherAccount = "inventory-test-two";
const string profile = "角色一";
const string otherProfile = "角色二";
const string lateArchiveProfile = "角色三";
const string repairedProfile = "历史修复";
const string category = "抽卡资源&摩拉";
const string item = "摩拉";
const string sourceName = "扫描结果.txt";
const string archiveName = "扫描结果历史记录.txt";

var sandbox = Directory.CreateTempSubdirectory("SoulLink.InventoryClearCheck-");
AppIdentity.DataDir = Path.Combine(sandbox.FullName, "data");
string originalRoot = Path.Combine(sandbox.FullName, "source-a");
string reboundRoot = Path.Combine(sandbox.FullName, "source-b");
string otherRoot = Path.Combine(sandbox.FullName, "source-c");
BgiPathResolver.Bind(account, originalRoot);
BgiPathResolver.Bind(otherAccount, otherRoot);

try
{
    if (args is ["scan-files", string currentFile, string historyFile])
    {
        string fixtureFolder = ProfileFolder(originalRoot, profile);
        File.Copy(currentFile, Path.Combine(fixtureFolder, sourceName));
        File.Copy(historyFile, Path.Combine(fixtureFolder, archiveName));
        int sourceRecords = File.ReadLines(historyFile).Count(line => line.StartsWith("===== 第 ", StringComparison.Ordinal));
        var watch = Stopwatch.StartNew();
        var inventory = await BgiDataCenter.GetInventoryAsync(account, profile, null);
        double importedMs = watch.Elapsed.TotalMilliseconds;
        Console.WriteLine($"ArchiveBlocks={sourceRecords} Visible={inventory.Records.Count} Retention={inventory.Retention} Latest={inventory.Record?.ScannedAt:yyyy-MM-dd HH:mm:ss} FirstImportMs={importedMs:F1}");
        watch.Restart();
        foreach (var entry in inventory.Records)
        {
            var result = await BgiDataCenter.GetInventoryAsync(account, profile, entry.Id);
            var scan = result.Record!;
            var mora = scan.Categories.Single(group => group.Name == category).Items.Single(row => row.Name == item);
            Console.WriteLine($"{entry.ScannedAt:yyyy-MM-dd HH:mm:ss} {scan.Categories.Count} categories {scan.Categories.Sum(group => group.Items.Count)} item rows unknown={scan.Categories.Sum(group => group.Items.Count(row => row.Count == null))} 摩拉={mora.Count}");
        }
        Check(BgiDataCenter.GetInventoryHistory(account, profile, category, item).Count == inventory.Records.Count,
            "扫描列表和趋势不同步");
        Console.WriteLine($"DetailAndTrendMs={watch.Elapsed.TotalMilliseconds:F1}");
        return;
    }

    var today = DateTime.Today;
    string selectedFolder = ProfileFolder(originalRoot, profile);
    string source = Path.Combine(selectedFolder, sourceName);
    string archive = Path.Combine(selectedFolder, archiveName);
    string lateArchiveFolder = ProfileFolder(originalRoot, lateArchiveProfile);
    string oldScan = Scan(today.AddDays(-1), 400);
    string originalArchive = Archive(today.AddDays(-30), 300);
    File.WriteAllText(source, oldScan);
    File.WriteAllText(archive, originalArchive);
    File.WriteAllText(Path.Combine(lateArchiveFolder, sourceName), oldScan);
    File.WriteAllText(Path.Combine(ProfileFolder(originalRoot, otherProfile), sourceName), Scan(today.AddDays(-1), 700));
    File.WriteAllText(Path.Combine(ProfileFolder(otherRoot, profile), sourceName), Scan(today.AddDays(-1), 800));
    File.WriteAllText(Path.Combine(ProfileFolder(reboundRoot, profile), sourceName), Scan(today.AddDays(-1), 900));

    var initial = await BgiDataCenter.GetInventoryAsync(account, profile, null);
    var profiles = await BgiDataCenter.GetInventoryProfilesAsync(account);
    Check(profiles.Select(p => p.Id).SequenceEqual(initial.Profiles.Select(p => p.Id)) &&
          profiles.Single(p => p.Id == profile).HasRecords && profiles.Single(p => p.Id == otherProfile).HasRecords,
          "档案摘要应复用当前记录索引及显示顺序");
    Check(initial.Records.Count == 2 && initial.ClearToken is { Length: 64 }, "历史源未导入");
    await BgiDataCenter.SetInventoryRetentionAsync(account, profile, "7d", confirmed: true);
    await BgiDataCenter.SetInventoryFollowAsync(account, category, item, followed: true);
    Check(CountRows("inventory_protected_counts", account, profile) == 1, "应有归档的受保护趋势点");
    Check(CountRows("inventory_changes", account, profile) == 1, "应有旧的数量变化");

    string token = initial.ClearToken!;
    var request = WebServer.ReadInventoryClearRequest(Encoding.UTF8.GetBytes(
        $$"""{"user":"{{account}}","profile":"{{profile}}","token":"{{token}}","confirmed":true}"""));
    Check(request == (account, profile, token, true), "清理请求字段未正确解析");
    Check(RemoteFeatureRoutes.TryMatch("POST", "/api/bgi/inventory/clear", out var route) &&
          route.RequiresControl && route.BodyLimit == 4096 &&
          !RemoteFeatureRoutes.TryMatch("GET", "/api/bgi/inventory/clear", out _), "远程清理必须使用写权限");
    await ExpectFault(409, () => BgiDataCenter.ClearInventoryScansAsync(account, profile, token, confirmed: false));
    await ExpectFault(409, () => BgiDataCenter.ClearInventoryScansAsync(account, otherProfile, token, confirmed: true));
    await ExpectFault(409, () => BgiDataCenter.ClearInventoryScansAsync(otherAccount, profile, token, confirmed: true));

    BgiPathResolver.Bind(account, reboundRoot);
    await ExpectFault(409, () => BgiDataCenter.ClearInventoryScansAsync(account, profile, token, confirmed: true));
    Check(await ReadCount(account, profile) == 900, "改绑之后仍能误清同名角色");
    BgiPathResolver.Bind(account, originalRoot);

    await BgiDataCenter.ClearInventoryScansAsync(request.User, request.Profile, request.Token, request.Confirmed);
    var clearedProfiles = await BgiDataCenter.GetInventoryProfilesAsync(account);
    Check(!clearedProfiles.Any(p => p.Id == profile && p.HasRecords) &&
          clearedProfiles.Single(p => p.Id == otherProfile).HasRecords, "清理后的档案摘要不可跨角色、不可显示历史数据");
    await CheckCleared();
    Check(File.ReadAllText(source) == oldScan && File.ReadAllText(archive) == originalArchive, "原始扫描或备份被改动");
    Check(await ReadCount(account, otherProfile) == 700 && await ReadCount(otherAccount, profile) == 800,
        "其他角色或账号被误清理");

    var lateArchive = await BgiDataCenter.GetInventoryAsync(account, lateArchiveProfile, null);
    await BgiDataCenter.ClearInventoryScansAsync(account, lateArchiveProfile, lateArchive.ClearToken!, confirmed: true);
    BgiDataCenter.StopInventory();
    File.WriteAllText(Path.Combine(selectedFolder, "扫描结果-复制.txt"), oldScan);
    string latePath = Path.Combine(lateArchiveFolder, archiveName);
    File.WriteAllText(latePath, originalArchive);
    await CheckCleared();
    Check(await ReadCount(account, lateArchiveProfile) == null, "清理前的补写归档被重新导入");
    DateTime freshTimestamp = DateTime.Now.AddSeconds(2);
    WriteScan(source, freshTimestamp, 500);
    File.WriteAllText(latePath, originalArchive + "\n" + Archive(freshTimestamp, 600));
    using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    while (await ReadCount(account, profile) != 500 || await ReadCount(account, lateArchiveProfile) != 600)
        await Task.Delay(50, timeLimit.Token);
    var fresh = await BgiDataCenter.GetInventoryAsync(account, profile, null);
    var points = BgiDataCenter.GetInventoryHistory(account, profile, category, item);
    Check(fresh.Records.Count == 1 && fresh.Record!.Categories[0].Items[0].Change == null &&
          points is [{ Count: 500 }], "新扫描混入了已清空的历史");
    Check((await BgiDataCenter.GetInventoryAsync(account, lateArchiveProfile, null)).Records.Count == 1,
        "归档允许恢复新扫描时混入了已清空的历史");
    await ExpectFault(409, () => BgiDataCenter.ClearInventoryScansAsync(account, profile, token, confirmed: true));
    Check(await ReadCount(account, profile) == 500, "旧清理请求重放影响了新扫描");

    string scanReplacement = source + ".partial";
    File.WriteAllText(scanReplacement, Scan(freshTimestamp, 505));
    File.SetLastWriteTimeUtc(scanReplacement, File.GetLastWriteTimeUtc(source).AddDays(-1));
    File.Move(scanReplacement, source, overwrite: true);
    using var replacementDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    while (BgiDataCenter.GetInventoryHistory(account, profile, category, item).Last().Count != 505)
        await Task.Delay(30, replacementDeadline.Token);
    BgiDataCenter.StopInventory();
    File.WriteAllText(scanReplacement, Scan(freshTimestamp, 510));
    File.SetLastWriteTimeUtc(scanReplacement, File.GetLastWriteTimeUtc(source).AddDays(-1));
    File.Move(scanReplacement, source, overwrite: true);
    Check(await ReadCount(account, profile) == 510 &&
        BgiDataCenter.GetInventoryHistory(account, profile, category, item).Last().Count == 510,
        "离线替换后的全量纠正必须从已保存文件身份重建历史");
    Check(await ReadCount(account, otherProfile) == 700 && await ReadCount(otherAccount, profile) == 800,
        "扫描文件的原子替换影响了其他同名档案");

    BgiPathResolver.Bind(account, reboundRoot);
    Check(await ReadCount(account, profile) == 900, "原绑定的清理影响了另一个来源");
    Console.WriteLine("PASS 背包档案清理范围、授权确认、重启防回填与重扫恢复");

    string repairFolder = ProfileFolder(reboundRoot, repairedProfile);
    string otherRepairFolder = ProfileFolder(otherRoot, repairedProfile);
    File.WriteAllText(Path.Combine(repairFolder, sourceName), Scan(today.AddDays(-3), 101));
    File.WriteAllText(Path.Combine(repairFolder, "扫描结果-旧.txt"), Scan(today.AddDays(-4), 100));
    File.WriteAllText(Path.Combine(otherRepairFolder, sourceName), Scan(today.AddDays(-3), 201));
    BgiDataCenter.StopInventory();
    Check((await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null)).Records.Count == 2 &&
          await ReadCount(otherAccount, repairedProfile) == 201, "旧库未建立档案基线");
    SaveLegacyArchiveMarker(account, repairedProfile);
    BgiDataCenter.StopInventory();

    const string unknownItem = "奇怪的蜜汁叉烧";
    string repairArchive = Path.Combine(repairFolder, archiveName);
    File.WriteAllText(repairArchive, Archive(today.AddDays(-1), 103) + "\n" +
        Archive(today.AddDays(-2), 102)
            .Replace("【抽卡资源&摩拉】", "【异常重复】1 组\n  星蕈 ×2\n【问题】1 条\n【抽卡资源&摩拉】", StringComparison.Ordinal) +
        "\n【食物】1/2 种\n  奇怪的蜜汁叉烧 ×?\n  星蕈 ×0\n");
    File.WriteAllText(Path.Combine(otherRepairFolder, archiveName), Archive(today.AddDays(-1), 203));

    var repaired = await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null);
    var otherRepaired = await BgiDataCenter.GetInventoryAsync(otherAccount, repairedProfile, null);
    Check(repaired.Records.Select(row => row.ScannedAt).SequenceEqual(
              new[] { today.AddDays(-1), today.AddDays(-2), today.AddDays(-3), today.AddDays(-4) }) &&
          repaired.Record?.ScannedAt == today.AddDays(-1) && repaired.Record.Categories[0].Items[0].Count == 103 &&
          otherRepaired.Records.Count == 2 && otherRepaired.Record?.Categories[0].Items[0].Count == 203,
        "重复导入旧档案失败，或默认扫描/账号范围不正确");
    var missing = await BgiDataCenter.GetInventoryAsync(account, repairedProfile, repaired.Records[1].Id);
    Check(missing.Record!.Categories[1].Items is [{ Name: unknownItem, Count: null, Change: null }, { Name: "星蕈", Count: 0 }] &&
          BgiDataCenter.GetInventoryHistory(account, repairedProfile, category, item).Select(point => point.Count)
              .SequenceEqual(new long?[] { 100, 101, 102, 103 }), "未知数量、物品零库存或已知数量的趋势错误");
    Check(BgiDataCenter.GetInventoryHistory(account, repairedProfile, "食物", unknownItem).All(point => point.Count == null),
        "未知数量变成了实际数量");
    Check((await BgiDataCenter.SetInventoryFollowAsync(account, "食物", unknownItem, followed: true))
            .Any(follow => follow.Name == unknownItem), "历史中数量未知的物品无法关注");
    await ExpectFault(404, () => BgiDataCenter.SetInventoryFollowAsync(otherAccount, "食物", unknownItem, followed: true));
    Check(CountRows("inventory_archive_state", account, repairedProfile) == 1 &&
          CountRows("inventory_archive_state", otherAccount, repairedProfile) == 1, "按档案保存归档文件状态失败");
    BgiDataCenter.StopInventory();
    Check((await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null)).Records.Count == 4 &&
          (await BgiDataCenter.GetInventoryAsync(otherAccount, repairedProfile, null)).Records.Count == 2,
        "重启后重复导入或丢失隔离档案");
    Console.WriteLine("PASS 旧版标记修复、最新扫描选择、未知库存、同名多账号档案及重启幂等");

    File.AppendAllText(repairArchive, "\n" + Archive(today, 104));
    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
        while (await ReadCount(account, repairedProfile) != 104)
            await Task.Delay(50, limit.Token);
    Check((await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null)).Records.Count == 5 &&
        (await BgiDataCenter.GetInventoryAsync(otherAccount, repairedProfile, null)).Records.Count == 2,
        "历史追加未捕获或影响其他账号");

    string replacement = repairArchive + ".part";
    File.WriteAllText(replacement, File.ReadAllText(repairArchive)
        .Replace($"{today:yyyy-MM-dd}", $"{today.AddDays(1):yyyy-MM-dd}", StringComparison.Ordinal));
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(repairArchive));
    Check(new FileInfo(replacement).Length == new FileInfo(repairArchive).Length, "替换样本大小不相同");
    File.Move(replacement, repairArchive, overwrite: true);
    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
        while ((await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null)).Records.Count != 6)
            await Task.Delay(50, limit.Token);
    Check((await BgiDataCenter.GetInventoryAsync(account, repairedProfile, null)).Record?.ScannedAt == today.AddDays(1),
        "同一修改时间和长度的新归档未检测到");
    Console.WriteLine("PASS 归档追加与同一时间和长度的替换");

    string scannerRoot = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "scanner-path")).FullName;
    string scripts = Path.Combine(scannerRoot, "User", "JsScript");
    string legacy = Path.Combine(scripts, "背包扫描");
    string preferred = Path.Combine(scripts, "BackpackScanner");
    BgiPathResolver.Bind(account, scannerRoot);
    Check((await BgiDataCenter.GetInventoryAsync(account, null, null)).Profiles.Count == 0, "初始没有扫描目录");

    string legacyProfile = ProfileFolder(scannerRoot, profile);
    File.WriteAllText(Path.Combine(legacyProfile, sourceName), Scan(today.AddDays(-2), 110));
    File.WriteAllText(Path.Combine(legacyProfile, archiveName), Archive(today.AddDays(-3), 100));
    await WaitForScanner(result => result.Records.Count == 2 && result.Record?.Categories[0].Items[0].Count == 110);

    Directory.Move(legacy, preferred);
    string preferredProfile = Path.Combine(preferred, "record", profile);
    string preferredArchive = Path.Combine(preferredProfile, archiveName);
    File.AppendAllText(preferredArchive, "\n" + Archive(today.AddDays(-1), 120));
    await WaitForScanner(result => result.Records.Count == 3 && result.Record?.Categories[0].Items[0].Count == 120);

    string fallbackProfile = ProfileFolder(scannerRoot, otherProfile);
    File.WriteAllText(Path.Combine(fallbackProfile, sourceName), Scan(today.AddDays(1), 900));
    File.WriteAllText(Path.Combine(ProfileFolder(scannerRoot, profile), archiveName), Archive(today.AddDays(2), 999));
    WriteScan(Path.Combine(preferredProfile, sourceName), today, 130);
    var preferredResult = await WaitForScanner(result => result.Record?.Categories[0].Items[0].Count == 130);
    Check(preferredResult.Profiles is [{ Id: profile }] && preferredResult.Records.Count == 4 &&
          BgiDataCenter.GetInventoryHistory(account, profile, category, item).Select(point => point.Count)
              .SequenceEqual(new long?[] { 100, 110, 120, 130 }), "新旧目录共存时只能导入新目录");

    Directory.Move(preferred, Path.Combine(sandbox.FullName, "renamed-scanner"));
    await WaitForScanner(result => result.Record?.Categories[0].Items[0].Count == 999 &&
        result.Profiles.Any(entry => entry.Id == otherProfile));
    Directory.CreateDirectory(preferred);
    await WaitForScanner(result => result.Profiles.Count == 0);
    Console.WriteLine("PASS BackpackScanner 目录优先、实时重命名、归档续读与旧目录回退");

    async Task<BgiDataCenter.InventoryResult> WaitForScanner(Func<BgiDataCenter.InventoryResult, bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (true)
        {
            var result = await BgiDataCenter.GetInventoryAsync(account, null, null);
            if (ready(result)) return result;
            await Task.Delay(50, limit.Token);
        }
    }

    async Task CheckCleared()
    {
        var empty = await BgiDataCenter.GetInventoryAsync(account, profile, null);
        Check(empty.Profile == profile && empty.Records.Count == 0 && empty.Record == null && empty.ClearToken == null &&
              empty.Retention == "7d" && empty.Followed is [{ Name: item }], "清理状态、关注或保留设置不正确");
        Check(BgiDataCenter.GetInventoryHistory(account, profile, category, item).Count == 0 &&
              CountRows("inventory_protected_counts", account, profile) == 0 &&
              CountRows("inventory_changes", account, profile) == 0, "仍存在库存趋势或物品变化");
    }
}
finally
{
    BgiDataCenter.StopInventory();
    sandbox.Delete(recursive: true);
}

static async Task<long?> ReadCount(string account, string profile) =>
    (await BgiDataCenter.GetInventoryAsync(account, profile, null)).Record?.Categories[0].Items[0].Count;

static string ProfileFolder(string root, string profile) =>
    Directory.CreateDirectory(Path.Combine(root, "User", "JsScript", "背包扫描", "record", profile)).FullName;

static string Scan(DateTime timestamp, int count) => FormattableString.Invariant($"""
    背包扫描结果
    时间：{timestamp:yyyy-MM-dd HH:mm:ss} 耗时：1.2s
    【抽卡资源&摩拉】 1/1 种
    摩拉 ×{count}
    """);

static string Archive(DateTime timestamp, int count) => FormattableString.Invariant($"""
    ===== 第 1 次 · {timestamp:yyyy-MM-dd HH:mm:ss} · 耗时 1.2s =====
    {Scan(timestamp, count)}
    """);

static void WriteScan(string path, DateTime timestamp, int count)
{
    string pending = path + ".part";
    File.WriteAllText(pending, Scan(timestamp, count));
    File.Move(pending, path, overwrite: true);
}

static long CountRows(string table, string account, string profile)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(AppIdentity.DataDir, "bgi-inventory.sqlite"),
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false
    }.ToString());
    db.Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE account=$account AND profile=$profile;";
    cmd.Parameters.AddWithValue("$account", account);
    cmd.Parameters.AddWithValue("$profile", profile);
    return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
}

static void SaveLegacyArchiveMarker(string account, string profile)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(AppIdentity.DataDir, "bgi-inventory.sqlite"),
        Pooling = false
    }.ToString());
    db.Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS inventory_archive_imports (
            account TEXT COLLATE NOCASE NOT NULL,
            binding TEXT NOT NULL,
            profile TEXT COLLATE NOCASE NOT NULL,
            PRIMARY KEY (account, binding, profile)
        ) WITHOUT ROWID;
        INSERT INTO inventory_archive_imports(account,binding,profile)
        SELECT DISTINCT account,binding,profile FROM inventory_scans WHERE account=$account AND profile=$profile;
        """;
    cmd.Parameters.AddWithValue("$account", account);
    cmd.Parameters.AddWithValue("$profile", profile);
    Check(cmd.ExecuteNonQuery() == 1, "旧版归档标记未写入");
}

static async Task ExpectFault(int status, Func<Task> run)
{
    try { await run(); }
    catch (BgiDataCenter.InventoryFault error) when (error.Status == status) { return; }
    throw new InvalidOperationException($"Expected HTTP {status}");
}

static void Check(bool result, string error)
{
    if (!result) throw new InvalidOperationException(error);
}

namespace SoulLink.Services
{
    internal static class AppIdentity { internal static string DataDir { get; set; } = ""; }
    internal static class App { internal static object Config { get; } = new(); }
    internal static class AccountScope
    {
        internal sealed record Account(string UserName);
        internal static IEnumerable<Account> Accounts(object config) => BgiPathResolver.Users.Select(user => new Account(user));
    }
    internal static class BgiPathResolver
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Paths = new();
        internal static IEnumerable<string> Users => Paths.Keys;
        internal static void Bind(string user, string root) => Paths[user] = Path.Combine(root, "BetterGI.exe");
        internal static string GetBoundPath(string user) => Paths[user];
        internal static bool HasSharedBoundDirectory(string user, string exe) => Paths.Any(pair => pair.Key != user && pair.Value == exe);
    }
    public static partial class BgiDataCenter
    {
        internal static event Action<string> AccountDataChanged { add { } remove { } }
        private static void StopConfigurationWatchers() { }
    }
    internal static class TickHub
    {
        internal static IDisposable RegisterBackground(string key, int seconds, Action callback) => throw new NotSupportedException();
    }
    internal static class LogBus
    {
        internal static void Warn(string message, string detail) => Console.Error.WriteLine($"{message} ({detail})");
    }
    public static partial class WebServer
    {
        private static bool IsAuthorized(HttpListenerContext ctx) => throw new NotSupportedException();
        private static bool EditorSameOrigin(HttpListenerContext ctx) => throw new NotSupportedException();
        private static Task WriteJson(HttpListenerContext ctx, object data, int status = 200) => throw new NotSupportedException();
    }
}
