using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services
{
    public sealed record MiyousheRole(string Account, string GameUid, string Region, string Nickname, int Level);
    public sealed record MiyousheSignResult(string Account, string GameUid, string Date, string State,
        int Retcode, string Message, string RewardName, int RewardCount, long TsMs);
    public sealed record MiyousheLedgerEntry(string Account, string GameUid, string Region, string YearMonth,
        int Kind, int ActionId, string Action, long? Num, long? SingleMora, int? Count, string TimeText, long? TsMs,
        string RawJson, string Source, long FetchedAtMs, int SourceOrdinal = 0);
    public sealed record MiyousheLedgerDay(string Account, string GameUid, string Day, int Kind,
        long? Primogems, long? Mora, string RawJson, string Source, long FetchedAtMs);
    public sealed record MiyousheLedgerMonth(string Account, string GameUid, string YearMonth,
        long? CurrentPrimogems, long? CurrentMora, long? LastPrimogems, long? LastMora,
        int? PrimogemRate, int? MoraRate, string RawJson, string Source, long FetchedAtMs);
    internal sealed record MiyousheDiaryIncome(string Key, string Period, long? Mora, long? Primogems);
    public sealed record MiyousheCredentialState(string Account, string State, string Detail, long UpdatedAtMs);
    internal sealed record MiyousheLedgerScope(string Account, string GameUid, string Region, string YearMonth, int Kind,
        long WindowStartMs, long WindowEndMs);
    internal sealed record MiyousheLedgerCursor(MiyousheLedgerScope Scope, int Page, string StateJson,
        string Generation = "");
    internal sealed record MiyousheLedgerPage(string RawList, long FetchedAtMs);
    public sealed record MiyousheArchive(IReadOnlyList<MiyousheRole> Roles,
        IReadOnlyList<MiyousheLedgerEntry> Entries, IReadOnlyList<MiyousheLedgerDay> Days,
        IReadOnlyList<MiyousheLedgerMonth> Months, IReadOnlyList<MiyousheSignResult> Signs,
        MiyousheCredentialState? CredentialState);

    /// <summary>独立米游社事实库。原始流水不做分类、过滤或击杀数推断。</summary>
    internal sealed partial class MiyousheStore
    {
        private const string LedgerEntryColumns = "account,game_uid,region,year_month,kind,action_id,action,num,single_mora," +
            "count,time_text,ts_ms,raw_json,source,fetched_date,source_ordinal,pull_confirmed,fetched_at_ms";
        private const string LedgerEntryDefinition = @"(
 id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL,game_uid TEXT NOT NULL,region TEXT NOT NULL DEFAULT '',
 year_month TEXT NOT NULL,kind INTEGER NOT NULL,action_id INTEGER NOT NULL,action TEXT NOT NULL DEFAULT '',
 num INTEGER,single_mora INTEGER,count INTEGER,time_text TEXT NOT NULL DEFAULT '',ts_ms INTEGER,raw_json TEXT NOT NULL,source TEXT NOT NULL,
 fetched_date TEXT NOT NULL DEFAULT '',source_ordinal INTEGER NOT NULL DEFAULT 0,
 pull_confirmed INTEGER NOT NULL DEFAULT 0,fetched_at_ms INTEGER NOT NULL,
 UNIQUE(account,game_uid,region,year_month,kind,action_id,time_text,raw_json,source_ordinal))";
        internal static MiyousheStore Shared { get; set; } = new(() =>
            System.IO.Path.Combine(AppIdentity.DataDir, "miyoushe", "miyoushe.db"));
        private readonly Func<string> _path;
        private bool _migrationChecked;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private SqliteConnection? _db;
        private bool _warned;
        private bool _healthy;
        private long _connectionRevision;
        private Exception? _lastFailure;
        internal string LastErrorForTest { get; private set; } = "";        internal bool IsHealthy => _healthy && _db != null;
        internal Exception? LastFailure => _lastFailure;
        internal int ErrorCountForTest { get; private set; }
        internal MiyousheStore(Func<string> path) { _path = path; }

        internal void CloseForTest()
        {
            _db?.Dispose();
            _db = null;
            _healthy = false;
        }

        internal async Task<T> RunAsync<T>(Func<SqliteConnection, T> action, T fallback, CancellationToken ct = default)
        {
            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }

            Exception? failure = null;
            T result = fallback;
            try
            {
                // SemaphoreSlim.WaitAsync may complete synchronously when the gate is free.
                // Always run SQLite open/query work on a worker so UI callers never execute it inline.
                result = await Task.Run(() =>
                {
                    EnsureOpen();
                    return action(_db!);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failure = ex;
                ErrorCountForTest++;
                LastErrorForTest=ex.GetType().Name+": "+ex.Message;
                _healthy=false; _lastFailure=ex;
                try { _db?.Dispose(); } catch { }
                _db = null;
            }
            finally { _gate.Release(); }

            if (failure != null && !_warned)
            {
                _warned = true;
                App.AppendErrorLog("MiyousheStore", new InvalidOperationException("米游社数据库暂不可用"));
            }
            return result;
        }

        internal sealed record DiaryRevision(long Connection, long Revision, string Region);

        internal Task<Dictionary<(string Account, string Role), DiaryRevision>?> ReadDiaryRevisionsAsync(
            IReadOnlyList<(string Account, string Role)> scopes) =>
            RunAsync<Dictionary<(string Account, string Role), DiaryRevision>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT COALESCE((SELECT revision FROM my_diary_revision WHERE account=$account),0),
                        COALESCE((SELECT region FROM my_role WHERE account=$account COLLATE NOCASE AND game_uid=$uid
                            AND region<>'' ORDER BY fetched_at_ms DESC,region LIMIT 1),
                            (SELECT MIN(region) FROM (SELECT DISTINCT region FROM my_ledger_entry
                                WHERE account=$account COLLATE NOCASE AND game_uid=$uid AND region<>'' LIMIT 2) HAVING COUNT(*)=1),'');
                    """;
                var account = cmd.Parameters.AddWithValue("$account", "");
                var uid = cmd.Parameters.AddWithValue("$uid", "");
                var result = new Dictionary<(string Account, string Role), DiaryRevision>();
                foreach (var scope in scopes)
                {
                    account.Value = scope.Account;
                    uid.Value = scope.Role;
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read()) result[scope] = new(_connectionRevision, reader.GetInt64(0), reader.GetString(1));
                }
                return result;
            }, null);

        private void EnsureOpen()
        {
            if (_db != null) return;
            string path = _path();
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            _db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5
            }.ToString());
            _db.Open();
            _healthy=true;
            PreserveLegacyTables();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = @"PRAGMA busy_timeout=5000;PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;PRAGMA foreign_keys=ON;
CREATE TABLE IF NOT EXISTS my_role(account TEXT NOT NULL,game_uid TEXT NOT NULL,region TEXT NOT NULL,
 nickname TEXT NOT NULL DEFAULT '',level INTEGER NOT NULL DEFAULT 0,raw_json TEXT NOT NULL DEFAULT '{}',
 fetched_at_ms INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,game_uid));
CREATE TABLE IF NOT EXISTS my_sign_log(id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL,
 game_uid TEXT NOT NULL DEFAULT '',sign_date TEXT NOT NULL,state TEXT NOT NULL,retcode INTEGER NOT NULL DEFAULT 0,
 message TEXT NOT NULL DEFAULT '',reward_name TEXT NOT NULL DEFAULT '',reward_cnt INTEGER NOT NULL DEFAULT 0,
 ts_ms INTEGER NOT NULL,UNIQUE(account,game_uid,sign_date));
CREATE TABLE IF NOT EXISTS my_ledger_entry" + LedgerEntryDefinition + @";
CREATE TABLE IF NOT EXISTS my_ledger_day(account TEXT NOT NULL,game_uid TEXT NOT NULL,day TEXT NOT NULL,kind INTEGER NOT NULL,
 primogems INTEGER,mora INTEGER,raw_json TEXT NOT NULL,source TEXT NOT NULL,fetched_at_ms INTEGER NOT NULL,
 PRIMARY KEY(account,game_uid,day));
CREATE TABLE IF NOT EXISTS my_ledger_month(account TEXT NOT NULL,game_uid TEXT NOT NULL,year_month TEXT NOT NULL,
 current_primogems INTEGER,current_mora INTEGER,last_primogems INTEGER,last_mora INTEGER,
 primogem_rate INTEGER,mora_rate INTEGER,raw_json TEXT NOT NULL,source TEXT NOT NULL,fetched_at_ms INTEGER NOT NULL,
 PRIMARY KEY(account,game_uid,year_month));
CREATE TABLE IF NOT EXISTS my_cred_state(account TEXT PRIMARY KEY,state TEXT NOT NULL DEFAULT 'ok',
 detail TEXT NOT NULL DEFAULT '',updated_at_ms INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS my_os_cred_state(account TEXT PRIMARY KEY,state TEXT NOT NULL DEFAULT 'ok',
 detail TEXT NOT NULL DEFAULT '',updated_at_ms INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS my_mora_route_income(
 entry_rowid INTEGER PRIMARY KEY,account TEXT NOT NULL,game_uid TEXT NOT NULL,entry_ts_ms INTEGER NOT NULL,
 amount INTEGER NOT NULL,run_id TEXT,route_id TEXT,route_name TEXT,route_start_ms INTEGER,route_end_ms INTEGER,
 checked_at_ms INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS ix_mora_income_route ON my_mora_route_income(account,run_id,route_id)
 WHERE route_id IS NOT NULL;
CREATE TABLE IF NOT EXISTS my_pull_log(batch_id TEXT PRIMARY KEY,account TEXT NOT NULL,game_uid TEXT NOT NULL,
state TEXT NOT NULL,detail TEXT NOT NULL DEFAULT '',pages INTEGER NOT NULL DEFAULT 0,inserted INTEGER NOT NULL DEFAULT 0,
started_at_ms INTEGER NOT NULL,updated_at_ms INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS my_ledger_cursor(account TEXT NOT NULL,game_uid TEXT NOT NULL,region TEXT NOT NULL,
 year_month TEXT NOT NULL,kind INTEGER NOT NULL,window_start_ms INTEGER NOT NULL,window_end_ms INTEGER NOT NULL,
 page INTEGER NOT NULL,state_json TEXT NOT NULL,generation TEXT NOT NULL DEFAULT '',PRIMARY KEY(account,game_uid,year_month,kind));
CREATE TABLE IF NOT EXISTS my_ledger_stage(generation TEXT NOT NULL,page INTEGER NOT NULL,raw_list TEXT NOT NULL,
 fetched_at_ms INTEGER NOT NULL,PRIMARY KEY(generation,page));
CREATE INDEX IF NOT EXISTS ix_my_pull_account_role_time ON my_pull_log(account,game_uid,started_at_ms DESC);
CREATE TABLE IF NOT EXISTS my_sign_batch(batch_id TEXT PRIMARY KEY,account TEXT NOT NULL,state TEXT NOT NULL,
started_at_ms INTEGER NOT NULL,ended_at_ms INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS my_sign_task(batch_id TEXT NOT NULL,account TEXT NOT NULL,region TEXT NOT NULL,task_id TEXT NOT NULL,
game_uid TEXT NOT NULL DEFAULT '',state TEXT NOT NULL,retcode INTEGER NOT NULL DEFAULT 0,detail TEXT NOT NULL DEFAULT '',
attempts INTEGER NOT NULL DEFAULT 0,duration_ms INTEGER NOT NULL DEFAULT 0,ts_ms INTEGER NOT NULL,
PRIMARY KEY(batch_id,account,region,task_id));
CREATE INDEX IF NOT EXISTS ix_my_sign_task_account ON my_sign_task(account,ts_ms);
CREATE INDEX IF NOT EXISTS ix_my_sign_date ON my_sign_log(account,sign_date);";
            cmd.ExecuteNonQuery();
            EnsureColumn("my_role", "raw_json", "TEXT NOT NULL DEFAULT '{}'");
            EnsureColumn("my_role", "fetched_at_ms", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn("my_ledger_entry", "source_ordinal", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn("my_ledger_entry", "pull_confirmed", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn("my_ledger_entry", "fetched_date", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn("my_ledger_entry", "single_mora", "INTEGER");
            EnsureColumn("my_ledger_entry", "count", "INTEGER");
            EnsureColumn("my_ledger_cursor", "generation", "TEXT NOT NULL DEFAULT ''");
            MigrateLedgerEntryIdentity();
            EnsureColumn("my_ledger_month", "year_month", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn("my_ledger_month", "raw_json", "TEXT NOT NULL DEFAULT '{}'");
            EnsureColumn("my_ledger_month", "source", "TEXT NOT NULL DEFAULT 'ys_ledger/monthInfo'");
            if (!_migrationChecked) { CopyLegacyFacts(); _migrationChecked=true; }
            MigrateLedgerReceiptTimes();
            EnsureDiaryRevisions(_db);
            _connectionRevision++;
        }

        private static void EnsureDiaryRevisions(SqliteConnection db)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS my_diary_revision(account TEXT PRIMARY KEY COLLATE NOCASE, revision INTEGER NOT NULL) WITHOUT ROWID;" +
                "CREATE INDEX IF NOT EXISTS ix_my_entry_role_region ON my_ledger_entry(account COLLATE NOCASE,game_uid,region) WHERE region<>'';";
            cmd.ExecuteNonQuery();
            foreach (string table in new[] { "my_role", "my_ledger_entry", "my_ledger_day" })
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string Bump(string row) => $"INSERT INTO my_diary_revision(account,revision) VALUES({row}.account,1) ON CONFLICT(account) DO UPDATE SET revision=revision+1;";
                string body = operation == "DELETE" ? Bump("OLD") : Bump("NEW");
                if (operation == "UPDATE")
                    body += "INSERT INTO my_diary_revision(account,revision) SELECT OLD.account,1 " +
                        "WHERE OLD.account<>NEW.account COLLATE NOCASE ON CONFLICT(account) DO UPDATE SET revision=revision+1;";
                cmd.CommandText = $"CREATE TRIGGER IF NOT EXISTS {table}_diary_{operation} AFTER {operation} ON {table} BEGIN {body} END;";
                cmd.ExecuteNonQuery();
            }
        }

        private void MigrateLedgerEntryIdentity()
        {
            bool preserveRowIds = !HasColumn("my_ledger_entry", "id");
            using var tx = _db!.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            if (preserveRowIds)
            {
                // Keep existing route and classification references valid.
                cmd.CommandText = "ALTER TABLE my_ledger_entry RENAME TO my_ledger_entry_old;" +
                    "CREATE TABLE my_ledger_entry" + LedgerEntryDefinition + ";" +
                    "INSERT INTO my_ledger_entry(id," + LedgerEntryColumns + ") SELECT rowid," + LedgerEntryColumns +
                    " FROM my_ledger_entry_old; DROP TABLE my_ledger_entry_old;";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "CREATE INDEX IF NOT EXISTS ix_my_entry_account_time ON my_ledger_entry(account,game_uid,ts_ms);" +
                "CREATE INDEX IF NOT EXISTS ix_my_mora_account_day ON my_ledger_entry(account COLLATE NOCASE,ts_ms) WHERE kind=2;" +
                "CREATE TABLE IF NOT EXISTS my_ledger_entry_reconciled AS SELECT id AS original_entry_id," + LedgerEntryColumns +
                ",CAST(0 AS INTEGER) AS reconciled_at_ms,CAST('' AS TEXT) AS generation FROM my_ledger_entry WHERE 0;";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        private void PreserveLegacyTables()
        {
            // t14 草稿月表只有 month(1..12)，不能冒充带年份的新事实；改名冷备再迁移。
            if (HasColumn("my_ledger_month","month") && !HasColumn("my_ledger_month","year_month"))
                Exec("ALTER TABLE my_ledger_month RENAME TO my_ledger_month_legacy;");
            if (HasTable("my_ledger_day") && !HasColumn("my_ledger_day","raw_json"))
                Exec("ALTER TABLE my_ledger_day RENAME TO my_ledger_day_legacy;");
        }
        private void CopyLegacyFacts()
        {
            if (HasTable("my_ledger_month_legacy"))
            {
                EnsureColumn("my_ledger_month","year_month","TEXT NOT NULL DEFAULT ''");
                Exec(@"INSERT OR IGNORE INTO my_ledger_month(account,game_uid,year_month,current_primogems,current_mora,
last_primogems,last_mora,primogem_rate,mora_rate,raw_json,source,fetched_at_ms)
SELECT account,game_uid,'legacy-unknown-year-'||printf('%02d',month),current_primogems,current_mora,
last_primogems,last_mora,primogem_rate,mora_rate,categories,'legacy/my_ledger_month',fetched_at_ms FROM my_ledger_month_legacy;");
            }
            if (HasTable("my_ledger_day_legacy"))
            {
                Exec(@"INSERT OR IGNORE INTO my_ledger_day(account,game_uid,day,kind,primogems,mora,raw_json,source,fetched_at_ms)
SELECT account,game_uid,day,kind,CASE WHEN kind='primogem' THEN amount ELSE NULL END,
CASE WHEN kind='mora' THEN amount ELSE NULL END,'{}','legacy/my_ledger_day',ts_ms FROM my_ledger_day_legacy;");
            }
        }
        private bool HasTable(string table)
        {
            using var cmd=_db!.CreateCommand();cmd.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$n;";
            cmd.Parameters.AddWithValue("$n",table);return Convert.ToInt32(cmd.ExecuteScalar())>0;
        }
        private bool HasColumn(string table,string column)
        {
            if(!HasTable(table))return false;
            using var cmd=_db!.CreateCommand();cmd.CommandText="PRAGMA table_info("+table+");";
            using var reader=cmd.ExecuteReader();while(reader.Read())if(reader.GetString(1).Equals(column,StringComparison.OrdinalIgnoreCase))return true;
            return false;
        }
        private void Exec(string sql){using var cmd=_db!.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();}

        private void EnsureColumn(string table, string column, string ddl)
        {
            bool exists = false;
            using (var cmd = _db!.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(" + table + ");";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) exists = true;
            }
            if (exists) return;
            using var alter = _db.CreateCommand();
            alter.CommandText = "ALTER TABLE " + table + " ADD COLUMN " + column + " " + ddl + ";";
            alter.ExecuteNonQuery();
        }
        internal Task<int> SaveRoleAsync(MiyousheRole role, string raw, long fetchedAt, CancellationToken ct = default)
            => RunAsync(db => WriteRole(db, null, role, raw, fetchedAt), 0, ct);

        internal Task<bool> ReplaceRoleListAsync(string account, string region, List<(MiyousheRole Role, string Raw)> roles,
            long fetchedAt, CancellationToken ct)
            => RunAsync(db =>
            {
                using var tx = db.BeginTransaction();
                using var remove = db.CreateCommand();
                remove.Transaction = tx;
                remove.CommandText = "DELETE FROM my_role WHERE account=$a AND (substr(region,1,3)='os_')=$os;";
                Add(remove, "$a", account);
                Add(remove, "$os", region == "os" ? 1 : 0);
                remove.ExecuteNonQuery();
                foreach (var item in roles) WriteRole(db, tx, item.Role, item.Raw, fetchedAt);
                tx.Commit();
                return true;
            }, false, ct);

        private static int WriteRole(SqliteConnection db, SqliteTransaction? transaction, MiyousheRole role, string raw, long fetchedAt)
        {
                using var cmd = db.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = @"INSERT INTO my_role(account,game_uid,region,nickname,level,raw_json,fetched_at_ms)
VALUES($a,$u,$r,$n,$l,$raw,$at) ON CONFLICT(account,game_uid) DO UPDATE SET region=excluded.region,
nickname=excluded.nickname,level=excluded.level,raw_json=excluded.raw_json,fetched_at_ms=excluded.fetched_at_ms;";
                Add(cmd,"$a",role.Account); Add(cmd,"$u",role.GameUid); Add(cmd,"$r",role.Region);
                Add(cmd,"$n",role.Nickname); Add(cmd,"$l",role.Level); Add(cmd,"$raw",raw); Add(cmd,"$at",fetchedAt);
                return cmd.ExecuteNonQuery();
        }

        internal Task<int> SaveSignAsync(MiyousheSignResult row, CancellationToken ct = default)
            => RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT INTO my_sign_log(account,game_uid,sign_date,state,retcode,message,
reward_name,reward_cnt,ts_ms) VALUES($a,$u,$d,$s,$r,$m,$rn,$rc,$ts)
ON CONFLICT(account,game_uid,sign_date) DO UPDATE SET state=excluded.state,retcode=excluded.retcode,
message=excluded.message,reward_name=excluded.reward_name,reward_cnt=excluded.reward_cnt,ts_ms=excluded.ts_ms
WHERE my_sign_log.state NOT IN ('success','already');";
                Add(cmd,"$a",row.Account); Add(cmd,"$u",row.GameUid); Add(cmd,"$d",row.Date);
                Add(cmd,"$s",row.State); Add(cmd,"$r",row.Retcode); Add(cmd,"$m",row.Message);
                Add(cmd,"$rn",row.RewardName); Add(cmd,"$rc",row.RewardCount); Add(cmd,"$ts",row.TsMs);
                return cmd.ExecuteNonQuery();
            }, 0, ct);

        internal Task<bool> HasSignAsync(string account, string uid, string date, CancellationToken ct = default)
            => RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT EXISTS(SELECT 1 FROM my_sign_log WHERE account=$a AND game_uid=$u
AND sign_date=$d AND state IN('success','already'));";
                Add(cmd,"$a",account); Add(cmd,"$u",uid); Add(cmd,"$d",date);
                return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
            }, false, ct);

        internal Task<MiyousheCredentialState?> GetCredentialStateAsync(string account, CancellationToken ct, string? region = null)
            => RunAsync(db => ReadCredentialState(db, account, region ?? MiyousheService.RegionFor(account)), null, ct);

        private static string CredentialStateTable(string region) => region == "os" ? "my_os_cred_state" : "my_cred_state";

        private static MiyousheCredentialState? ReadCredentialState(SqliteConnection db, string account, string region)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT account,state,detail,updated_at_ms FROM " + CredentialStateTable(region) + " WHERE account=$a;";
            Add(cmd,"$a",account);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetInt64(3)) : null;
        }

        internal Task SetCredentialStateAsync(string account, string state, string detail, long now, CancellationToken ct = default, string? region = null)
            => RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO " + CredentialStateTable(region ?? MiyousheService.RegionFor(account)) + @"(account,state,detail,updated_at_ms) VALUES($a,$s,$d,$at)
ON CONFLICT(account) DO UPDATE SET state=excluded.state,detail=excluded.detail,updated_at_ms=excluded.updated_at_ms;";
                Add(cmd,"$a",account); Add(cmd,"$s",state); Add(cmd,"$d",detail); Add(cmd,"$at",now);
                return cmd.ExecuteNonQuery();
            }, 0, ct);

        internal Task<int> SaveLedgerMonthAsync(MiyousheLedgerMonth row, CancellationToken ct = default)
            => RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT INTO my_ledger_month(account,game_uid,year_month,current_primogems,current_mora,
last_primogems,last_mora,primogem_rate,mora_rate,raw_json,source,fetched_at_ms)
VALUES($a,$u,$ym,$p,$m,$lp,$lm,$pr,$mr,$raw,$src,$at)
ON CONFLICT(account,game_uid,year_month) DO UPDATE SET current_primogems=COALESCE(excluded.current_primogems,my_ledger_month.current_primogems),
current_mora=COALESCE(excluded.current_mora,my_ledger_month.current_mora),last_primogems=COALESCE(excluded.last_primogems,my_ledger_month.last_primogems),
last_mora=COALESCE(excluded.last_mora,my_ledger_month.last_mora),primogem_rate=COALESCE(excluded.primogem_rate,my_ledger_month.primogem_rate),
mora_rate=COALESCE(excluded.mora_rate,my_ledger_month.mora_rate),raw_json=excluded.raw_json,
source=excluded.source,fetched_at_ms=excluded.fetched_at_ms
WHERE excluded.fetched_at_ms >= my_ledger_month.fetched_at_ms;";
                Add(cmd,"$a",row.Account); Add(cmd,"$u",row.GameUid); Add(cmd,"$ym",row.YearMonth);
                Add(cmd,"$p",row.CurrentPrimogems); Add(cmd,"$m",row.CurrentMora); Add(cmd,"$lp",row.LastPrimogems);
                Add(cmd,"$lm",row.LastMora); Add(cmd,"$pr",row.PrimogemRate); Add(cmd,"$mr",row.MoraRate);
                Add(cmd,"$raw",row.RawJson); Add(cmd,"$src",row.Source); Add(cmd,"$at",row.FetchedAtMs);
                return cmd.ExecuteNonQuery();
            }, -1, ct);
        internal Task<int> SaveLedgerFactsAsync(IReadOnlyList<MiyousheLedgerEntry> entries,
            IReadOnlyList<MiyousheLedgerDay> days, CancellationToken ct = default, bool stableOccurrences = false)
            => RunAsync(db =>
            {
                using var tx = db.BeginTransaction();
                int inserted = 0;
                using var confirm = db.CreateCommand();
                confirm.Transaction = tx;
                confirm.CommandText = @"SELECT rowid,pull_confirmed FROM my_ledger_entry
 WHERE account=$a AND game_uid=$u AND region=$r AND year_month=$ym AND kind=$k AND action_id=$ai AND time_text=$tt AND raw_json=$raw
 ORDER BY source_ordinal LIMIT 1 OFFSET $ord;";
                using var mark = db.CreateCommand();
                mark.Transaction = tx;
                mark.CommandText = "UPDATE my_ledger_entry SET pull_confirmed=1 WHERE rowid=$id;";
                mark.Parameters.Add("$id", SqliteType.Integer);
                foreach (var row in entries)
                {
                    if (stableOccurrences)
                    {
                        confirm.Parameters.Clear();
                        Add(confirm, "$a", row.Account); Add(confirm, "$u", row.GameUid);
                        Add(confirm, "$r", row.Region); Add(confirm, "$ym", row.YearMonth);
                        Add(confirm, "$k", row.Kind); Add(confirm, "$ai", row.ActionId);
                        Add(confirm, "$tt", row.TimeText); Add(confirm, "$raw", row.RawJson);
                        Add(confirm, "$ord", row.SourceOrdinal);
                        long? priorId = null;
                        bool confirmed = false;
                        using (var reader = confirm.ExecuteReader())
                            if (reader.Read()) { priorId = reader.GetInt64(0); confirmed = reader.GetBoolean(1); }
                        if (priorId.HasValue)
                        {
                            if (!confirmed)
                            {
                                mark.Parameters["$id"].Value = priorId.Value;
                                mark.ExecuteNonQuery();
                            }
                            continue;
                        }
                    }

                    inserted += InsertLedgerEntry(db, tx, row, stableOccurrences);
                }
                SaveLedgerDays(db, tx, days);
                tx.Commit();
                return inserted;
            }, -1, ct);

        private static int InsertLedgerEntry(SqliteConnection db, SqliteTransaction tx,
            MiyousheLedgerEntry row, bool confirmed)
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = @"INSERT OR IGNORE INTO my_ledger_entry(account,game_uid,region,year_month,kind,
action_id,action,num,single_mora,count,time_text,ts_ms,raw_json,source,fetched_at_ms,fetched_date,source_ordinal,pull_confirmed)
VALUES($a,$u,$r,$ym,$k,$ai,$an,$n,$sm,$cnt,$tt,$ts,$raw,$src,$at,$fd,
 CASE WHEN $stable=0 THEN $ord ELSE COALESCE((SELECT MAX(source_ordinal) FROM my_ledger_entry
 WHERE account=$a AND game_uid=$u AND region=$r AND year_month=$ym AND kind=$k AND action_id=$ai AND time_text=$tt AND raw_json=$raw),-1)+1 END,$stable);";
            Add(cmd,"$a",row.Account); Add(cmd,"$u",row.GameUid); Add(cmd,"$r",row.Region);
            Add(cmd,"$ym",row.YearMonth); Add(cmd,"$k",row.Kind); Add(cmd,"$ai",row.ActionId);
            Add(cmd,"$an",row.Action); Add(cmd,"$n",row.Num); Add(cmd,"$sm",row.SingleMora); Add(cmd,"$cnt",row.Count);
            Add(cmd,"$tt",row.TimeText); Add(cmd,"$ts",row.TsMs);
            Add(cmd,"$raw",row.RawJson); Add(cmd,"$src",row.Source); Add(cmd,"$at",row.FetchedAtMs);
            Add(cmd,"$fd",row.TsMs.HasValue ? LedgerDate(DateTimeOffset.FromUnixTimeMilliseconds(row.TsMs.Value)) : "");
            Add(cmd,"$ord",row.SourceOrdinal); Add(cmd,"$stable",confirmed ? 1 : 0);
            return cmd.ExecuteNonQuery();
        }

        private static void SaveLedgerDays(SqliteConnection db, SqliteTransaction tx,
            IReadOnlyList<MiyousheLedgerDay> days)
        {
            foreach (var row in days)
            {
                using var cmd = db.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO my_ledger_day(account,game_uid,day,kind,primogems,mora,raw_json,source,fetched_at_ms)
VALUES($a,$u,$d,$k,$p,$m,$raw,$src,$at) ON CONFLICT(account,game_uid,day) DO UPDATE SET
kind=CASE WHEN excluded.source='ys_ledger/monthInfo' THEN excluded.kind ELSE my_ledger_day.kind END,
primogems=CASE WHEN excluded.source='ys_ledger/monthInfo' AND my_ledger_day.source<>'ys_ledger/monthInfo' THEN excluded.primogems
 ELSE COALESCE(excluded.primogems,my_ledger_day.primogems) END,
mora=CASE WHEN excluded.source='ys_ledger/monthInfo' AND my_ledger_day.source<>'ys_ledger/monthInfo' THEN excluded.mora
 ELSE COALESCE(excluded.mora,my_ledger_day.mora) END,
raw_json=excluded.raw_json,source=excluded.source,fetched_at_ms=excluded.fetched_at_ms
WHERE my_ledger_day.source<>'ys_ledger/monthInfo' OR
 (excluded.source='ys_ledger/monthInfo' AND excluded.fetched_at_ms>=my_ledger_day.fetched_at_ms);";
                Add(cmd,"$a",row.Account); Add(cmd,"$u",row.GameUid); Add(cmd,"$d",row.Day); Add(cmd,"$k",row.Kind);
                Add(cmd,"$p",row.Primogems); Add(cmd,"$m",row.Mora); Add(cmd,"$raw",row.RawJson);
                Add(cmd,"$src",row.Source); Add(cmd,"$at",row.FetchedAtMs); cmd.ExecuteNonQuery();
            }
        }

        private const string LedgerScopeFilter = "account=$a AND game_uid=$uid AND region=$r AND year_month=$month AND kind=$kind "
            + "AND window_start_ms=$lo AND window_end_ms=$hi";

        private static SqliteCommand LedgerScopeCommand(SqliteConnection db, MiyousheLedgerScope scope)
        {
            var cmd = db.CreateCommand();
            Add(cmd, "$a", scope.Account);
            Add(cmd, "$uid", scope.GameUid);
            Add(cmd, "$r", scope.Region);
            Add(cmd, "$month", scope.YearMonth);
            Add(cmd, "$kind", scope.Kind);
            Add(cmd, "$lo", scope.WindowStartMs);
            Add(cmd, "$hi", scope.WindowEndMs);
            return cmd;
        }

        internal Task<MiyousheLedgerCursor?> LoadLedgerCursorAsync(MiyousheLedgerScope scope, CancellationToken ct)
            => RunAsync<MiyousheLedgerCursor?>(db =>
            {
                using var cmd = LedgerScopeCommand(db, scope);
                cmd.CommandText = "SELECT page,state_json,generation FROM my_ledger_cursor WHERE " + LedgerScopeFilter;
                using var reader = cmd.ExecuteReader();
                return reader.Read() ? new(scope, reader.GetInt32(0), reader.GetString(1), reader.GetString(2)) : null;
            }, null, ct);

        internal Task<IReadOnlyList<string>> ListAccountsAsync(CancellationToken ct = default)
            => RunAsync<IReadOnlyList<string>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account FROM my_role UNION SELECT account FROM my_cred_state UNION SELECT account FROM my_os_cred_state
UNION SELECT account FROM my_sign_log ORDER BY account COLLATE NOCASE;";
                var list = new List<string>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(reader.GetString(0));
                return list;
            }, Array.Empty<string>(), ct);

        internal Task<IReadOnlyList<MiyousheRole>> QueryRolesAsync(string account, CancellationToken ct = default)
            => RunAsync<IReadOnlyList<MiyousheRole>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT account,game_uid,region,nickname,level FROM my_role WHERE account=$a ORDER BY game_uid;";
                Add(cmd,"$a",account); var list = new List<MiyousheRole>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetInt32(4)));
                return list;
            }, Array.Empty<MiyousheRole>(), ct);

        internal Task<IReadOnlyList<MiyousheDiaryIncome>?> QueryDiaryIncomeAsync(string account, string uid,
            DateTimeOffset now, CancellationToken ct = default)
        {
            // 札记日历按北京零点换日。SoulLink 的挂机业务日可能仍显示前一天。
            var chinaOffset = TimeSpan.FromHours(8);
            DateTime day = now.ToOffset(chinaOffset).Date;
            var midnight = new DateTimeOffset(day, chinaOffset);
            var month = new DateTime(day.Year, day.Month, 1);
            string today = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var monthKeys = new[] { "currentMonth", "lastMonth", "twoMonthsAgo" };
            return RunAsync<IReadOnlyList<MiyousheDiaryIncome>?>(db =>
            {
                var dayIncome = ReadDiaryDay(db, account, uid, today, midnight);
                var periods = new List<MiyousheDiaryIncome> { new("today", today, dayIncome.Mora, dayIncome.Primogems) };
                var stored = ReadMonthlySnapshots(db, account, uid, month.AddMonths(1 - monthKeys.Length), month);
                for (var i = 0; i < monthKeys.Length; i++)
                {
                    var income = ResolveMonthlyIncome(month.AddMonths(-i), stored);
                    periods.Add(new(monthKeys[i], income.Month, income.Mora, income.Primogems));
                }
                return periods;
            }, null, ct);
        }

        private static (long? Mora, long? Primogems) ReadDiaryDay(SqliteConnection db, string account, string uid,
            string today, DateTimeOffset midnight)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT day,mora,primogems,raw_json FROM my_ledger_day
                WHERE account=$account COLLATE NOCASE AND game_uid=$uid AND source='ys_ledger/monthInfo'
                    AND day IN ($today,$yesterday) AND fetched_at_ms >= $start AND fetched_at_ms < $end
                ORDER BY fetched_at_ms DESC;
                """;
            Add(cmd, "$account", account);
            Add(cmd, "$uid", uid);
            Add(cmd, "$today", today);
            Add(cmd, "$yesterday", midnight.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Add(cmd, "$start", midnight.ToUnixTimeMilliseconds());
            Add(cmd, "$end", midnight.AddDays(1).ToUnixTimeMilliseconds());
            using var reader = cmd.ExecuteReader();
            long? mora = null;
            long? primogems = null;
            while ((mora == null || primogems == null) && reader.Read())
            {
                if (reader.GetString(0) == today)
                {
                    mora ??= OptLong(reader, 1);
                    primogems ??= OptLong(reader, 2);
                    continue;
                }

                // 午夜后仍记在上一业务日的快照，结构化列是昨日，札记回包中的 current 才是今日。
                try
                {
                    using var snapshot = JsonDocument.Parse(reader.GetString(3));
                    if (snapshot.RootElement.ValueKind != JsonValueKind.Object) continue;
                    mora ??= MiyousheClient.Long(snapshot.RootElement, "current_mora");
                    primogems ??= MiyousheClient.Long(snapshot.RootElement, "current_primogems");
                }
                catch (JsonException) { }
            }
            return (mora, primogems);
        }

        internal async Task<MiyousheArchive> QueryAsync(string account, int limit = 5000, CancellationToken ct = default)
        {
            limit = Math.Clamp(limit, 1, 50000);
            var roles = await QueryRolesAsync(account, ct).ConfigureAwait(false);
            var entries = await RunAsync<IReadOnlyList<MiyousheLedgerEntry>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account,game_uid,region,year_month,kind,action_id,action,num,single_mora,count,time_text,ts_ms,raw_json,source,fetched_at_ms,source_ordinal
FROM my_ledger_entry WHERE account=$a ORDER BY COALESCE(ts_ms,0) DESC,rowid DESC LIMIT $limit;";
                Add(cmd,"$a",account); Add(cmd,"$limit",limit); var list = new List<MiyousheLedgerEntry>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(ReadEntry(reader));
                return list;
            }, Array.Empty<MiyousheLedgerEntry>(), ct).ConfigureAwait(false);
            var days = await RunAsync<IReadOnlyList<MiyousheLedgerDay>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account,game_uid,day,kind,primogems,mora,raw_json,source,fetched_at_ms
FROM my_ledger_day WHERE account=$a ORDER BY day DESC LIMIT $limit;";
                Add(cmd,"$a",account); Add(cmd,"$limit",limit); var list = new List<MiyousheLedgerDay>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetInt32(3),
                    OptLong(reader,4),OptLong(reader,5),reader.GetString(6),reader.GetString(7),reader.GetInt64(8)));
                return list;
            }, Array.Empty<MiyousheLedgerDay>(), ct).ConfigureAwait(false);
            var months = await RunAsync<IReadOnlyList<MiyousheLedgerMonth>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account,game_uid,year_month,current_primogems,current_mora,last_primogems,last_mora,
primogem_rate,mora_rate,raw_json,source,fetched_at_ms FROM my_ledger_month WHERE account=$a ORDER BY year_month DESC;";
                Add(cmd,"$a",account); var list = new List<MiyousheLedgerMonth>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),
                    OptLong(reader,3),OptLong(reader,4),OptLong(reader,5),OptLong(reader,6),OptInt(reader,7),OptInt(reader,8),
                    reader.GetString(9),reader.GetString(10),reader.GetInt64(11)));
                return list;
            }, Array.Empty<MiyousheLedgerMonth>(), ct).ConfigureAwait(false);
            var signs = await RunAsync<IReadOnlyList<MiyousheSignResult>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account,game_uid,sign_date,state,retcode,message,reward_name,reward_cnt,ts_ms
FROM my_sign_log WHERE account=$a ORDER BY ts_ms DESC LIMIT 400;";
                Add(cmd,"$a",account); var list = new List<MiyousheSignResult>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) list.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),
                    reader.GetInt32(4),reader.GetString(5),reader.GetString(6),reader.GetInt32(7),reader.GetInt64(8)));
                return list;
            }, Array.Empty<MiyousheSignResult>(), ct).ConfigureAwait(false);
            var cred = await GetCredentialStateAsync(account,ct).ConfigureAwait(false);
            return new MiyousheArchive(roles,entries,days,months,signs,cred);
        }

        private static MiyousheLedgerEntry ReadEntry(SqliteDataReader r)
            => new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5),r.GetString(6),
                OptLong(r,7),OptLong(r,8),OptInt(r,9),r.GetString(10),OptLong(r,11),r.GetString(12),r.GetString(13),r.GetInt64(14),r.GetInt32(15));
        private static long? OptLong(SqliteDataReader r,int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        private static int? OptInt(SqliteDataReader r,int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

        internal Task<long?> LatestPullStartAsync(string account, string uid, CancellationToken ct)
            => RunAsync<long?>(db =>
            {
                using var cmd = db.CreateCommand();
                // Insertion order still identifies the most recent pull after a backwards clock correction.
                cmd.CommandText = "SELECT started_at_ms FROM my_pull_log WHERE account=$a AND game_uid=$u ORDER BY rowid DESC LIMIT 1;";
                Add(cmd, "$a", account);
                Add(cmd, "$u", uid);
                return cmd.ExecuteScalar() is long start ? start : null;
            }, null, ct);

        internal Task SavePullStatusAsync(MiyoushePullStatus row,CancellationToken ct=default)
            => RunAsync(db =>
            {
                using var cmd=db.CreateCommand();
                cmd.CommandText=@"INSERT INTO my_pull_log(batch_id,account,game_uid,state,detail,pages,inserted,started_at_ms,updated_at_ms)
VALUES($id,$a,$u,$s,$d,$p,$i,$st,$at) ON CONFLICT(batch_id) DO UPDATE SET state=excluded.state,detail=excluded.detail,
pages=excluded.pages,inserted=excluded.inserted,updated_at_ms=excluded.updated_at_ms;";
                Add(cmd,"$id",row.BatchId); Add(cmd,"$a",row.Account); Add(cmd,"$u",row.GameUid);
                Add(cmd,"$s",row.State); Add(cmd,"$d",row.Detail); Add(cmd,"$p",row.Pages); Add(cmd,"$i",row.Inserted);
                Add(cmd,"$st",row.StartedAtMs); Add(cmd,"$at",row.UpdatedAtMs); return cmd.ExecuteNonQuery();
            },0,ct);

        internal Task<int> SaveBatchAsync(MiyousheBatch row, CancellationToken ct = default)
            => RunAsync(db => UpsertSignBatch(db, null, row), 0, ct);

        internal Task<bool> CompleteSignBatchAsync(MiyousheBatch batch, IReadOnlyList<MiyousheTaskExecution> results)
            => RunAsync(db =>
            {
                using var transaction = db.BeginTransaction();
                foreach (var row in results) UpsertSignTask(db, transaction, row);
                UpsertSignBatch(db, transaction, batch);
                transaction.Commit();
                return true;
            }, false, CancellationToken.None);

        private static int UpsertSignBatch(SqliteConnection db, SqliteTransaction? transaction, MiyousheBatch row)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO my_sign_batch(batch_id, account, state, started_at_ms, ended_at_ms)
                VALUES($id, $account, $state, $start, $end)
                ON CONFLICT(batch_id) DO UPDATE SET state=excluded.state, ended_at_ms=excluded.ended_at_ms;
                """;
            Add(cmd, "$id", row.BatchId);
            Add(cmd, "$account", row.Account);
            Add(cmd, "$state", row.State);
            Add(cmd, "$start", row.StartedAtMs);
            Add(cmd, "$end", row.EndedAtMs);
            return cmd.ExecuteNonQuery();
        }

        private static void UpsertSignTask(SqliteConnection db, SqliteTransaction transaction, MiyousheTaskExecution row)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO my_sign_task(batch_id, account, region, task_id, game_uid, state, retcode, detail, attempts, duration_ms, ts_ms)
                VALUES($batch, $account, $region, $task, $uid, $state, $code, $detail, $attempts, $duration, $time)
                ON CONFLICT(batch_id, account, region, task_id) DO UPDATE SET game_uid=excluded.game_uid,
                    state=excluded.state, retcode=excluded.retcode, detail=excluded.detail, attempts=excluded.attempts,
                    duration_ms=excluded.duration_ms, ts_ms=excluded.ts_ms;
                """;
            Add(cmd, "$batch", row.BatchId);
            Add(cmd, "$account", row.Account);
            Add(cmd, "$region", row.Region);
            Add(cmd, "$task", row.TaskId);
            Add(cmd, "$uid", row.GameUid);
            Add(cmd, "$state", row.State);
            Add(cmd, "$code", row.Retcode);
            Add(cmd, "$detail", row.Detail);
            Add(cmd, "$attempts", row.Attempts);
            Add(cmd, "$duration", row.DurationMs);
            Add(cmd, "$time", row.TsMs);
            cmd.ExecuteNonQuery();
        }

        internal Task<IReadOnlyList<MiyousheTaskExecution>> QueryTasksAsync(string account, int limit = 1000,
            CancellationToken ct = default, string? region = null, string? batchId = null)
            => RunAsync<IReadOnlyList<MiyousheTaskExecution>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT batch_id, account, region, task_id, game_uid, state, retcode, detail, attempts, duration_ms, ts_ms
                    FROM my_sign_task WHERE account=$account COLLATE NOCASE AND ($region IS NULL OR region=$region)
                      AND ($batch IS NULL OR batch_id=$batch)
                    ORDER BY ts_ms DESC, rowid DESC LIMIT $limit;
                    """;
                Add(cmd, "$account", account);
                Add(cmd, "$region", region);
                Add(cmd, "$batch", batchId);
                Add(cmd, "$limit", Math.Clamp(limit, 1, 10000));
                var list = new List<MiyousheTaskExecution>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetString(7),
                        reader.GetInt32(8), reader.GetInt64(9), reader.GetInt64(10)));
                return list;
            }, Array.Empty<MiyousheTaskExecution>(), ct);

        internal Task<bool> HasTaskSuccessAsync(string account,string taskId,string day,CancellationToken ct=default)
            => RunAsync(db=>{using var cmd=db.CreateCommand();cmd.CommandText=@"SELECT EXISTS(SELECT 1 FROM my_sign_task
WHERE account=$a AND task_id=$t AND ts_ms>=$start AND ts_ms<$end AND state IN('success','already'));";
            Add(cmd,"$a",account);Add(cmd,"$t",taskId);
            long start=DateTimeOffset.Parse(day+"T00:00:00").ToUnixTimeMilliseconds();Add(cmd,"$start",start);Add(cmd,"$end",start+86400000);
            return Convert.ToInt32(cmd.ExecuteScalar())==1;},false,ct);

        private static void Add(SqliteCommand cmd, string name, object? value)
            => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
