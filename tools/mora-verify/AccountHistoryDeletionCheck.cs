using System.Reflection;
using Microsoft.Data.Sqlite;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class AccountHistoryDeletionCheck
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("soullink-removal-");
        try { Check(root.FullName); }
        finally { root.Delete(true); }
    }

    private static void Check(string root)
    {
        string run = Path.Combine(root, "run-db", "run.db");
        string ingest = Path.Combine(root, "run-db", "ingest.db");
        string inventory = Path.Combine(root, "bgi-inventory.sqlite");
        string folder = Path.Combine(root, "miyoushe");
        string diary = Path.Combine(folder, "miyoushe.db");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(run));
        static void Expect(bool value, string note)
        {
            if (!value) throw new InvalidOperationException(note);
        }
        static object Sql(string path, string sql, bool initRun = false)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
            db.Open();
            if (initRun)
                typeof(RunRecordStore).GetMethod("EnsureSchema", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, [db]);
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        Sql(run, """
            INSERT INTO run(run_id,account,group_name,start_at_ms,state) VALUES
                ('r','Test','same',1,'ok'), ('keep','Test2','same',1,'ok');
            INSERT INTO route(route_id,run_id,kind,name,start_at_ms,state) VALUES ('p','r','x','same',1,'ok');
            INSERT INTO route_evidence VALUES ('p',1,1,1);
            INSERT INTO pick_event(run_id,kind,ts_ms,line_no,line_offset) VALUES ('r','x',1,1,1);
            """, true);
        Sql(ingest, """
            CREATE TABLE ingest_cursor(account TEXT);
            INSERT INTO ingest_cursor VALUES ('test'),('Test2');
            CREATE TRIGGER retry BEFORE DELETE ON ingest_cursor BEGIN SELECT RAISE(ABORT,'test retry'); END;
            """);
        Sql(inventory, """
            CREATE TABLE inventory_scans(id INTEGER PRIMARY KEY, account TEXT);
            CREATE TABLE inventory_items(id INTEGER PRIMARY KEY);
            CREATE TABLE inventory_counts(scan INTEGER REFERENCES inventory_scans(id) ON DELETE CASCADE);
            INSERT INTO inventory_scans VALUES(1,'test'),(2,'Test2');
            INSERT INTO inventory_counts VALUES(1),(2);
            INSERT INTO inventory_items VALUES(1);
            """);
        var store = new MiyousheStore(() => diary);
        try { Expect(store.RunAsync(_ => true, false).GetAwaiter().GetResult(), store.LastErrorForTest); }
        finally { store.CloseForTest(); }
        Sql(diary, """
            INSERT INTO my_role(account,game_uid,region) VALUES ('test','1','cn');
            INSERT INTO my_cred_state(account,updated_at_ms) VALUES ('test',1);
            INSERT INTO my_os_cred_state(account,updated_at_ms) VALUES ('test',1);
            INSERT INTO my_ledger_cursor VALUES
                ('Test','1','cn','2026-10',1,0,0,1,'{}','only'),
                ('Test','1','cn','2026-11',1,0,0,1,'{}','both'),
                ('Test2','2','cn','2026-11',1,0,0,1,'{}','both');
            INSERT INTO my_ledger_stage VALUES ('only',1,'[]',1), ('both',1,'[]',1);
            """);
        var config = new AppConfig
        {
            Accounts = [new Account { Id = "live", UserName = "Test2", DisplayName = "Renamed" }],
            Actions = [new ActionItem { AccountId = "gone" }, new ActionItem { AccountId = "live" },
                new ActionItem { AccountId = QuickActionPlan.PrimaryId }],
            Automations = [new AutomationFlow { AccountId = "gone" }]
        };
        var ids = RemovedAccountUpgrade.MissingIds(config);
        var historyKeys = AccountHistoryDeletion.FindAccountNames(root);
        historyKeys.UnionWith(["LIVE", QuickActionPlan.PrimaryId]);
        var names = RemovedAccountUpgrade.MissingNames(config, historyKeys);
        AccountConfigurationRemoval.Purge(config, [], ["live", "LIVE"]);
        Expect(config.PendingAccountHistoryDeletes.Count == 0 && config.PendingAccountCredentialDeletes.Count == 0,
            "an active connection ID cannot be purged as a stale login");
        Sql(ingest, "INSERT INTO ingest_cursor VALUES ('live')");
        Expect(AccountHistoryDeletion.Apply(root, ["LIVE"], AccountConfigurationRemoval.ActiveHistoryKeys(config).ToArray()).Count == 0
            && (long)Sql(ingest, "SELECT count(*) FROM ingest_cursor WHERE account='live'") == 1,
            "a stale pending cleanup cannot delete the active connection's ingest cursor");
        Sql(ingest, "DROP TRIGGER retry; DELETE FROM ingest_cursor WHERE account='live'; CREATE TRIGGER retry BEFORE DELETE ON ingest_cursor BEGIN SELECT RAISE(ABORT,'test retry'); END;");
        Expect(ids.Keys.SequenceEqual(["gone"]) && names.Length == 1 && names[0].Equals("test", StringComparison.OrdinalIgnoreCase),
            "upgrade only offers missing accounts, never the renamed connection or primary session");
        config.Accounts.Add(new Account { Id = "gone", UserName = "TEST" });
        AccountConfigurationRemoval.Purge(config, ids.Keys, names);
        Expect(config.Actions.Count == 3 && config.Automations.Count == 1 && config.PendingAccountHistoryDeletes.Count == 0,
            "recheck before purging legacy candidates");
        config.Accounts.RemoveAt(1);
        AccountConfigurationRemoval.Purge(config, ids.Keys, []);
        Expect(config.Actions.Count == 2 && config.Automations.Count == 0 && config.PendingAccountHistoryDeletes.Count == 0,
            "selecting stale IDs alone preserves name-only history");
        string[] files = ["Test.cn.json", "Test.os.json", "Test.json", "Test.device", "Test2.cn.json", "Test.log", "old.cn.json"];
        foreach (string name in files) File.WriteAllText(Path.Combine(folder, name), "fixture");
        string[] active = ["Test2", "Test.cn"];
        string[] requested = ["TEST", "test"];
        Expect(AccountHistoryDeletion.Apply(root, requested, [@".\Test"], requested).Count == 0, "re-added account");
        Expect((long)Sql(run, "SELECT count(*) FROM run") == 2, "history must survive re-add");
        var retry = AccountHistoryDeletion.Apply(root, requested, active, requested);
        Expect(retry.Count == 1 && (long)Sql(ingest, "SELECT count(*) FROM ingest_cursor") == 2, "retry transaction");
        Sql(ingest, "DROP TRIGGER retry");
        for (int i = 0; i < 2; i++)
            Expect(AccountHistoryDeletion.Apply(root, retry.ToArray(), active, requested).Count == 0, "idempotent retry");
        Expect((string)Sql(run, "SELECT group_concat(run_id) FROM run") == "keep", "run ownership");
        foreach (string table in new[] { "route", "route_evidence", "pick_event" })
            Expect((long)Sql(run, $"SELECT count(*) FROM {table}") == 0, table);
        Expect((string)Sql(run, "SELECT group_concat(account) FROM run_mora_revision") == "Test2", "run revision");
        Expect((string)Sql(ingest, "SELECT group_concat(account) FROM ingest_cursor") == "Test2", "cursor");
        Expect((string)Sql(inventory, "SELECT group_concat(scan) FROM inventory_counts") == "2"
            && (long)Sql(inventory, "SELECT count(*) FROM inventory_items") == 1, "inventory cascade and dictionary");
        foreach (string table in new[] { "my_role", "my_cred_state", "my_os_cred_state", "my_diary_revision" })
            Expect((long)Sql(diary, $"SELECT count(*) FROM {table}") == 0, table);
        Expect((string)Sql(diary, "SELECT group_concat(generation) FROM my_ledger_stage") == "both", "shared generation");
        AccountHistoryDeletion.Apply(root, ["old"], active);
        foreach (string name in files)
            Expect(File.Exists(Path.Combine(folder, name)) == (name is "Test.cn.json" or "Test2.cn.json" or "Test.log" or "old.cn.json"), name);
    }
}
