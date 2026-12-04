using System.Reflection;
using System.Text;
using SoulLink.Services;

public static class DogfoodEndToEnd
{
    private const string FixtureA = "日期:2026/12/03，运行收尾路线收尾额外A，狗粮经验56280，摩拉20832\n";
    private const string FixtureB = "日期:2026/12/03，运行收尾路线收尾额外B，狗粮经验56281，摩拉20832\n";

    public static int Main(string[] args)
    {
        string root = Directory.CreateTempSubdirectory("SoulLink-dogfood-e2e-").FullName;
        var host = typeof(AccountStateCenter).Assembly;
        var type = host.GetType("SoulLink.Services.DogfoodAccountData", throwOnError: true)!;
        var source = Activator.CreateInstance(type, nonPublic: true)!;
        var refresh = type.GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var readCount = typeof(DogfoodRecordReader).GetField("FileReadCount", BindingFlags.Static | BindingFlags.NonPublic)!;
        var summary = host.GetType("SoulLink.Services.AccountOverviewData", throwOnError: true)!
            .GetMethod("ReadDogfood", BindingFlags.Static | BindingFlags.NonPublic)!;
        var time = new DateTime(2026, 12, 3, 7, 30, 0);
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string a3Path = Path.Combine(root, "BetterGI - A3", "BetterGI.exe");
        string commonPath = Path.Combine(root, "betterGI", "BetterGI.exe");
        var a3 = Account("A3", a3Path);
        var a1 = Account("A1", commonPath);
        var primary = Account("primary", commonPath);
        AccountState[] accounts = [a1, primary, a3];

        bool Refresh(DateTime at) => (bool)refresh.Invoke(source,
            [accounts, (Func<string, string>)(user => roles.GetValueOrDefault(user, "")), at])!;
        string RouteLabel(AccountState account)
        {
            var row = summary.Invoke(null, [account, time.Date])!;
            return (string)row.GetType().GetProperty("RouteLabel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(row)!;
        }

        try
        {
            string sample = Record(a3Path, args.Length == 0 ? "299111123" : Path.GetFileNameWithoutExtension(args[0]));
            if (args.Length == 0) File.WriteAllText(sample, FixtureA);
            else File.Copy(args[0], sample);
            string a1File = Record(commonPath, "299111124");
            string primaryFile = Record(commonPath, "299111125");
            File.WriteAllText(a1File, FixtureB);
            Check(Refresh(time) && a3.DogfoodValid && a3.DogfoodRoute == DogfoodEndingRoute.EndingA
                && a3.DogfoodExp == 56280 && a3.DogfoodMora == 20832 && RouteLabel(a3) == "A · 联机",
                "A3's unique numeric filename reaches the actual account overview with the Dec 3 sample");
            Check(!a1.DogfoodValid && !primary.DogfoodValid && RouteLabel(a1) == "—" && RouteLabel(primary) == "—",
                "the other two accounts cannot claim a unique file in their shared directory");

            File.WriteAllText(Record(a3Path, "incomplete"), "尚无记录");
            Refresh(time);
            Check(RouteLabel(a3) == "A · 联机", "only a valid record participates in the standalone fallback");
            long warmed = (long)readCount.GetValue(null)!;
            Refresh(time);
            Check((long)readCount.GetValue(null)! == warmed, "unchanged files do not cause repeated record parsing");

            File.WriteAllText(primaryFile, FixtureA);
            roles[a1.UserName] = "299111124";
            roles[primary.UserName] = "299111125";
            Check(Refresh(time) && RouteLabel(a1) == "B · 自跑" && RouteLabel(primary) == "A · 联机",
                "explicit per-account roles separate two valid files in the same BetterGI directory");
            roles[primary.UserName] = roles[a1.UserName];
            Check(Refresh(time) && !a1.DogfoodValid && !primary.DogfoodValid
                && a1.DogfoodRecords.Count == 0 && primary.DogfoodRecords.Count == 0,
                "a conflict removes both roles' old snapshots instead of displaying the same file twice");

            File.WriteAllText(Record(a3Path, "unrelated"), FixtureB);
            Check(Refresh(time) && RouteLabel(a3) == "—", "an unconfigured account with multiple valid candidates stays unresolved");
            string renamed = Group(a3Path, "改名后的配置组");
            File.WriteAllText(renamed, $$$"""
            {"Projects":[
              {"Type":"Javascript","FolderName":"another-script","JsScriptSettingsObject":{"accountName":"unrelated"}},
              {"Type":"Javascript","FolderName":"AAA-Artifacts-Bulk-Supply","JsScriptSettingsObject":{"accountName":"{{{Path.GetFileNameWithoutExtension(sample)}}}"}}]}
            """);
            Check(Refresh(time) && RouteLabel(a3) == "A · 联机",
                "a renamed configuration group matches the intended script project, not an earlier unrelated accountName");

            string alternate = Record(a3Path, "alternate");
            string equalStamp = Record(a3Path, "same-stamp");
            File.WriteAllText(alternate, FixtureA, Encoding.UTF8);
            File.WriteAllText(equalStamp, FixtureB, Encoding.UTF8);
            var stamp = new DateTime(2026, 12, 3, 0, 30, 0, DateTimeKind.Utc);
            foreach (string path in new[] { alternate, equalStamp })
            {
                File.SetCreationTimeUtc(path, stamp);
                File.SetLastWriteTimeUtc(path, stamp);
            }
            SetSource(renamed, "alternate");
            Check(Refresh(time) && a3.DogfoodRoute == DogfoodEndingRoute.EndingA, "the configured source selects the old route");
            SetSource(renamed, "same-stamp");
            Check(Refresh(time) && a3.DogfoodRoute == DogfoodEndingRoute.EndingB && a3.DogfoodRecordPath == equalStamp,
                "a changed record path is re-read despite identical size and timestamps");
            Refresh(time.Date.AddHours(3));
            Check(!a3.DogfoodValid, "at 03:00 a Dec 3 record is still outside the 04:00 business day");
            a3.LanLogSource = true;
            Check(Refresh(time) && a3.DogfoodRecords.Count == 0 && RouteLabel(a3) == "—",
                "switching to a remote source clears the previous local result");
            return 0;
        }
        finally
        {
            DogfoodWatcher.StopAll();
            Directory.Delete(root, recursive: true);
        }
    }

    private static AccountState Account(string name, string bgiPath) => new() { AccountId = name, UserName = name, BgiPath = bgiPath };

    private static string Record(string exe, string name)
    {
        string records = Path.Combine(Path.GetDirectoryName(exe)!, "User", "JsScript", DogfoodRecordReader.ScriptFolder, "records");
        Directory.CreateDirectory(records);
        return Path.Combine(records, name + ".txt");
    }

    private static string Group(string exe, string name)
    {
        string groups = Path.Combine(Path.GetDirectoryName(exe)!, "User", "ScriptGroup");
        Directory.CreateDirectory(groups);
        return Path.Combine(groups, name + ".json");
    }

    private static void SetSource(string group, string name) => File.WriteAllText(group, $$$"""
        {"projects":[{"type":"Javascript","folderName":"AAA-Artifacts-Bulk-Supply","jsScriptSettingsObject":{"accountName":"{{{name}}}"}}]}
        """);

    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException(scenario);
        Console.WriteLine("PASS " + scenario);
    }
}
