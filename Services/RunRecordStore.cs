using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services
{
    /// <summary>原始日志行：事实源，不含业务筛选/聚合；raw_truncated 明示是否被限长。</summary>
    public sealed record RawEvent
    {
        public string RawId { get; set; } = "";
        public string Account { get; set; } = "";
        public string SrcFile { get; set; } = "";
        public long ChunkOffset { get; set; }
        public int LineOffset { get; set; }
        public long LineNo { get; set; }
        public long? TsMs { get; set; }
        public string Level { get; set; } = "";
        public string Logger { get; set; } = "";
        public string RawText { get; set; } = "";
        public int RawChars { get; set; }
        public bool RawTruncated { get; set; }
        public string Anchor { get; set; } = "";
        public long CollectedAtMs { get; set; }
        public string ContentHash { get; set; } = "";
        public int Occurrence { get; set; }
        public string SourceDay { get; set; } = "";
        public long ByteOffset { get; set; }
        public int ByteLength { get; set; }
        public long FileSizeAtCollection { get; set; }
        public long FileWriteAtCollectionTicks { get; set; }
    }

    /// <summary>配置组运行记录。RunId 由 <see cref="RunRecordStore.MakeRunId"/> 生成。</summary>
    public sealed record RunRecord
    {
        public string RunId { get; set; } = "";
        public string Account { get; set; } = "";
        public string GroupName { get; set; } = "";
        public long StartAtMs { get; set; }
        public long? EndAtMs { get; set; }
        public long DurMs { get; set; }
        public string State { get; set; } = "Running";
        public int ScriptCount { get; set; }
        public long Exp { get; set; }
        public long Mora { get; set; }
        public int Picks { get; set; }
        public string SrcFileStart { get; set; } = "";
        public string SrcFileEnd { get; set; } = "";
        public string StartDay { get; set; } = "";
        public string EndDay { get; set; } = "";
        public bool IsCrossDay { get; set; }
        public bool IsBackfilled { get; set; }
        /// <summary>t6：计划路线数（只有数量没有名字的锚点落这里）。</summary>
        public int PlannedRoutes { get; set; }
        /// <summary>t6：跨天换文件分段标记（两段都置 1）。</summary>
        public bool DaySplit { get; set; }
        /// <summary>t6：拾取守恒差异（unattributed 数，不为 0 时也在 detail 注明）。</summary>
        public int PickUnattributed { get; set; }

        // ── 轮次（2026-11-26 用户要求：「有轮次要记录轮次，没轮次只记录配置组启动次数」）──
        //   锄地类日志会写 `[第 N/M 轮 房主名]` / `[多世界] 第 N/M 轮，房主: "X"`，
        //   一次配置组启动内部可能循环多轮（用户明确：仍算「1 次运行」，只是带上轮次信息）。
        //   好感/CD采集等无轮次锚点的组，三个字段保持 0/空，界面按「启动次数」展示。
        /// <summary>第几轮（N）；0 = 该组无轮次概念。</summary>
        public int RoundIndex { get; set; }
        /// <summary>共几轮（M）；0 = 该组无轮次概念。</summary>
        public int RoundTotal { get; set; }
        /// <summary>本轮房主名（锄地多世界）；空 = 无。</summary>
        public string RoundHost { get; set; } = "";
        /// <summary>本 run 内实际完成的轮次数（同一启动内可跑多轮）。</summary>
        public int RoundCount { get; set; }

        /// <summary>本次运行的狗粮经验，优先使用脚本明确结算。</summary>
        public long DogfoodExp { get; set; }
        internal DogfoodGainState DogfoodGains { get; set; }
        internal long ArtifactExp => (DogfoodGains & DogfoodGainState.ExpSettled) != 0 || DogfoodExp > 0 ? DogfoodExp : Exp;
        /// <summary>本次运行的狗粮摩拉。</summary>
        public long DogfoodMora { get; set; }

        public string Detail { get; set; } = "";
    }

    /// <summary>脚本或其中的路线。PickDetail 为 {"物品":次数} JSON。</summary>
    public sealed record RouteRecord
    {
        public string RouteId { get; set; } = "";
        public string RunId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ParentRouteId { get; set; }
        public long StartAtMs { get; set; }
        public long? EndAtMs { get; set; }
        public long DurMs { get; set; }
        public string State { get; set; } = "Running";
        public string OutcomeDetail { get; set; } = "";
        public int PickCount { get; set; }
        public string PickDetail { get; set; } = "{}";
        public string SrcFile { get; set; } = "";
        /// <summary>t6：picked 计数（=PickCount，语义不变）。</summary>
        public int Picked { get; set; }
        /// <summary>t6：识别到物品但跳过（识别到"X"，不交互）次数。</summary>
        public int Skipped { get; set; }
        /// <summary>t6：无有效结果（没拾到）次数。</summary>
        public int NoTarget { get; set; }
    }

    /// <summary>路线/配置组内的错误。ContentHash 留空时由存储层确定性地计算。</summary>
    public sealed record ErrorRecord
    {
        internal string Account { get; init; } = "";
        public long ErrId { get; set; }
        public string RunId { get; set; } = "";
        public string? RouteId { get; set; }
        public long TsMs { get; set; }
        public string Level { get; set; } = "ERR";
        public string ExceptionType { get; set; } = "";
        public string Message { get; set; } = "";
        internal string Kind { get; init; } = "";
        internal string AutomaticFeedbackKind { get; init; } = "";
        internal string[] RequiredRoles { get; init; } = Array.Empty<string>();
        public string Detail { get; set; } = "";
        public string Source { get; set; } = "";
        public string ContentHash { get; set; } = "";
        public string SrcFile { get; set; } = "";
    }

    /// <summary>t6：拾取事件投影（三类：picked/no_target/skipped，item 原话照抄）。</summary>
    public sealed record PickEvent
    {
        public string RunId { get; set; } = "";
        public string? RouteId { get; set; }
        /// <summary>picked / no_target / skipped。</summary>
        public string Kind { get; set; } = "";
        public string Item { get; set; } = "";
        public long TsMs { get; set; }
        public long LineNo { get; set; }
        public int LineOffset { get; set; }
        public string SrcFile { get; set; } = "";
        /// <summary>
        /// t35：chunk 序号（与 raw_event 的 ChunkOffset 同语义：per user+file 递增）。
        /// ★ LineNo 是 chunk 内偏移，跨 chunk 会重复；缺这一维时唯一索引会把
        /// 「同 ts+同 chunk 内偏移+同 kind」的两条静默吃掉（INSERT OR IGNORE）。
        /// </summary>
        public long ChunkOffset { get; set; }
    }

    /// <summary>t6：BGI 状态时段（三态 running/idle/not_running，只在切换时开/闭段）。</summary>
    public sealed record StateSpan
    {
        public long SpanId { get; set; }
        public string Account { get; set; } = "";
        public string State { get; set; } = "";
        public long StartAtMs { get; set; }
        public long? EndAtMs { get; set; }
        public long DurMs { get; set; }
        public string SrcFile { get; set; } = "";
        /// <summary>t10：段是否仍在进行（end_at_ms IS NULL）。</summary>
        public bool IsOngoing { get; set; }
        /// <summary>
        /// t10：可直接展示的时长——已结束段 = DurMs；进行中段 = now - start（自动算，
        /// 用户原话「不要让用户去猜」：调用方零减法）。
        /// </summary>
        public long DurMsSoFar { get; set; }
    }

    /// <summary>幂等结束配置组；已结束的行不会被重扫覆盖。</summary>
    public sealed record RunClose
    {
        internal string LiveAccount { get; init; } = "";
        internal string GroupName { get; init; } = "";
        public string RunId { get; set; } = "";
        public long EndAtMs { get; set; }
        public string State { get; set; } = "Finished";
        public string Detail { get; set; } = "";
        public string SrcFileEnd { get; set; } = "";
        public string EndDay { get; set; } = "";
        public bool IsCrossDay { get; set; }
        public bool IsBackfilled { get; set; }
        /// <summary>t6：跨天换文件分段（两段都置 1）。</summary>
        public bool DaySplit { get; set; }
        /// <summary>t6：拾取守恒差异。</summary>
        public int PickUnattributed { get; set; }
        /// <summary>t6：计划路线数（数量型锚点落 run）。</summary>
        public int PlannedRoutes { get; set; }
        /// <summary>轮次（关闭时落最终值；0 = 该组无轮次概念）。</summary>
        public int RoundIndex { get; set; }
        public int RoundTotal { get; set; }
        public string RoundHost { get; set; } = "";
        public int RoundCount { get; set; }
        /// <summary>狗粮收益（关闭时落最终值；0 = 该组无此数据）。</summary>
        public long DogfoodExp { get; set; }
        public long DogfoodMora { get; set; }
        internal bool DogfoodExpSettled { get; init; }
        internal bool DogfoodMoraSettled { get; init; }
        internal bool DogfoodFullyObserved { get; init; }
        public long Exp { get; set; }
        public long Mora { get; set; }
        public int Picks { get; set; }
    }

    [Flags]
    internal enum DogfoodGainState { Reviewed = 1, ExpSettled = 2, MoraSettled = 4 }

    internal readonly record struct DogfoodRunSettlement(string RunId, long EndAtMs, long? Exp, long? Mora)
    {
        internal DogfoodGainState State => DogfoodGainState.Reviewed |
            (Exp.HasValue ? DogfoodGainState.ExpSettled : 0) | (Mora.HasValue ? DogfoodGainState.MoraSettled : 0);
    }

    /// <summary>幂等结束路线，同时保存最终拾取快照。</summary>
    public sealed record RouteClose
    {
        public string RouteId { get; set; } = "";
        public long EndAtMs { get; set; }
        public long DurMs { get; set; }
        public string State { get; set; } = "Finished";
        public string OutcomeDetail { get; set; } = "";
        public int PickCount { get; set; }
        public string PickDetail { get; set; } = "{}";
        /// <summary>t6：三类计数（picked=PickCount 语义不变）。</summary>
        public int Picked { get; set; }
        public int Skipped { get; set; }
        public int NoTarget { get; set; }
    }

    /// <summary>按配置组聚合的运行统计。</summary>
    public sealed record RunGroupSummary
    {
        public string Group { get; set; } = "";
        public int Runs { get; set; }
        public int Failures { get; set; }
        public long AvgExp { get; set; }
        public long AvgMora { get; set; }
        public long TotalExp { get; set; }
        public long TotalMora { get; set; }
        public long TotalPicks { get; set; }
        public long TotalDurMs { get; set; }
        public long? LastEndAtMs { get; set; }
    }

    /// <summary>
    /// 运行记录 SQLite 存储。公共方法均不在调用线程执行文件 IO。
    /// 一个专用后台线程串行执行写入和查询；调用方只入队或 await 查询结果。
    /// 数据库位于 AppIdentity.DataDir/run-db/run.db，更新包不包含该目录。
    /// 集成（Feed、TickHub 和留存设置）由后续任务负责。
    /// </summary>
    public static partial class RunRecordStore
    {
        internal sealed record MoraRevision(long Connection, long Revision);

        internal static Task<Dictionary<string, MoraRevision>?> ReadMoraRevisionsAsync(IReadOnlyList<string> accounts)
            => Core.Value.EnqueueQuery<Dictionary<string, MoraRevision>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT revision FROM run_mora_revision WHERE account=$account;";
                var account = cmd.Parameters.AddWithValue("$account", "");
                var result = new Dictionary<string, MoraRevision>(StringComparer.Ordinal);
                foreach (string user in accounts)
                {
                    account.Value = user;
                    result[user] = new(Core.Value.ConnectionRevision, cmd.ExecuteScalar() is long revision ? revision : 0);
                }
                return result;
            }, null, default);
        private const char KeySeparator = '\u001f';
        private static Lazy<RunRecordStoreCore> Core = CreateDefaultCore();
        [ThreadStatic] private static IngestBatch? _ingestCapture;
        [ThreadStatic] private static List<Action>? _ingestAfterCommit;
        [ThreadStatic] private static string? _moraIngestAccount;

        internal readonly record struct IngestCheckpoint(string Identity, string Fingerprint, long Offset, long Length,
            long WriteTicks, string OpenRunId = "", string OpenState = "");

        internal sealed class IngestBatch(string? account)
        {
            internal readonly List<Action<SqliteConnection>> Writes = new();
            internal readonly List<Action> Notifications = new();
            internal string? Account { get; } = account;
        }

        internal static IngestBatch CaptureIngest(Action collect, string? account = null)
        {
            var previous = _ingestCapture;
            var batch = new IngestBatch(account);
            _ingestCapture = batch;
            try { collect(); }
            finally { _ingestCapture = previous; }
            return batch;
        }

        internal static Task<bool> CommitIngestAsync(string account, string path, IngestCheckpoint checkpoint, IngestBatch batch)
        {
            string source = Path.GetFullPath(path);
            return Core.Value.EnqueueQuery(db =>
            {
                using var tx = db.BeginTransaction();
                var notifications = new List<Action>(batch.Notifications);
                _ingestAfterCommit = notifications;
                try
                {
                    // The parser writes one recording account per transaction. Record a single
                    // committed revision for this batch rather than touching the same index per row.
                    long before = 0;
                    if (batch.Account is { Length: > 0 } actor && batch.Writes.Count > 0)
                    {
                        _moraIngestAccount = actor;
                        using var enter = db.CreateCommand();
                        enter.CommandText = "INSERT INTO run_mora_ingest(active) VALUES(1);";
                        enter.ExecuteNonQuery();
                        before = CountChangedRows(db);
                    }
                    foreach (var write in batch.Writes) write(db);
                    if (_moraIngestAccount is { } revised)
                    {
                        if (CountChangedRows(db) != before) ReviseMoraAccounts(db, tx, [revised]);
                        using var exit = db.CreateCommand();
                        exit.CommandText = "DELETE FROM run_mora_ingest;";
                        exit.ExecuteNonQuery();
                    }
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO bgi_ingest_progress(account,source_path,identity,fingerprint,byte_offset,file_length,write_ticks,open_run_id,open_state)
                        VALUES($account,$path,$identity,$fingerprint,$offset,$length,$write,$run,$state)
                        ON CONFLICT(account,source_path) DO UPDATE SET identity=excluded.identity,
                            fingerprint=excluded.fingerprint,byte_offset=excluded.byte_offset,
                            file_length=excluded.file_length,write_ticks=excluded.write_ticks,
                            open_run_id=excluded.open_run_id,open_state=excluded.open_state;
                        """;
                    Add(cmd, "$account", account); Add(cmd, "$path", source);
                    Add(cmd, "$identity", checkpoint.Identity); Add(cmd, "$fingerprint", checkpoint.Fingerprint);
                    Add(cmd, "$offset", checkpoint.Offset); Add(cmd, "$length", checkpoint.Length);
                    Add(cmd, "$write", checkpoint.WriteTicks);
                    Add(cmd, "$run", checkpoint.OpenRunId); Add(cmd, "$state", checkpoint.OpenState);
                    cmd.ExecuteNonQuery();
                    tx.Commit();
                }
                finally
                {
                    _moraIngestAccount = null;
                    _ingestAfterCommit = null;
                }
                foreach (var notify in notifications)
                    try { notify(); } catch { }
                return true;
            }, false, default);
        }

        // This short read only runs on first access to a file. Normal writes stay on the existing writer queue.
        internal static IngestCheckpoint? ReadIngestCheckpoint(string account, string path)
        {
            string database = Core.Value.DatabasePath;
            if (!File.Exists(database)) return null;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            // File ingestion runs in the background. Let the writer repair an old checkpoint
            // before restoring its snapshot, or the next write could reintroduce old pickup totals.
            if (Convert.ToInt32(cmd.ExecuteScalar()) < BgiPickArchiveRepair.SchemaVersion)
                Core.Value.FlushAsync(default).GetAwaiter().GetResult();
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('bgi_ingest_progress');";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return null;
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('bgi_ingest_progress') WHERE name IN ('open_run_id','open_state');";
            bool hasOpenState = Convert.ToInt64(cmd.ExecuteScalar()) == 2;
            const string openStateProjection = """
                ,open_run_id,CASE WHEN open_run_id='' OR EXISTS (SELECT 1 FROM run WHERE run_id=open_run_id AND end_at_ms IS NULL)
                    THEN open_state ELSE '' END
                """;
            cmd.CommandText = "SELECT identity,fingerprint,byte_offset,file_length,write_ticks" +
                (hasOpenState ? openStateProjection : ", '', ''") +
                " FROM bgi_ingest_progress WHERE account=$account AND source_path=$path;";
            Add(cmd, "$account", account); Add(cmd, "$path", Path.GetFullPath(path));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6)) : null;
        }

        private static void AfterIngestCommit(Action notify)
        {
            var notifications = _ingestAfterCommit ?? _ingestCapture?.Notifications;
            if (notifications == null) notify();
            else notifications.Add(notify);
        }

        private static Lazy<RunRecordStoreCore> CreateDefaultCore() => new(
            () => new RunRecordStoreCore(() => Path.Combine(AppIdentity.DataDir, "run-db", "run.db")),
            LazyThreadSafetyMode.ExecutionAndPublication);

        internal static Task ShutdownAsync() => Core.IsValueCreated ? Core.Value.ShutdownAsync() : Task.CompletedTask;

#if RUN_DB_TEST
        // 仅临时验证工程定义 RUN_DB_TEST；产品构建不包含此入口。
        internal static async Task UseIsolatedForTest(string path, Action<string,Exception?> sink)
        {
            if (Core.IsValueCreated) await Core.Value.ShutdownAsync().ConfigureAwait(false);
            DiagnosticSink = sink;
            Core = new(() => new RunRecordStoreCore(() => path), LazyThreadSafetyMode.ExecutionAndPublication);
        }
#endif

        /// <summary>诊断/测试回调。默认在后台线程写 App.AppendErrorLog。</summary>
        public static Action<string, Exception?>? DiagnosticSink { get; set; }

        /// <summary>false 表示已经降级，待 <see cref="RetryDatabase"/> 后重试。</summary>
        public static bool IsHealthy => Core.Value.IsHealthy;

        /// <summary>目标路径；仅供诊断，IO 仍只在后台线程执行。</summary>
        public static string DatabasePath => Path.Combine(AppIdentity.DataDir, "run-db", "run.db");

        public static string MakeRunId(string account, string groupName, long startAtMs)
            => string.Join(KeySeparator, account ?? "", groupName ?? "",
                startAtMs.ToString(CultureInfo.InvariantCulture));

        public static string MakeRouteId(string runId, string kind, string name, long startAtMs)
            => string.Join(KeySeparator, runId ?? "", kind ?? "", name ?? "",
                startAtMs.ToString(CultureInfo.InvariantCulture));

        public static string MakeErrorContentHash(long tsMs, string? level, string? detail)
        {
            string text = tsMs.ToString(CultureInfo.InvariantCulture) + "|" + (level ?? "") + "|" + (detail ?? "");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
        }

        public static void AddRun(RunRecord row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RunId)
                || string.IsNullOrWhiteSpace(row.Account) || string.IsNullOrWhiteSpace(row.GroupName)
                || row.StartAtMs < 0) return;
            var copy = row with
            {
                State = string.IsNullOrWhiteSpace(row.State) ? "Running" : row.State.Trim(),
                StartDay = string.IsNullOrWhiteSpace(row.StartDay) ? DayOf(row.StartAtMs) : row.StartDay,
                EndDay = row.EndAtMs.HasValue && string.IsNullOrWhiteSpace(row.EndDay)
                    ? DayOf(row.EndAtMs.Value) : row.EndDay ?? "",
                DurMs = row.EndAtMs.HasValue
                    ? Math.Max(0, row.EndAtMs.Value - row.StartAtMs) : Math.Max(0, row.DurMs)
            };
            Core.Value.EnqueueWrite(db => WriteRun(db, copy));
        }


        /// <summary>
        /// ★ t55：等待后台写队列排空（最多 timeout）。
        ///
        /// 用途：历史回填按 4MB 分块喂数据，块与块之间必须等写队列消化完 ——
        /// 否则 pick_event 的 run_id 外键会因 run 还没写进去而失败（实测 SqliteException 19）。
        /// 正常 UI/实时路径**不要**调这个（会阻塞）；只给「回填」这种可控批处理用。
        /// </summary>
        public static bool WaitForWritesDrain(TimeSpan timeout)
        {
            try { return Core.Value.WaitForWritesDrain(timeout); } catch { return false; }
        }

        /// <summary>
        /// ★ t63：当前写队列积压条数。用于**非阻塞背压** ——
        /// 回填/批量导入时用它判断「该让出了没」，而不是 Task.Wait 阻塞线程。
        /// 0 表示没有积压（或是降级状态，此时一并当作 0，由 IsHealthy 单独判断）。
        /// </summary>
        public static int PendingWriteCount
        {
            get { try { return Core.Value.PendingWriteCount; } catch { return 0; } }
        }


        /// <summary>
        /// ★ t68：查某账号在指定日期（yyyy-MM-dd，本地时间）有多少条 run 记录。
        ///
        /// 用途：回填前置检查「数据库是否缺失」—— 用户明确要求回填必须有依据：
        ///   「需要日志存在且数据库缺失」。
        /// 只有日志、没有库记录时才回填，不是无脑重复扫描。
        ///
        /// 与 QueryRunsAsync 的区别：这个只 COUNT(*)，不拉数据，开销极小；
        /// 而且是**同步**的（回填扫描在 ServiceTick 里，异步反而不方便）。
        /// </summary>
        public static Task<int> CountRunsOnDayAsync(string account, string day, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(day))
                return Task.FromResult(0);
            try { return Core.Value.CountRunsOnDayAsync(account, day, ct); }
            catch { return Task.FromResult(0); }
        }

        public static void AddRoute(RouteRecord row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RouteId) || string.IsNullOrWhiteSpace(row.RunId)
                || string.IsNullOrWhiteSpace(row.Kind) || string.IsNullOrWhiteSpace(row.Name)
                || row.StartAtMs < 0) return;
            var copy = row with { State = string.IsNullOrWhiteSpace(row.State) ? "Running" : row.State.Trim() };
            Core.Value.EnqueueWrite(db => WriteRoute(db, copy));
        }

        internal static event Action<ErrorRecord>? LiveErrorRecorded;
        internal static event Action<RunClose>? LiveRunClosed;
        // Wakes readers after persistence. Match the candidate to a current dispatch before acting on it.
        internal static event Action<string>? LiveCoopProhibitionRecorded;
        internal static event Action<string, long>? LiveCoopHostSeatChanged;
        internal sealed record FeedbackLogMatch(string Account, string File, long TsMs, string Message, string Kind);
        internal static event Action<FeedbackLogMatch>? LiveFeedbackLogMatched;

        internal static void NotifyFeedbackLogMatch(FeedbackLogMatch match) =>
            AfterIngestCommit(() => LiveFeedbackLogMatched?.Invoke(match));

        internal sealed record FeedbackCount(string Developer, string Rule, long Count);
        internal sealed record FeedbackBatch(long Sequence, FeedbackCount[] Counts);

        internal static void QueueFeedback(string endpoint, Guid eventId, string developer, string rule, long queuedAt)
        {
            Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT OR IGNORE INTO feedback_outbox(endpoint,event_id,developer,rule,queued_at)
                    VALUES($endpoint,$event,$developer,$rule,$time);";
                Add(cmd, "$endpoint", endpoint); Add(cmd, "$event", eventId.ToString("N"));
                Add(cmd, "$developer", developer); Add(cmd, "$rule", rule); Add(cmd, "$time", queuedAt);
                cmd.ExecuteNonQuery();
            });
        }

        internal static Task<FeedbackBatch?> TakeFeedbackBatchAsync(string endpoint, long now)
            => Core.Value.EnqueueQuery<FeedbackBatch?>(db =>
            {
                const long hour = 3_600_000L;
                using var tx = db.BeginTransaction();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                Add(cmd, "$endpoint", endpoint);
                cmd.CommandText = @"SELECT MIN(queued_at),COALESCE(MAX(sequence),0)
                    FROM feedback_outbox WHERE endpoint=$endpoint;";
                long oldest, inFlight;
                using (var reader = cmd.ExecuteReader())
                {
                    if (!reader.Read() || reader.IsDBNull(0)) return null;
                    oldest = reader.GetInt64(0);
                    inFlight = reader.GetInt64(1);
                }
                cmd.CommandText = "SELECT sequence,last_attempt FROM feedback_batch_state WHERE endpoint=$endpoint;";
                long sequence = 0, lastAttempt = 0;
                using (var reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        sequence = reader.GetInt64(0);
                        lastAttempt = reader.GetInt64(1);
                    }
                }
                if (now - (lastAttempt > 0 ? lastAttempt : oldest) < hour) return null;
                if (inFlight == 0)
                {
                    inFlight = sequence + 1;
                    Add(cmd, "$sequence", inFlight);
                    cmd.CommandText = "UPDATE feedback_outbox SET sequence=$sequence WHERE endpoint=$endpoint AND sequence=0;";
                    cmd.ExecuteNonQuery();
                }
                else Add(cmd, "$sequence", inFlight);
                Add(cmd, "$now", now);
                cmd.CommandText = @"INSERT INTO feedback_batch_state(endpoint,sequence,last_attempt) VALUES($endpoint,$sequence,$now)
                    ON CONFLICT(endpoint) DO UPDATE SET sequence=excluded.sequence,last_attempt=excluded.last_attempt;";
                cmd.ExecuteNonQuery();
                cmd.CommandText = @"SELECT developer,rule,COUNT(*) FROM feedback_outbox WHERE endpoint=$endpoint AND sequence=$sequence
                    GROUP BY developer,rule ORDER BY developer,rule;";
                var counts = new List<FeedbackCount>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) counts.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
                tx.Commit();
                return new FeedbackBatch(inFlight, counts.ToArray());
            }, null, default);

        internal static void CompleteFeedbackBatch(string endpoint, long sequence, long lastSequence, bool accepted)
        {
            if (!accepted && (lastSequence <= sequence || lastSequence == long.MaxValue)) return;
            Core.Value.EnqueueWrite(db =>
            {
                using var tx = db.BeginTransaction();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                Add(cmd, "$endpoint", endpoint); Add(cmd, "$sequence", sequence);
                if (accepted)
                    cmd.CommandText = "DELETE FROM feedback_outbox WHERE endpoint=$endpoint AND sequence=$sequence;";
                else
                {
                    Add(cmd, "$next", lastSequence + 1);
                    cmd.CommandText = @"UPDATE feedback_outbox SET sequence=$next WHERE endpoint=$endpoint AND sequence=$sequence;
                        UPDATE feedback_batch_state SET sequence=$next WHERE endpoint=$endpoint AND sequence=$sequence;";
                }
                cmd.ExecuteNonQuery();
                tx.Commit();
            });
        }

        internal static void NotifyUnscopedFeedbackError(string account, string file, long ts, string message, string detail,
            string rule)
        {
            var error = new ErrorRecord
            {
                RunId = account + "\n" + file,
                Account = account,
                TsMs = ts,
                Message = message,
                Kind = BgiLogParser.ErrorKind(message, detail),
                AutomaticFeedbackKind = rule,
                ContentHash = MakeErrorContentHash(ts, "ERR", detail),
            };
            AfterIngestCommit(() => LiveErrorRecorded?.Invoke(error));
        }

        public static void AddError(ErrorRecord row, bool live = false)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RunId) || row.TsMs < 0) return;
            string level = string.IsNullOrWhiteSpace(row.Level) ? "ERR" : row.Level.Trim();
            string message = row.Message ?? "";
            var copy = row with
            {
                Level = level,
                Kind = BgiLogParser.ErrorKind(message, row.Detail),
                Message = message.Length <= 500 ? message : message[..500],
                ContentHash = string.IsNullOrWhiteSpace(row.ContentHash)
                    ? MakeErrorContentHash(row.TsMs, level, row.Detail) : row.ContentHash.Trim()
            };
            Core.Value.EnqueueWrite(db =>
            {
                if (WriteError(db, copy) && live) AfterIngestCommit(() => LiveErrorRecorded?.Invoke(copy));
            });
        }

        /// <summary>原始行入队。只追加/幂等，不做“有效性”筛选；IO 仅后台线程执行。</summary>
        public static void AddRawEvents(IReadOnlyList<RawEvent> rows) => AddCollectedRawEvents(rows, false);

        internal static void AddCollectedRawEvents(IReadOnlyList<RawEvent> rows, bool notifyLiveCoop)
        {
            if (rows == null || rows.Count == 0) return;
            var copy = rows.Where(r => r != null && !string.IsNullOrWhiteSpace(r.RawId)
                && !string.IsNullOrWhiteSpace(r.Account)).Select(r => r with { }).ToArray();
            if (copy.Length == 0) return;
            Core.Value.EnqueueWrite(db => WriteRawEvents(db, copy, notifyLiveCoop));
        }

        /// <summary>事实查询：按账号、文件、时间范围取原始行；不做业务筛选。</summary>
        public static Task<IReadOnlyList<RawEvent>> QueryRawEventsAsync(string account,
            string? srcFile = null, int limit = 5000, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account)) return Task.FromResult<IReadOnlyList<RawEvent>>(Array.Empty<RawEvent>());
            return Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT raw_id,account,src_file,chunk_offset,line_offset,line_no,ts_ms,level,logger,
 raw_text,raw_chars,raw_truncated,anchor,collected_at_ms,content_hash,occurrence,source_day,byte_offset,byte_length,file_size_at_collection,file_write_at_ticks FROM raw_event
 WHERE account=$account" + (string.IsNullOrEmpty(srcFile) ? "" : " AND src_file=$file") +
 " ORDER BY collected_at_ms,raw_id LIMIT $limit;";
                cmd.Parameters.AddWithValue("$account", account);
                if (!string.IsNullOrEmpty(srcFile)) cmd.Parameters.AddWithValue("$file", srcFile);
                cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100000));
                var result = new List<RawEvent>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add(new RawEvent
                {
                    RawId = reader.GetString(0), Account = reader.GetString(1), SrcFile = reader.GetString(2),
                    ChunkOffset = reader.GetInt64(3), LineOffset = reader.GetInt32(4), LineNo = reader.GetInt64(5),
                    TsMs = reader.IsDBNull(6) ? null : reader.GetInt64(6), Level = reader.GetString(7),
                    Logger = reader.GetString(8), RawText = reader.GetString(9), RawChars = reader.GetInt32(10),
                    RawTruncated = reader.GetInt64(11) != 0, Anchor = reader.GetString(12),
                    CollectedAtMs = reader.GetInt64(13), ContentHash = reader.GetString(14), Occurrence = reader.GetInt32(15), SourceDay = reader.FieldCount > 16 && !reader.IsDBNull(16) ? reader.GetString(16) : "",
                    ByteOffset = reader.GetInt64(17), ByteLength = reader.GetInt32(18), FileSizeAtCollection = reader.GetInt64(19), FileWriteAtCollectionTicks = reader.GetInt64(20)
                });
                return (IReadOnlyList<RawEvent>)result;
            }, Array.Empty<RawEvent>(), ct);
        }

        internal static Task<BgiCoopSeatEvidence> ReadNativeCoopSeatAsync(string account, string group, string hostUid,
            DateTimeOffset dispatchedAt, DateTimeOffset until, CancellationToken ct)
            => Core.Value.EnqueueQuery(db => BgiLogParser.ReadNativeCoopSeat(
                ReadSeatEvents(db, account, dispatchedAt, until), dispatchedAt.ToUnixTimeMilliseconds(), group, hostUid),
                default(BgiCoopSeatEvidence), ct);

        private static List<BgiCoopSeatLogLine> ReadSeatEvents(SqliteConnection db,
            string account, DateTimeOffset dispatchedAt, DateTimeOffset until)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT ts_ms, src_file, raw_text, raw_id, anchor, logger FROM raw_event
                WHERE account=$account AND ts_ms BETWEEN $from AND $until AND raw_truncated=0
                  AND (anchor IN ($anchor,$prohibition,'route_coop_context','run_start','run_finish','run_fail','run_cancel','run_interrupt',
                                  'run_interrupt_request','script_start','script_end')
                       OR (anchor LIKE 'script_end,%' OR anchor LIKE 'script_start,%'))
                ORDER BY ts_ms, src_file, chunk_offset, line_offset, raw_id LIMIT 20001;
                """;
            Add(command, "$account", account);
            Add(command, "$anchor", BgiLogParser.NativeCoopAnchor);
            Add(command, "$prohibition", BgiLogParser.CoopProhibitionAnchor);
            Add(command, "$from", dispatchedAt.ToUnixTimeMilliseconds());
            Add(command, "$until", until.ToUnixTimeMilliseconds());
            var lines = new List<BgiCoopSeatLogLine>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string file = reader.GetString(1);
                string rawId = reader.GetString(3);
                string? physicalSource = ReadPhysicalLogSource(account, file, rawId);
                long sequence = physicalSource != null && reader.GetString(4) == BgiLogParser.CoopProhibitionAnchor
                    ? CoopProhibitionSequence(rawId) : 0;
                lines.Add(new(reader.GetInt64(0), physicalSource ?? file, reader.GetString(2), sequence)
                {
                    DailyFile = physicalSource == null ? null : file,
                    ProcessScope = reader.GetString(5)
                });
            }
            return lines.Count <= 20000 ? lines : [];
        }

        private static string? ReadPhysicalLogSource(string account, string file, string rawId)
        {
            // The collector stores its path and file identity hash after the account and basename.
            // Old text-only archives carry "chunk" instead and can still satisfy legacy seat observations.
            int start = account.Length + file.Length + 2;
            const int keyLength = 32;
            if (start + keyLength >= rawId.Length || rawId[start + keyLength] != KeySeparator) return null;
            return rawId.Substring(start, keyLength);
        }

        private static long CoopProhibitionSequence(string rawId)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawId));
            // Keep the stable evidence identifier positive and exactly representable in JSON number readers.
            return Math.Max(1, BinaryPrimitives.ReadInt64LittleEndian(digest) & ((1L << 53) - 1));
        }

        internal static Task<BgiCoopOutcomeEvent?> ReadCoopOutcomeAsync(string account, Guid ride, Guid execution,
            string hostUid, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(account) || ride == Guid.Empty || execution == Guid.Empty || from >= until)
                return Task.FromResult<BgiCoopOutcomeEvent?>(null);

            return Core.Value.EnqueueQuery<BgiCoopOutcomeEvent?>(db =>
            {
                using var command = db.CreateCommand();
                command.CommandText = """
                    SELECT raw_id, src_file, ts_ms, raw_text FROM raw_event
                    WHERE account=$account AND anchor=$anchor AND ts_ms BETWEEN $from AND $until AND raw_truncated=0
                    ORDER BY ts_ms, src_file, chunk_offset, line_offset, raw_id;
                    """;
                Add(command, "$account", account);
                Add(command, "$anchor", BgiLogParser.CoopOutcomeAnchor);
                Add(command, "$from", from.ToUnixTimeMilliseconds());
                Add(command, "$until", until.ToUnixTimeMilliseconds());
                using var reader = command.ExecuteReader();
                BgiCoopOutcomeEvent? observed = null;
                while (reader.Read())
                {
                    if (!BgiLogParser.TryCoopOutcome(reader.GetString(3), out var result) ||
                        result.Ride != ride || result.Execution != execution) continue;
                    if (result.HostUid != hostUid || observed is { } recorded && recorded.Result != result) return null;
                    observed ??= new(result, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(1), reader.GetString(0));
                }
                return observed;
            }, null, ct);
        }

        internal static Task<IReadOnlyList<BgiCoopRosterEvent>> ReadCoopRosterAsync(string account, Guid ride,
            DateTimeOffset from, DateTimeOffset until, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account) || ride == Guid.Empty || from >= until)
                return Task.FromResult<IReadOnlyList<BgiCoopRosterEvent>>([]);

            return Core.Value.EnqueueQuery(db =>
            {
                using var command = db.CreateCommand();
                command.CommandText = """
                    SELECT raw_id, src_file, ts_ms, raw_text FROM raw_event
                    WHERE account=$account AND anchor=$anchor AND ts_ms BETWEEN $from AND $until AND raw_truncated=0
                    ORDER BY ts_ms, src_file, chunk_offset, line_offset, raw_id;
                    """;
                Add(command, "$account", account);
                Add(command, "$anchor", BgiLogParser.CoopRosterAnchor);
                Add(command, "$from", from.ToUnixTimeMilliseconds());
                Add(command, "$until", until.ToUnixTimeMilliseconds());
                using var reader = command.ExecuteReader();
                var result = new List<BgiCoopRosterEvent>();
                while (reader.Read())
                {
                    if (!BgiLogParser.TryCoopRoster(reader.GetString(3), out var roster) || roster.Ride != ride) continue;
                    result.Add(new(roster, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                        reader.GetString(1), reader.GetString(0)));
                }
                return (IReadOnlyList<BgiCoopRosterEvent>)result;
            }, Array.Empty<BgiCoopRosterEvent>(), ct);
        }

        internal sealed record RunLogLine(long tsMs, string srcFile, long lineNo, string text, string status, string detail);
        internal sealed record RunLogCursor(long TimestampMs, long ChunkOffset, long LineOffset, string RawId);
        internal sealed record RunLogPage(IReadOnlyList<RunLogLine> Items, RunLogCursor? Next);
        internal sealed record RunCharacterEvent(string RouteId, BgiCharacterEvent Event);

        internal static async Task<IReadOnlyList<RunCharacterEvent>> QueryCharacterEventsAsync(
            RunRecord run, IReadOnlyList<RouteRecord> routes)
        {
            if (routes.Count == 0) return Array.Empty<RunCharacterEvent>();
            var files = routes.Where(route => route.State != "Skipped" && route.SrcFile.Length > 0)
                .GroupBy(route => route.SrcFile, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            if (files.Count == 0) return Array.Empty<RunCharacterEvent>();
            var fromSource = await BgiNativeTasks.QueryCharacterFilesAsync(run.Account, files.Keys.ToArray())
                .ConfigureAwait(false);
            return await Core.Value.EnqueueQuery<IReadOnlyList<RunCharacterEvent>>(db =>
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var facts = new HashSet<BgiCharacterEvent>(fromSource.Where(row =>
                    row.TsMs >= run.StartAtMs && row.TsMs <= (run.EndAtMs ?? now)));
                foreach (var file in files.Keys)
                {
                    if (!BgiLogParser.TryFileDate(file, out var day)) continue;
                    using var raw = db.CreateCommand();
                    raw.CommandText = @"SELECT ts_ms,raw_text FROM raw_event
WHERE account=$account AND src_file=$file AND source_day=$day AND ts_ms BETWEEN $start AND $end
AND (anchor LIKE 'character_death%' OR anchor LIKE 'character_revival%');";
                    Add(raw, "$account", run.Account); Add(raw, "$file", file);
                    Add(raw, "$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    Add(raw, "$start", run.StartAtMs); Add(raw, "$end", run.EndAtMs ?? now);
                    using var reader = raw.ExecuteReader();
                    while (reader.Read())
                    {
                        string message = reader.GetString(1);
                        if (BgiLogParser.TryCharacterEvent(message.AsSpan(), out var kind, out string name))
                            facts.Add(new(reader.GetInt64(0), file, kind, name, message));
                    }
                }

                if (facts.Count == 0) return Array.Empty<RunCharacterEvent>();
                using var overlaps = db.CreateCommand();
                overlaps.CommandText = $@"SELECT start_at_ms,COALESCE(end_at_ms,$now)
FROM run WHERE account=$account COLLATE NOCASE AND run_id<>$run
AND start_at_ms<=$end AND COALESCE(end_at_ms,$now)>=$start AND {RecordedRun()};";
                Add(overlaps, "$account", run.Account); Add(overlaps, "$run", run.RunId);
                Add(overlaps, "$start", run.StartAtMs); Add(overlaps, "$end", run.EndAtMs ?? now);
                Add(overlaps, "$now", now);
                var occupied = new List<(long Start, long End)>();
                using (var reader = overlaps.ExecuteReader())
                    while (reader.Read()) occupied.Add((reader.GetInt64(0), reader.GetInt64(1)));

                var result = new List<RunCharacterEvent>();
                var lastRevivalByRoute = new Dictionary<string, BgiCharacterEvent>(StringComparer.Ordinal);
                var lastDeathByRoute = new Dictionary<string, BgiCharacterEvent>(StringComparer.Ordinal);
                foreach (var fact in facts.OrderBy(fact => fact.TsMs))
                {
                    if (!files.TryGetValue(fact.SrcFile, out var rows)
                        || occupied.Any(window => fact.TsMs >= window.Start && fact.TsMs <= window.End)) continue;
                    var leaf = FindSingleLeafRoute(rows, fact.TsMs, now);
                    if (leaf == null) continue;
                    string routeId = leaf.RouteId;
                    if (fact.Kind == BgiCharacterEventKind.Death)
                    {
                        lastRevivalByRoute.Remove(routeId);
                        if (lastDeathByRoute.TryGetValue(routeId, out var prior)
                            && prior.Character == fact.Character && fact.TsMs - prior.TsMs <= 15_000)
                            continue;
                        lastDeathByRoute[routeId] = fact;
                    }
                    else
                    {
                        lastDeathByRoute.Remove(routeId);
                        // One revival can emit a separate "character controllable" confirmation seconds later.
                        if (BgiLogParser.IsRevivalControllableConfirmation(fact.Message)
                            && lastRevivalByRoute.TryGetValue(routeId, out var prior)
                            && prior.Character == fact.Character && fact.TsMs - prior.TsMs <= 10_000)
                            continue;
                        lastRevivalByRoute[routeId] = fact;
                    }
                    result.Add(new(routeId, fact));
                }
                return result;
            }, Array.Empty<RunCharacterEvent>(), default).ConfigureAwait(false);
        }

        private static RouteRecord? FindSingleLeafRoute(IEnumerable<RouteRecord> routes, long at, long now)
        {
            var active = routes.Where(route => at >= route.StartAtMs && at <= (route.EndAtMs ?? now)).ToArray();
            var leaves = active.Where(route => !active.Any(child => child.ParentRouteId == route.RouteId)).Take(2).ToArray();
            return leaves.Length == 1 ? leaves[0] : null;
        }

        internal sealed record RunRouteSignals(HashSet<string> LoggedMora,
            Dictionary<string, HashSet<string>> Diagnostics);

        internal static Task<RunRouteSignals?> QueryRunRouteSignalsAsync(RunRecord run, IReadOnlyList<RouteRecord> routes)
            => Core.Value.EnqueueQuery<RunRouteSignals?>(db =>
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var result = new RunRouteSignals(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                var diagnostics = BgiLogParser.RouteDiagnostics;
                var predicates = string.Join(" OR ", diagnostics.Select((_, index) => $"instr(e.raw_text,$diag{index})>0"));
                foreach (var files in routes.Where(route => route.State != "Skipped" && route.SrcFile.Length > 0)
                    .GroupBy(route => route.SrcFile, StringComparer.OrdinalIgnoreCase))
                {
                    if (!BgiLogParser.TryFileDate(files.Key, out var day)) continue;
                    var fileRoutes = files.ToArray();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = $@"SELECT e.ts_ms,e.raw_text,instr(',' || e.anchor || ',', ',mora,')>0 AS has_mora
FROM raw_event e
WHERE e.account=$account AND e.src_file=$file AND e.source_day=$day AND e.ts_ms BETWEEN $start AND $end
  AND (($checkMora=1 AND has_mora) OR {predicates})
  AND NOT EXISTS (SELECT 1 FROM run other WHERE other.account=e.account AND other.run_id<>$id AND {RecordedRun("other")}
      AND e.ts_ms BETWEEN other.start_at_ms AND COALESCE(other.end_at_ms,$now));";
                    Add(cmd, "$account", run.Account); Add(cmd, "$file", files.Key);
                    Add(cmd, "$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    Add(cmd, "$start", run.StartAtMs); Add(cmd, "$end", run.EndAtMs ?? now);
                    Add(cmd, "$id", run.RunId); Add(cmd, "$now", now);
                    Add(cmd, "$checkMora", run.Mora > 0 ? 1 : 0);
                    for (int index = 0; index < diagnostics.Length; index++)
                        Add(cmd, $"$diag{index}", diagnostics[index].Marker);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var leaf = FindSingleLeafRoute(fileRoutes, reader.GetInt64(0), now);
                        if (leaf == null) continue;
                        var text = reader.GetString(1);
                        if (reader.GetBoolean(2) && (text.Length == 0 ||
                            BgiLogParser.Mora.Matches(text).Any(reward => BgiLogParser.RewardValue(reward) > 0)))
                            result.LoggedMora.Add(leaf.RouteId);
                        foreach (var diagnostic in diagnostics)
                        {
                            if (!text.Contains(diagnostic.Marker, StringComparison.Ordinal)) continue;
                            if (!result.Diagnostics.TryGetValue(leaf.RouteId, out var kinds))
                                result.Diagnostics[leaf.RouteId] = kinds = new(StringComparer.Ordinal);
                            kinds.Add(diagnostic.Id);
                        }
                    }
                }
                return result;
            }, null, default);

        // raw_event has no run_id. Attribute a snapshot only when its file, timestamp and
        // account agree with exactly one run. Adjacent same-timestamp boundaries are ambiguous.
        internal static Task<RunLogPage?> ReadRunLogAsync(string account, string runId,
            string? routeId, string day, string file, long fromMs, long untilMs, int offset, int limit,
            RunLogCursor? after = null, BgiLogLevel levels = BgiLogLevel.All)
            => Core.Value.EnqueueQuery<RunLogPage?>(db =>
            {
                if (levels == BgiLogLevel.None) return new RunLogPage([], null);
                bool filterLevel = levels != BgiLogLevel.All;
                if (filterLevel)
                    db.CreateFunction<string?, long>("sl_bgi_log_level",
                        static level => (long)BgiLogParser.ClassifyLevel(level), isDeterministic: true);
                using var cmd = db.CreateCommand();
                // Determine the inspection window and its possible overlaps once per page.
                // A competing run must share the file directly or through an overlapping route.
                cmd.CommandText = $"""
                    WITH target AS MATERIALIZED (
                        SELECT r.run_id,r.account,r.src_file_start,r.src_file_end,x.kind AS route_kind,
                            MAX($from,r.start_at_ms,COALESCE(x.start_at_ms,r.start_at_ms)) AS lo,
                            MIN($until-1,COALESCE(r.end_at_ms,$now),
                                CASE WHEN $route='' THEN $until-1 ELSE COALESCE(x.end_at_ms,$now) END) AS hi
                        FROM run r LEFT JOIN route x ON $route<>'' AND x.run_id=r.run_id AND x.route_id=$route
                        WHERE r.run_id=$run AND r.account=$user AND {RecordedRun("r")}
                          AND ($route='' OR x.src_file=$file)
                    ), overlapping_runs AS MATERIALIZED (
                        SELECT other.run_id,($file IS other.src_file_start OR $file IS other.src_file_end) AS has_source,
                            MAX(other.start_at_ms,t.lo) AS lo,MIN(COALESCE(other.end_at_ms,$now),t.hi) AS hi
                        FROM target t CROSS JOIN run other
                        WHERE other.account=t.account AND other.run_id<>t.run_id AND {RecordedRun("other")}
                          AND other.start_at_ms<=t.hi AND COALESCE(other.end_at_ms,$now)>=t.lo
                    ), other_source_windows AS MATERIALIZED (
                        SELECT o.lo,o.hi FROM overlapping_runs o WHERE o.has_source
                        UNION ALL
                        SELECT MAX(o.lo,s.start_at_ms),MIN(o.hi,COALESCE(s.end_at_ms,$now))
                        FROM overlapping_runs o CROSS JOIN route s
                        WHERE s.run_id=o.run_id AND s.src_file=$file AND NOT o.has_source
                          AND s.start_at_ms<=o.hi AND COALESCE(s.end_at_ms,$now)>=o.lo
                    ), source_routes AS MATERIALIZED (
                        SELECT s.kind,s.route_id,s.start_at_ms,COALESCE(s.end_at_ms,$now) AS end_at_ms
                        FROM target t CROSS JOIN route s
                        WHERE s.run_id=t.run_id AND s.src_file=$file
                          AND s.start_at_ms<=t.hi AND COALESCE(s.end_at_ms,$now)>=t.lo
                    )
                    SELECT e.ts_ms,e.src_file,e.line_no,e.raw_text,e.raw_truncated,e.chunk_offset,e.line_offset,e.raw_id
                    FROM raw_event e CROSS JOIN target t
                    WHERE e.account=$user AND e.source_day=$day AND e.src_file=$file
                      AND e.ts_ms BETWEEN (SELECT lo FROM target) AND (SELECT hi FROM target)
                      AND (e.ts_ms,e.chunk_offset,e.line_offset,e.raw_id) > ($afterTime,$afterChunk,$afterLine,$afterId)
                      AND ($file IN (t.src_file_start,t.src_file_end) OR EXISTS (SELECT 1 FROM source_routes s
                          WHERE e.ts_ms BETWEEN s.start_at_ms AND s.end_at_ms))
                      AND NOT EXISTS (SELECT 1 FROM other_source_windows other WHERE e.ts_ms BETWEEN other.lo AND other.hi)
                      AND ($route='' OR NOT EXISTS (SELECT 1 FROM source_routes s WHERE s.kind=t.route_kind AND s.route_id<>$route
                          AND e.ts_ms BETWEEN s.start_at_ms AND s.end_at_ms))
                      {(filterLevel ? "AND (sl_bgi_log_level(e.level) & $levels) <> 0" : "")}
                    ORDER BY e.ts_ms,e.chunk_offset,e.line_offset,e.raw_id LIMIT $take OFFSET $skip;
                    """;
                Add(cmd, "$user", account); Add(cmd, "$run", runId); Add(cmd, "$route", routeId ?? "");
                Add(cmd, "$day", day); Add(cmd, "$file", file); Add(cmd, "$from", fromMs); Add(cmd, "$until", untilMs);
                Add(cmd, "$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); Add(cmd, "$take", limit+1); Add(cmd, "$skip", offset);
                Add(cmd, "$afterTime", after?.TimestampMs ?? long.MinValue);
                Add(cmd, "$afterChunk", after?.ChunkOffset ?? 0);
                Add(cmd, "$afterLine", after?.LineOffset ?? 0);
                Add(cmd, "$afterId", after?.RawId ?? "");
                if (filterLevel) Add(cmd, "$levels", (long)levels);
                using var reader = cmd.ExecuteReader();
                var rows = new List<RunLogLine>();
                RunLogCursor? last = null;
                while (reader.Read())
                {
                    if (rows.Count == limit) return new RunLogPage(rows, last);
                    string text = reader.GetString(3);
                    bool partial = reader.GetInt64(4) != 0;
                    string status = text.Length == 0 ? "unavailable" : partial ? "truncated" : "ok";
                    string detail = status == "unavailable" ? "旧索引未保存原文" : partial ? "采集时仅保留了行首" : "";
                    long timestamp = reader.GetInt64(0);
                    rows.Add(new(timestamp, reader.GetString(1), reader.GetInt64(2), text, status, detail));
                    last = new(timestamp, reader.GetInt64(5), reader.GetInt64(6), reader.GetString(7));
                }
                return new RunLogPage(rows, null);
            }, null, default);

        private static void WriteRawEvents(SqliteConnection db, IReadOnlyList<RawEvent> rows, bool notifyLiveCoop)
        {
            using var cmd = db.CreateCommand();
            using var tx = cmd.Transaction == null ? db.BeginTransaction() : null;
            if (tx != null) cmd.Transaction = tx;
            cmd.CommandText = @"INSERT OR IGNORE INTO raw_event(raw_id,account,src_file,chunk_offset,line_offset,line_no,
 ts_ms,level,logger,raw_text,raw_chars,raw_truncated,anchor,collected_at_ms,content_hash,occurrence,source_day,byte_offset,byte_length,file_size_at_collection,file_write_at_ticks)
 VALUES($id,$account,$file,$chunk,$lineOffset,$lineNo,$ts,$level,$logger,$raw,$chars,$truncated,$anchor,$collected,$hash,$occurrence,$sourceDay,$byteOffset,$byteLength,$fileSize,$fileWrite);";
            string[] names = { "$id","$account","$file","$chunk","$lineOffset","$lineNo",
                "$ts","$level","$logger","$raw","$chars","$truncated","$anchor","$collected","$hash","$occurrence","$sourceDay","$byteOffset","$byteLength","$fileSize","$fileWrite" };
            foreach (string name in names) cmd.Parameters.Add(name, SqliteType.Text);
            HashSet<string>? changed = null;
            HashSet<string>? prohibitions = null;
            Dictionary<string, long>? hostUpdates = null;
            foreach (var row in rows)
            {
                object?[] values = { row.RawId,row.Account,row.SrcFile,row.ChunkOffset,row.LineOffset,row.LineNo,
                    row.TsMs,row.Level,row.Logger,row.RawText,row.RawChars,row.RawTruncated?1:0,
                    row.Anchor,row.CollectedAtMs,row.ContentHash,row.Occurrence,row.SourceDay,row.ByteOffset,row.ByteLength,row.FileSizeAtCollection,row.FileWriteAtCollectionTicks };
                for (int i = 0; i < names.Length; i++) cmd.Parameters[names[i]].Value = values[i] ?? DBNull.Value;
                if (cmd.ExecuteNonQuery() == 0 || !row.TsMs.HasValue) continue;
                if (!string.Equals(row.Account, _moraIngestAccount, StringComparison.Ordinal))
                    (changed ??= new(StringComparer.Ordinal)).Add(row.Account);
                if (!notifyLiveCoop) continue;
                if (row.Anchor == BgiLogParser.CoopProhibitionAnchor)
                    (prohibitions ??= new(StringComparer.Ordinal)).Add(row.Account);
                if (LiveCoopHostSeatChanged != null && !row.RawTruncated &&
                    BgiLogParser.MayConfirmHostSeatChange(row.Anchor, row.RawText))
                {
                    hostUpdates ??= new(StringComparer.Ordinal);
                    hostUpdates[row.Account] = Math.Max(hostUpdates.GetValueOrDefault(row.Account), row.TsMs.Value);
                }
            }
            if (changed != null) ReviseMoraAccounts(db, cmd.Transaction, changed);
            tx?.Commit();
            if (hostUpdates != null)
                AfterIngestCommit(() =>
                {
                    foreach (var (account, time) in hostUpdates) LiveCoopHostSeatChanged?.Invoke(account, time);
                });
            if (prohibitions != null)
                AfterIngestCommit(() =>
                {
                    foreach (string account in prohibitions) LiveCoopProhibitionRecorded?.Invoke(account);
                });
        }

        private static long CountChangedRows(SqliteConnection db)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT total_changes();";
            return (long)cmd.ExecuteScalar()!;
        }

        private static void ReviseMoraAccounts(SqliteConnection db, SqliteTransaction? transaction, IEnumerable<string> accounts)
        {
            using var revision = db.CreateCommand();
            revision.Transaction = transaction;
            revision.CommandText = "INSERT INTO run_mora_revision(account,revision) VALUES($account,1) " +
                "ON CONFLICT(account) DO UPDATE SET revision=revision+1;";
            var account = revision.Parameters.AddWithValue("$account", "");
            foreach (string user in accounts)
            {
                account.Value = user;
                revision.ExecuteNonQuery();
            }
        }

        public static void CloseRun(RunClose close)
        {
            if (close == null || string.IsNullOrWhiteSpace(close.RunId) || close.EndAtMs < 0) return;
            var copy = close with { EndDay = string.IsNullOrWhiteSpace(close.EndDay) ? DayOf(close.EndAtMs) : close.EndDay };
            Core.Value.EnqueueWrite(db => WriteRunClose(db, copy));
        }

        internal static Task<bool> NeedsDogfoodRepairAsync(string account, string sourceFile) =>
            Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT EXISTS(SELECT 1 FROM run WHERE account=$account COLLATE NOCASE AND state='Finished'
                        AND end_at_ms>start_at_ms AND src_file_start=$source AND src_file_end=$source
                        AND (dogfood_gain_state & $reviewed)=0);
                    """;
                Add(cmd, "$account", account); Add(cmd, "$source", sourceFile);
                Add(cmd, "$reviewed", (int)DogfoodGainState.Reviewed);
                return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
            }, false, default);

        internal static Task<int> RepairDogfoodGainsAsync(string sourceFile, IReadOnlyList<DogfoodRunSettlement> settlements) =>
            Core.Value.EnqueueQuery(db =>
            {
                using var transaction = db.BeginTransaction();
                int updated = 0;
                foreach (var settlement in settlements)
                    updated += WriteDogfoodSettlement(db, sourceFile, settlement);
                transaction.Commit();
                return updated;
            }, 0, default);

        public static void CloseRoute(RouteClose close)
        {
            if (close == null || string.IsNullOrWhiteSpace(close.RouteId) || close.EndAtMs < 0) return;
            Core.Value.EnqueueWrite(db => WriteRouteClose(db, close with { }));
        }

        // ── t6：拾取事件（三类投影；t35 自然键加 chunk_offset：run_id+ts+chunk+line_no+offset+kind 幂等）──

        /// <summary>拾取事件投影入库（picked/no_target/skipped；item 原话照抄）。INSERT OR IGNORE 幂等。</summary>
        public static void AddPickEvent(PickEvent row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RunId) || row.TsMs < 0
                || string.IsNullOrWhiteSpace(row.Kind)) return;
            Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT OR IGNORE INTO pick_event
                    (run_id,route_id,kind,item,ts_ms,line_no,line_offset,src_file,chunk_offset)
                    VALUES($run,$route,$kind,$item,$ts,$line,$offset,$src,$chunk);";
                Add(cmd, "$run", row.RunId); Add(cmd, "$route", row.RouteId); Add(cmd, "$kind", row.Kind);
                Add(cmd, "$item", row.Item); Add(cmd, "$ts", row.TsMs);
                Add(cmd, "$line", row.LineNo); Add(cmd, "$offset", row.LineOffset); Add(cmd, "$src", row.SrcFile);
                Add(cmd, "$chunk", row.ChunkOffset);
                cmd.ExecuteNonQuery();
            });
        }

        /// <summary>按 run 取拾取事件（可选路线过滤；三类聚合在查询端零负担）。</summary>
        public static Task<IReadOnlyList<PickEvent>> QueryPickEventsAsync(string runId,
            string? routeId = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(runId))
                return Task.FromResult<IReadOnlyList<PickEvent>>(Array.Empty<PickEvent>());
            return Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"SELECT p.run_id,p.route_id,p.kind,p.item,p.ts_ms,p.line_no,p.line_offset,p.src_file,p.chunk_offset
FROM pick_event p JOIN run ON run.run_id=p.run_id
WHERE p.run_id=$id AND {WithinRun("run", "p.ts_ms")}"
                    + (string.IsNullOrEmpty(routeId) ? "" : " AND p.route_id=$route")
                    + " ORDER BY p.ts_ms,p.chunk_offset,p.line_no,p.line_offset;";
                cmd.Parameters.AddWithValue("$id", runId);
                if (!string.IsNullOrEmpty(routeId)) cmd.Parameters.AddWithValue("$route", routeId);
                var result = new List<PickEvent>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    result.Add(new PickEvent
                    {
                        RunId = reader.GetString(0),
                        RouteId = reader.IsDBNull(1) ? null : reader.GetString(1),
                        Kind = reader.GetString(2), Item = reader.GetString(3),
                        TsMs = reader.GetInt64(4), LineNo = reader.GetInt64(5),
                        LineOffset = reader.GetInt32(6), SrcFile = reader.GetString(7),
                        ChunkOffset = reader.GetInt64(8),
                    });
                return (IReadOnlyList<PickEvent>)result;
            }, Array.Empty<PickEvent>(), ct);
        }

    /// <summary>拾取明细的三类计数，排除调查交互。</summary>
    public sealed record PickFactCounts(long Picked, long NoTarget, long Skipped);

    internal sealed record CurrentRunPick(string RunId, string Name, long Count);

    internal static Task<IReadOnlyList<CurrentRunPick>> QueryCurrentRunPicksAsync(string[] runIds)
    {
        if (runIds.Length == 0)
            return Task.FromResult<IReadOnlyList<CurrentRunPick>>(Array.Empty<CurrentRunPick>());
        return Core.Value.EnqueueQuery(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $@"SELECT p.run_id,p.item,COUNT(*) AS quantity
FROM pick_event p JOIN run r ON r.run_id=p.run_id
WHERE p.run_id IN (SELECT value FROM json_each($ids)) AND r.end_at_ms IS NULL
AND {WithinRun("r", "p.ts_ms")}
AND p.kind='picked' AND p.item NOT IN ('', '{BgiLogParser.Investigation}', '使用回血料理')
GROUP BY p.run_id,p.item
ORDER BY p.run_id,quantity DESC,p.item;";
            cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(runIds));
            using var reader = cmd.ExecuteReader();
            var rows = new List<CurrentRunPick>();
            while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            return (IReadOnlyList<CurrentRunPick>)rows;
        }, Array.Empty<CurrentRunPick>(), default);
    }

    /// <summary>一次读取所选账号当日各物品的次数，按拾取发生日及所属运行的有效时段统计。</summary>
    internal static Task<Dictionary<string, Dictionary<string, long>>?> QueryPickedItemsAsync(
        IReadOnlyCollection<string> accounts, DateTime day, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var users = accounts.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.Ordinal).ToArray();
        var result = users.ToDictionary(a => a, _ => new Dictionary<string, long>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (users.Length == 0) return Task.FromResult<Dictionary<string, Dictionary<string, long>>?>(result);
        var window = PickFactWindow(1, day);
        return Core.Value.EnqueueQuery<Dictionary<string, Dictionary<string, long>>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $@"SELECT r.account,p.item,COUNT(*)
FROM pick_event p CROSS JOIN run r ON r.run_id=p.run_id
WHERE p.kind='picked' AND p.ts_ms>=$cutoff AND p.ts_ms<$until
AND p.item NOT IN ('','{BgiLogParser.Investigation}') AND {WithinRun("r", "p.ts_ms")}
AND r.account IN (SELECT value FROM json_each($users))
GROUP BY r.account,p.item;";
            Add(cmd, "$users", System.Text.Json.JsonSerializer.Serialize(users));
            Add(cmd, "$cutoff", window.Start);
            Add(cmd, "$until", window.End);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result[reader.GetString(0)][reader.GetString(1)] = reader.GetInt64(2);
            return result;
        }, null, ct);
    }

    /// <summary>分页拾取明细，调查交互可通过原始事件查询读取。</summary>
    public static Task<IReadOnlyList<PickEvent>> QueryPickFactsAsync(
        string? runId = null, string? routeId = null, string? kind = null,
        string? account = null, int days = 7, int offset = 0, int limit = 1000,
        CancellationToken ct = default, DateTime? day = null)
    {
        if (string.IsNullOrWhiteSpace(runId) && string.IsNullOrWhiteSpace(account))
            return Task.FromResult<IReadOnlyList<PickEvent>>(Array.Empty<PickEvent>());
        var window = PickFactWindow(days, day);
        return Core.Value.EnqueueQuery<IReadOnlyList<PickEvent>>(db =>
            ReadPickFacts(db, runId, routeId, kind, account, window, offset, limit), Array.Empty<PickEvent>(), ct);
    }

    private static IReadOnlyList<PickEvent> ReadPickFacts(SqliteConnection db, string? runId,
        string? routeId, string? kind, string? account, (long Start, long End) window, int offset, int limit,
        SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        string normalizedKind = kind is "picked" or "no_target" or "skipped" ? kind : "";
        string scope = BindPickScope(cmd, runId, routeId, account, normalizedKind);
        string join = window.End == long.MaxValue ? "JOIN" : "CROSS JOIN";
        cmd.CommandText = $@"SELECT p.run_id,p.route_id,p.kind,p.item,p.ts_ms,p.line_no,p.line_offset,p.src_file
FROM pick_event p {join} run r ON r.run_id=p.run_id
WHERE {scope}{WithinRun("r", "p.ts_ms")}
AND (p.kind<>'picked' OR p.item<>'{BgiLogParser.Investigation}')
AND p.ts_ms>=$cutoff AND p.ts_ms<$until
ORDER BY p.ts_ms,p.pick_id LIMIT $limit OFFSET $offset;";
        cmd.Parameters.AddWithValue("$cutoff", window.Start);
        cmd.Parameters.AddWithValue("$until", window.End);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10000));
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        var rows = new List<PickEvent>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) rows.Add(new PickEvent
        {
            RunId = reader.GetString(0), RouteId = reader.IsDBNull(1) ? null : reader.GetString(1),
            Kind = reader.GetString(2), Item = reader.GetString(3), TsMs = reader.GetInt64(4),
            LineNo = reader.GetInt64(5), LineOffset = reader.GetInt32(6), SrcFile = reader.GetString(7)
        });
        return rows;
    }

    /// <summary>按运行、路线或账号取拾取明细的计数。</summary>
    public static Task<PickFactCounts> QueryPickCountsAsync(
        string? runId = null, string? routeId = null, string? account = null, int days = 7,
        CancellationToken ct = default, DateTime? day = null)
    {
        if (string.IsNullOrWhiteSpace(runId) && string.IsNullOrWhiteSpace(routeId) && string.IsNullOrWhiteSpace(account))
            return Task.FromResult(new PickFactCounts(0, 0, 0));
        var window = PickFactWindow(days, day);
        return Core.Value.EnqueueQuery(db => ReadPickCounts(db, runId, routeId, account, window),
            new PickFactCounts(0, 0, 0), ct);
    }

    internal sealed record PickFactPage(IReadOnlyList<PickEvent> Items, PickFactCounts Counts);

    internal static Task<PickFactPage?> QueryPickPageAsync(string account, string? runId, string? routeId,
        string? kind, int days, int offset, int limit, DateTime? day, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account)) return Task.FromResult<PickFactPage?>(null);
        var window = PickFactWindow(days, day);
        return Core.Value.EnqueueQuery<PickFactPage?>(db =>
        {
            using var tx = db.BeginTransaction(deferred: true);
            var items = ReadPickFacts(db, runId, routeId, kind, account, window, offset, limit, tx);
            var counts = ReadPickCounts(db, runId, routeId, account, window, tx);
            tx.Commit();
            return new PickFactPage(items, counts);
        }, null, ct);
    }

    private static (long Start, long End) PickFactWindow(int days, DateTime? day)
        => day.HasValue ? (ToMs(day.Value.Date), ToMs(day.Value.Date.AddDays(1)))
            : (DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 365)).ToUnixTimeMilliseconds(), long.MaxValue);

    private static PickFactCounts ReadPickCounts(SqliteConnection db, string? runId, string? routeId,
        string? account, (long Start, long End) window, SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        string scope = BindPickScope(cmd, runId, routeId, account);
        // For one day, seek its pick timestamps before looking up owning runs.
        string join = window.End == long.MaxValue ? "JOIN" : "CROSS JOIN";
        cmd.CommandText = $@"SELECT
 COALESCE(SUM(CASE WHEN p.kind='picked' AND p.item<>'{BgiLogParser.Investigation}' THEN 1 ELSE 0 END),0),
 COALESCE(SUM(CASE WHEN p.kind='no_target' THEN 1 ELSE 0 END),0),
 COALESCE(SUM(CASE WHEN p.kind='skipped' THEN 1 ELSE 0 END),0)
FROM pick_event p {join} run r ON r.run_id=p.run_id
WHERE {scope}{WithinRun("r", "p.ts_ms")}
AND p.ts_ms>=$cutoff AND p.ts_ms<$until;";
        cmd.Parameters.AddWithValue("$cutoff", window.Start);
        cmd.Parameters.AddWithValue("$until", window.End);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new PickFactCounts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : new PickFactCounts(0, 0, 0);
    }

    private static string BindPickScope(SqliteCommand cmd, string? runId, string? routeId, string? account, string? kind = null)
    {
        string filters = "";
        AddFilter("p.run_id", "$run", runId);
        AddFilter("p.route_id", "$route", routeId);
        AddFilter("r.account", "$account", account);
        AddFilter("p.kind", "$kind", kind);
        return filters;

        // Omit absent predicates so SQLite can use equality and time-range indexes.
        void AddFilter(string column, string parameter, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            Add(cmd, parameter, value);
            filters += $"{column}={parameter} AND ";
        }
    }

    /// <summary>状态时段事实汇总：派生视图非事实源；业务判定归消费方。</summary>
    public sealed record SpanFactTotals(long IdleMs, long NotRunningMs);

    /// <summary>按账号和毫秒日期范围取状态段（含进行中段已持续时长；按范围裁剪）。</summary>
    public static Task<IReadOnlyList<StateSpan>> QuerySpansRangeAsync(
        string account, long startAtMs, long endAtMs, long? nowMs = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account) || endAtMs <= startAtMs)
            return Task.FromResult<IReadOnlyList<StateSpan>>(Array.Empty<StateSpan>());
        return Core.Value.EnqueueQuery(db =>
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText=@"SELECT span_id,account,state,start_at_ms,end_at_ms,dur_ms,src_file
FROM state_span WHERE account=$a AND start_at_ms<$end AND COALESCE(end_at_ms,$now)>$start ORDER BY start_at_ms;";
            long now=nowMs??DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Add(cmd,"$a",account);Add(cmd,"$start",startAtMs);Add(cmd,"$end",endAtMs);Add(cmd,"$now",now);
            var rows=new List<StateSpan>();using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                bool ongoing=reader.IsDBNull(4);long start=reader.GetInt64(3);
                long end=ongoing?now:reader.GetInt64(4);
                rows.Add(new StateSpan{SpanId=reader.GetInt64(0),Account=reader.GetString(1),State=reader.GetString(2),
                    StartAtMs=Math.Max(start,startAtMs),EndAtMs=ongoing?null:Math.Min(end,endAtMs),
                    DurMs=reader.GetInt64(5),SrcFile=reader.GetString(6),IsOngoing=ongoing,
                    DurMsSoFar=Math.Max(0,Math.Min(end,endAtMs)-Math.Max(start,startAtMs))});
            }
            return (IReadOnlyList<StateSpan>)rows;
        },Array.Empty<StateSpan>(),ct);
    }

    /// <summary>idle/not_running 事实汇总（派生视图非事实源；业务判定归消费方）。</summary>
    public static Task<SpanFactTotals> QuerySpanTotalsAsync(
        string account, long startAtMs, long endAtMs, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account) || endAtMs <= startAtMs)
            return Task.FromResult(new SpanFactTotals(0,0));
        return Core.Value.EnqueueQuery(db =>
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText=@"SELECT
COALESCE(SUM(CASE WHEN state='idle' THEN MAX(0,MIN(COALESCE(end_at_ms,$now),$end)-MAX(start_at_ms,$start)) ELSE 0 END),0),
COALESCE(SUM(CASE WHEN state='not_running' THEN MAX(0,MIN(COALESCE(end_at_ms,$now),$end)-MAX(start_at_ms,$start)) ELSE 0 END),0)
FROM state_span WHERE account=$a AND start_at_ms<$end AND COALESCE(end_at_ms,$now)>$start;";
            Add(cmd,"$a",account);Add(cmd,"$start",startAtMs);Add(cmd,"$end",endAtMs);
            Add(cmd,"$now",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var reader=cmd.ExecuteReader();
            return reader.Read()?new SpanFactTotals(reader.GetInt64(0),reader.GetInt64(1)):new SpanFactTotals(0,0);
        },new SpanFactTotals(0,0),ct);
    }

    /// <summary>全天事实桶：跨天按日裁切，未明确状态的时间记 unknown，不猜 running。</summary>
    public sealed record DaySpan
    {
        public string Account { get; set; } = "";
        public string Day { get; set; } = "";
        public long RunningMs { get; set; }
        public long IdleMs { get; set; }
        public long NotRunningMs { get; set; }
        public long UnknownMs { get; set; }
        public long ComputedAtMs { get; set; }
        public bool IsFinal { get; set; }
    }

        // ── t6：BGI 状态时段（三态，只在切换时开/闭段）──────────────────────────

        /// <summary>开一段状态（INSERT OR IGNORE 幂等：同 account+state+start 不会重复）。</summary>
        private const int DefaultDaySpanLookbackDays = 7;

        /// <summary>按账号增量重算最近N天：状态互斥 running>not_running>idle>unknown，封盘日不重算。</summary>
        public static Task<int> UpdateDaySpansForAccountAsync(string account, DateTimeOffset? now = null,
            CancellationToken ct = default, int recentDays = DefaultDaySpanLookbackDays)
        {
            if(string.IsNullOrWhiteSpace(account))return Task.FromResult(0);
            var at=now??DateTimeOffset.Now;
            recentDays=Math.Clamp(recentDays,1,365);
            return Core.Value.EnqueueQuery(db =>
            {
                long since=ToMs(at.LocalDateTime.Date.AddDays(-(recentDays-1)));
                long until=ToMs(at.LocalDateTime.Date.AddDays(1));
                using var cmd=db.CreateCommand();
                cmd.CommandText=@"SELECT span_id,state,start_at_ms,end_at_ms FROM state_span
WHERE account=$a AND (end_at_ms IS NULL OR end_at_ms>=$since)
UNION ALL
SELECT 0,'running',start_at_ms,end_at_ms FROM run
WHERE account=$a AND (end_at_ms IS NULL OR end_at_ms>=$since)
ORDER BY start_at_ms;";
                Add(cmd,"$a",account);Add(cmd,"$since",since);
                var spans=new List<(long Id,string State,long Start,long? End)>();
                using(var reader=cmd.ExecuteReader())while(reader.Read())spans.Add((reader.GetInt64(0),reader.GetString(1),reader.GetInt64(2),reader.IsDBNull(3)?null:reader.GetInt64(3)));
                var days=new SortedSet<string>(StringComparer.Ordinal);
                foreach(var span in spans)
                {
                    long end=span.End??at.ToUnixTimeMilliseconds();
                    for(long ts=ToMs(DayStart(span.Start));ts<end && ts<until;ts+=86400000)
                        if(ts>=since)days.Add(DayOf(ts));
                }
                int changed=0;
                foreach(string day in days)
                {
                    if(IsDayFinal(db,account,day))continue;
                    if(!HasAnySpanOnDay(db,account,day))continue;
                    changed+=WriteDaySpan(db,account,day,spans,at);
                }
                return changed;
            },0,ct);
        }

        private static DateTime DayStart(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.Date;

        private static int WriteDaySpan(SqliteConnection db,string account,string day,
            IReadOnlyList<(long Id,string State,long Start,long? End)> spans,DateTimeOffset now)
        {
            long start=ToMs(DateTime.ParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture).Date),end=start+86400000;
            var intervals=new List<(long Start,long End,string State)>();
            foreach(var span in spans)
            {
                long from=Math.Max(span.Start,start),to=Math.Min(span.End??now.ToUnixTimeMilliseconds(),end);
                if(to>from)intervals.Add((from,to,span.State));
            }
            long running=SumExclusive(intervals,"running",start);
            long notRunning=SumExclusive(intervals,"not_running",start);
            long idle=SumExclusive(intervals,"idle",start);
            long unknown=86400000-running-idle-notRunning;
            if(unknown<0 || running+idle+notRunning+unknown!=86400000)
            {
                WarnDaySpanOnce(account,day,"day_span 区间合并异常，拒绝写入错误全天桶");
                return 0;
            }
            bool final=end<=now.ToUnixTimeMilliseconds();
            using var cmd=db.CreateCommand();
            cmd.CommandText=@"INSERT INTO day_span(account,day,running_ms,idle_ms,not_running_ms,unknown_ms,computed_at_ms,is_final)
VALUES($a,$d,$r,$i,$n,$u,$c,$f) ON CONFLICT(account,day) DO UPDATE SET
running_ms=excluded.running_ms,idle_ms=excluded.idle_ms,not_running_ms=excluded.not_running_ms,
unknown_ms=excluded.unknown_ms,computed_at_ms=excluded.computed_at_ms,is_final=excluded.is_final
WHERE day_span.is_final=0;";
            Add(cmd,"$a",account);Add(cmd,"$d",day);Add(cmd,"$r",running);Add(cmd,"$i",idle);
            Add(cmd,"$n",notRunning);Add(cmd,"$u",unknown);Add(cmd,"$c",now.ToUnixTimeMilliseconds());Add(cmd,"$f",final?1:0);
            return cmd.ExecuteNonQuery();
        }

        private static readonly Dictionary<string,DateTime> DaySpanWarnings = new(StringComparer.OrdinalIgnoreCase);
        private static void WarnDaySpanOnce(string account,string day,string message)
        {
            string key=account+"|"+day;
            lock(DaySpanWarnings)
            {
                if(DaySpanWarnings.TryGetValue(key,out var last) && DateTime.UtcNow-last<TimeSpan.FromHours(1))return;
                DaySpanWarnings[key]=DateTime.UtcNow;
            }
            App.AppendErrorLog("RunRecordStore.DaySpan",new InvalidOperationException(message));
        }

        private static long SumExclusive(List<(long Start,long End,string State)> input,string state,long dayStart)
        {
            // 状态优先级：running(1) > not_running(2) > idle(3) > unknown(空段)。
            // 每个高优先级先独立合并，低优先级只取不与所有高优先级重叠的部分。
            int priority=state=="running"?1:state=="not_running"?2:3;
            long total=0;
            foreach(var same in MergeSame(input.Where(x=>x.State==state)))
            {
                var parts=new List<(long Start,long End)>{(same.Start,same.End)};
                foreach(var higher in MergeSame(input.Where(x=>Priority(x.State)<priority))
                    .OrderBy(x=>x.Start))
                {
                    var next=new List<(long Start,long End)>();
                    foreach(var part in parts)next.AddRange(Subtract(part,higher));
                    parts=next;
                }
                foreach(var part in parts)total+=Math.Max(0,part.End-part.Start);
            }
            return total;
        }

        private static int Priority(string state) => state=="running"?1:state=="not_running"?2:3;
        private static IEnumerable<(long Start,long End)> MergeSame(IEnumerable<(long Start,long End,string State)> input)
        {
            long start=0,end=0;bool any=false;
            foreach(var span in input.OrderBy(x=>x.Start).ThenBy(x=>x.End))
            {
                if(!any){start=span.Start;end=span.End;any=true;continue;}
                if(span.Start<=end){end=Math.Max(end,span.End);continue;}
                yield return (start,end);start=span.Start;end=span.End;
            }
            if(any)yield return (start,end);
        }
        private static IEnumerable<(long Start,long End)> Subtract((long Start,long End) part,(long Start,long End) cut)
        {
            if(cut.End<=part.Start || cut.Start>=part.End){yield return part;yield break;}
            if(part.Start<cut.Start)yield return (part.Start,cut.Start);
            if(part.End>cut.End)yield return (cut.End,part.End);
        }


        /// <summary>事实日桶查询；从未有记录的日期返回 null（无记录），不是伪造全天0。</summary>
        public static Task<DaySpan?> QueryDaySpanAsync(string account,string day,CancellationToken ct=default)
        {
            if(string.IsNullOrWhiteSpace(account)||string.IsNullOrWhiteSpace(day))return Task.FromResult<DaySpan?>(null);
            return Core.Value.EnqueueQuery<DaySpan?>(db =>
            {
                using var cmd=db.CreateCommand();cmd.CommandText=@"SELECT account,day,running_ms,idle_ms,not_running_ms,unknown_ms,computed_at_ms,is_final
FROM day_span WHERE account=$a AND day=$d;";
                Add(cmd,"$a",account);Add(cmd,"$d",day);using var reader=cmd.ExecuteReader();
                return reader.Read()?new DaySpan{Account=reader.GetString(0),Day=reader.GetString(1),RunningMs=reader.GetInt64(2),
                    IdleMs=reader.GetInt64(3),NotRunningMs=reader.GetInt64(4),UnknownMs=reader.GetInt64(5),
                    ComputedAtMs=reader.GetInt64(6),IsFinal=reader.GetInt64(7)!=0}:null;
            },null,ct);
        }

        private static bool HasAnySpanOnDay(SqliteConnection db,string account,string day)
        {
            long start=ToMs(DateTime.ParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture).Date),end=start+86400000;
            using var cmd=db.CreateCommand();
            cmd.CommandText=@"SELECT EXISTS(SELECT 1 FROM state_span WHERE account=$a AND start_at_ms<$end AND COALESCE(end_at_ms,$now)>$start)
 OR EXISTS(SELECT 1 FROM run WHERE account=$a AND start_at_ms<$end AND COALESCE(end_at_ms,$now)>$start);";
            Add(cmd,"$a",account);Add(cmd,"$start",start);Add(cmd,"$end",end);Add(cmd,"$now",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return Convert.ToInt32(cmd.ExecuteScalar()??0,CultureInfo.InvariantCulture)==1;
        }

        private static bool IsDayFinal(SqliteConnection db,string account,string day)
        {
            using var cmd=db.CreateCommand();cmd.CommandText="SELECT is_final FROM day_span WHERE account=$a AND day=$d;";
            Add(cmd,"$a",account);Add(cmd,"$d",day);
            return Convert.ToInt32(cmd.ExecuteScalar()??0,CultureInfo.InvariantCulture)==1;
        }

        /// <summary>当前有状态事实的账号列表，供小时拍增量日汇总，不全表重算历史。</summary>
        public static Task<IReadOnlyList<string>> QuerySpanAccountsAsync(CancellationToken ct=default)
            => Core.Value.EnqueueQuery<IReadOnlyList<string>>(db =>
            {
                using var cmd=db.CreateCommand();cmd.CommandText="SELECT DISTINCT account FROM state_span ORDER BY account;";
                var result=new List<string>();using var reader=cmd.ExecuteReader();while(reader.Read())result.Add(reader.GetString(0));return result;
            },Array.Empty<string>(),ct);

        /// <summary>近两天有 run 覆盖事实的账号，供 running 日汇总，不猜进程活性。</summary>
        public static Task<IReadOnlyList<string>> QueryRunAccountsForDaySpanAsync(CancellationToken ct=default)
            => Core.Value.EnqueueQuery<IReadOnlyList<string>>(db =>
            {
                using var cmd=db.CreateCommand();
                cmd.CommandText="SELECT DISTINCT account FROM run WHERE COALESCE(end_at_ms,start_at_ms)>=$c ORDER BY account;";
                Add(cmd,"$c",DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds());
                var result=new List<string>();using var reader=cmd.ExecuteReader();while(reader.Read())result.Add(reader.GetString(0));return result;
            },Array.Empty<string>(),ct);

        public static void AddStateSpan(StateSpan span)
        {
            if (span == null || string.IsNullOrWhiteSpace(span.Account) || span.StartAtMs < 0
                || string.IsNullOrWhiteSpace(span.State)) return;
            Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT OR IGNORE INTO state_span(account,state,start_at_ms,src_file)
                    VALUES($a,$s,$start,$src);";
                Add(cmd, "$a", span.Account); Add(cmd, "$s", span.State);
                Add(cmd, "$start", span.StartAtMs); Add(cmd, "$src", span.SrcFile);
                cmd.ExecuteNonQuery();
            });
        }

        /// <summary>收段（只关 open 段：end IS NULL，幂等；dur 由写线程算）。</summary>
        public static void CloseStateSpan(string account, long endAtMs)
        {
            if (string.IsNullOrWhiteSpace(account) || endAtMs < 0) return;
            Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"UPDATE state_span SET end_at_ms=$end,
                    dur_ms=MAX(0,$end-start_at_ms) WHERE account=$a AND end_at_ms IS NULL;";
                Add(cmd, "$a", account); Add(cmd, "$end", endAtMs);
                cmd.ExecuteNonQuery();
            });
        }

        /// <summary>t10 重启沿用：取每账号最后一条 end 为 NULL 的段（account+state）。</summary>
        public static Task<IReadOnlyList<(string Account, string State)>> LoadOpenSpanAccountsAsync(
            CancellationToken ct = default)
            => Core.Value.EnqueueQuery<IReadOnlyList<(string, string)>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT account,state FROM state_span s
 WHERE end_at_ms IS NULL AND span_id=(SELECT MAX(span_id) FROM state_span x
  WHERE x.account=s.account AND x.end_at_ms IS NULL);";
                var result = new List<(string, string)>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1)));
                return (IReadOnlyList<(string, string)>)result;
            }, Array.Empty<(string, string)>(), ct);

        /// <summary>
        /// t10 一致性自检：run/route/state_span 三表中凡 start 与 end 都有的行，
        /// dur_ms 必须等于 end-start。返回不一致的表名+主键+实际差值（0 条 = 通过）。
        /// 只读，不修数；历史偏差由迁移任务一次性 UPDATE。
        /// </summary>
        public static Task<IReadOnlyList<string>> QueryDurInconsistenciesAsync(CancellationToken ct = default)
            => Core.Value.EnqueueQuery<IReadOnlyList<string>>(db =>
            {
                var result = new List<string>();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"
SELECT 'run', run_id, dur_ms, (end_at_ms - start_at_ms) FROM run
 WHERE end_at_ms IS NOT NULL AND dur_ms != (end_at_ms - start_at_ms)
UNION ALL
SELECT 'route', route_id, dur_ms, (end_at_ms - start_at_ms) FROM route
 WHERE end_at_ms IS NOT NULL AND dur_ms != (end_at_ms - start_at_ms)
UNION ALL
SELECT 'state_span', 'span#'||span_id, dur_ms, (end_at_ms - start_at_ms) FROM state_span
 WHERE end_at_ms IS NOT NULL AND dur_ms != (end_at_ms - start_at_ms);";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    result.Add($"{reader.GetString(0)} {reader.GetString(1)}: dur={reader.GetInt64(2)} end-start={reader.GetInt64(3)} diff={reader.GetInt64(2) - reader.GetInt64(3)}");
                return (IReadOnlyList<string>)result;
            }, Array.Empty<string>(), ct);

        /// <summary>
        /// 按账号查状态段。t10：进行中段（end NULL）返回 IsOngoing=true 且 DurMsSoFar=now-start
        /// （自动算已持续时长，调用方零减法）；已结束段 DurMsSoFar=DurMs=end-start。
        /// </summary>
        public static Task<IReadOnlyList<StateSpan>> QuerySpansAsync(string account, int days = 1,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account))
                return Task.FromResult<IReadOnlyList<StateSpan>>(Array.Empty<StateSpan>());
            long cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 30)).ToUnixTimeMilliseconds();
            return Core.Value.EnqueueQuery(db =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT span_id,account,state,start_at_ms,end_at_ms,dur_ms,src_file
                    FROM state_span WHERE account=$a AND start_at_ms>=$c ORDER BY start_at_ms;";
                cmd.Parameters.AddWithValue("$a", account);
                cmd.Parameters.AddWithValue("$c", cutoff);
                var result = new List<StateSpan>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    bool ongoing = reader.IsDBNull(4);
                    long start = reader.GetInt64(3);
                    long end = ongoing ? 0 : reader.GetInt64(4);
                    result.Add(new StateSpan
                    {
                        SpanId = reader.GetInt64(0), Account = reader.GetString(1), State = reader.GetString(2),
                        StartAtMs = start,
                        EndAtMs = ongoing ? null : end,
                        DurMs = reader.GetInt64(5), SrcFile = reader.GetString(6),
                        IsOngoing = ongoing,
                        DurMsSoFar = ongoing ? Math.Max(0, now - start) : reader.GetInt64(5),
                    });
                }
                return (IReadOnlyList<StateSpan>)result;
            }, Array.Empty<StateSpan>(), ct);
        }

        public static Task<IReadOnlyList<RunRecord>> LoadOpenRunsAsync(
            string? account = null, CancellationToken ct = default)
            => Core.Value.EnqueueQuery<IReadOnlyList<RunRecord>>(db => ReadOpenRuns(db, account), Array.Empty<RunRecord>(), ct);

        internal static Task<IReadOnlyList<RunRecord>> LoadLegacyOpenRunsAsync(CancellationToken ct)
            => Core.Value.EnqueueQuery<IReadOnlyList<RunRecord>>(db => ReadOpenRuns(db, null, legacyOnly: true), Array.Empty<RunRecord>(), ct);

        /// <summary>
        /// 找该账号该组名「未关闭」的 run。
        ///
        /// ★★ t72 修复（实测：今天正在跑的「联机锄地-混合精英」被历史 END 锚点关掉）：
        ///
        ///   原实现只按 account+group_name 查，**完全不管时间**。
        ///   回填历史日志（11-20…11-25）时，扫到那些文件里「混合精英」的结束锚点，
        ///   EndGroup 在内存里找不到窗口 → 走 BackfillCloseAsync → 这里按名字查到
        ///   **今天** 08:32:20 那条 open 行 → 用历史的 endMs 把它关了（负时长被夹到 0，
        ///   状态 Interrupted）。而它其实一直在跑（日志 09:55 还在写该组）。
        ///
        ///   修法：加**时间窗口**约束 —— 只匹配 start_at_ms 落在 [fromMs, toMs) 的 open 行。
        ///   调用方（BackfillCloseAsync）用「源文件当天」作为窗口，
        ///   这样历史 END 只能关历史行，绝不可能误伤今天的运行。
        /// </summary>
        public static Task<RunRecord?> FindOpenRunAsync(
            string account, string groupName, CancellationToken ct = default,
            long fromMs = 0, long toMs = 0, long terminalMs = long.MaxValue)
        {
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(groupName))
                return Task.FromResult<RunRecord?>(null);
            return Core.Value.EnqueueQuery<RunRecord?>(db => ReadOpenRun(db, account, groupName, fromMs, toMs, terminalMs), null, ct);
        }

        internal static void CloseMatchingOpenRun(string account, string groupName, long fromMs, long toMs, RunClose close)
        {
            Core.Value.EnqueueWrite(db =>
            {
                var row = ReadOpenRun(db, account, groupName, fromMs, toMs, close.EndAtMs);
                if (row == null) return;
                WriteRunClose(db, close with
                {
                    RunId = row.RunId,
                    IsCrossDay = row.StartDay != close.EndDay,
                    Exp = row.Exp,
                    Mora = row.Mora,
                    Picks = row.Picks
                });
            });
        }

        private static RunRecord? ReadOpenRun(SqliteConnection db, string account, string groupName,
            long fromMs, long toMs, long terminalMs)
        {
            using var cmd = db.CreateCommand();
            // 时间窗口：fromMs<=start<toMs。传 0 表示不限（保持旧行为）。
            cmd.CommandText = RunColumns + @" WHERE account=$account COLLATE NOCASE
                    AND group_name=$group COLLATE NOCASE AND end_at_ms IS NULL
                    AND ($from = 0 OR start_at_ms >= $from)
                    AND ($to = 0 OR start_at_ms < $to)
                    AND start_at_ms <= $terminal
                    ORDER BY start_at_ms DESC LIMIT 1;";
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$group", groupName);
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            cmd.Parameters.AddWithValue("$terminal", terminalMs);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRun(reader) : null;
        }

        internal static Task<IReadOnlyList<RunRecord>> QueryRunDayAsync(string account, DateTime day)
            => Core.Value.EnqueueQuery<IReadOnlyList<RunRecord>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = RunItemColumns + $@" WHERE account=$a COLLATE NOCASE AND start_at_ms >= $lo AND start_at_ms < $hi AND {RecordedRun()}
                    ORDER BY start_at_ms,run_id;";
                Add(cmd,"$a",account); Add(cmd,"$lo",ToMs(day.Date)); Add(cmd,"$hi",ToMs(day.Date.AddDays(1)));
                return ReadRunList(cmd);
            }, Array.Empty<RunRecord>(), default);

        internal static Task<BgiNativeTasks.Archive?> QueryNativeTaskArchiveAsync(string account, string path)
            => Core.Value.EnqueueQuery<BgiNativeTasks.Archive?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT file_length,created_ticks,written_ticks,runs_json FROM bgi_native_task_index
                    WHERE account=$account AND file_path=$path";
                Add(cmd, "$account", account); Add(cmd, "$path", path);
                using var reader = cmd.ExecuteReader();
                return reader.Read() ? new(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)), reader.GetString(3)) : null;
            }, null, default);

        internal static void SaveNativeTaskArchive(string account, string path, DateTime day, BgiNativeTasks.Archive archive)
            => Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"INSERT INTO bgi_native_task_index(account,file_path,day,file_length,created_ticks,written_ticks,runs_json)
                    VALUES($account,$path,$day,$length,$created,$written,$json)
                    ON CONFLICT(account,file_path) DO UPDATE SET day=excluded.day,file_length=excluded.file_length,
                    created_ticks=excluded.created_ticks,written_ticks=excluded.written_ticks,runs_json=excluded.runs_json";
                Add(cmd, "$account", account); Add(cmd, "$path", path);
                Add(cmd, "$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                Add(cmd, "$length", archive.Revision.Length); Add(cmd, "$created", archive.Revision.CreatedTicks);
                Add(cmd, "$written", archive.Revision.WrittenTicks); Add(cmd, "$json", archive.RunsJson);
                cmd.ExecuteNonQuery();
            });

        internal sealed record LedgerWindow(string RunId, string GroupName, string RouteId, string RouteName,
            long Start, long End, string Kind = "", bool IsOpen = false, long DogfoodMora = 0);

        internal enum RouteCompletionKind { NamedTaskEnd, ExplicitRouteCompleted }
        internal enum TeleportStopKind { Failed, Retry, Interrupted }
        internal sealed record CombatWindow(long StartedAtMs, long? EndedAtMs, long? StoppedAtMs = null);
        internal sealed record TeleportWindow(long StartedAtMs, long? ArrivedAtMs, long? StoppedAtMs = null,
            TeleportStopKind? StopKind = null);
        internal sealed record ScriptTeleport(long End, long ArrivedAt, bool HasStart);
        internal sealed record RouteCombat(IReadOnlyList<CombatWindow> Points, long? TrackingStartedAtMs,
            long? CoopTrackingStartedAtMs, long? TerminatedAtMs, IReadOnlyList<TeleportWindow> Teleports,
            long? InitialTeleportStartedAtMs, long? InitialTeleportArrivedAtMs,
            long? CompletedAtMs, RouteCompletionKind? CompletionKind, long? CombatIntentAtMs = null,
            long? RoundStartedAtMs = null, bool TrackingInferredFromLoop = false, ScriptTeleport? FollowingScriptTeleport = null)
        {
            internal bool SawTrackingStart => TrackingStartedAtMs.HasValue;
            internal bool IsCoopTracking => CoopTrackingStartedAtMs.HasValue;
            internal bool IsCombatRoute => Points.Count != 0 || CombatIntentAtMs.HasValue;
            internal bool HasLogEvidence => SawTrackingStart || IsCombatRoute || TerminatedAtMs.HasValue || Teleports.Count != 0;
        }

        internal static void AddRouteEvidence(string routeId, long atMs, BgiRouteEvidenceKind kind, long sourcePos = long.MaxValue)
        {
            if (routeId.Length == 0 || atMs <= 0) return;
            Core.Value.EnqueueWrite(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT OR IGNORE INTO route_evidence(route_id,at_ms,source_pos,kind) VALUES($route,$at,$pos,$kind);";
                Add(cmd, "$route", routeId); Add(cmd, "$at", atMs); Add(cmd, "$pos", sourcePos); Add(cmd, "$kind", (int)kind);
                cmd.ExecuteNonQuery();
            });
        }

        internal static Task<Dictionary<string, RouteCombat>?> QueryRouteCombatAsync(string account, IReadOnlyList<LedgerWindow> routes)
        {
            if (routes.Count == 0) return Task.FromResult<Dictionary<string, RouteCombat>?>(new(StringComparer.Ordinal));
            return Core.Value.EnqueueQuery<Dictionary<string, RouteCombat>?>(db =>
            {
                var result = new Dictionary<string, RouteCombat>(StringComparer.Ordinal);
                var legacyCoop = new Dictionary<(string RunId, string Day), long?>();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT e.at_ms,e.kind,e.source_pos FROM route_evidence e JOIN route t ON t.route_id=e.route_id
                    JOIN run r ON r.run_id=t.run_id
                    WHERE e.route_id=$route AND r.account=$account COLLATE NOCASE
                    ORDER BY e.at_ms,e.source_pos,e.kind;
                    """;
                Add(cmd, "$account", account);
                var id = cmd.Parameters.AddWithValue("$route", "");
                cmd.Prepare();
                using var scriptActivity = PrepareFollowingScriptActivity(db, account);
                foreach (var route in routes)
                {
                    if (route.RouteId.Length == 0 || result.ContainsKey(route.RouteId)) continue;
                    id.Value = route.RouteId;
                    var facts = new List<(long Time, BgiRouteEvidenceKind Kind)>();
                    bool capturedTracking = false;
                    using (var reader = cmd.ExecuteReader())
                        while (reader.Read())
                        {
                            var kind = (BgiRouteEvidenceKind)reader.GetInt32(1);
                            facts.Add((reader.GetInt64(0), kind));
                            capturedTracking |= reader.GetInt64(2) != long.MaxValue &&
                                kind is BgiRouteEvidenceKind.Tracking or BgiRouteEvidenceKind.CoopTracking;
                        }
                    if (!capturedTracking)
                        facts = ReadLegacyRouteEvidence(db, account, route, legacyCoop).Concat(facts).Distinct().OrderBy(fact => fact.Time).ToList();
                    if (facts.Count == 0) continue;
                    var combat = BuildRouteCombat(facts);
                    if (!route.IsOpen && combat.SawTrackingStart && !combat.TrackingInferredFromLoop &&
                        combat.CompletedAtMs == route.End && combat.CompletionKind.HasValue)
                        combat = combat with { FollowingScriptTeleport = ReadFollowingScriptTeleport(scriptActivity, route) };
                    result.Add(route.RouteId, combat);
                }
                return result;
            }, null, default);
        }

        private static SqliteCommand PrepareFollowingScriptActivity(SqliteConnection db, string account)
        {
            var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH following AS (
                    SELECT s.start_at_ms,s.end_at_ms,s.src_file,r.account FROM route p
                    JOIN run r ON r.run_id=p.run_id
                    JOIN route s ON s.run_id=p.run_id AND s.kind='script' AND s.src_file=p.src_file
                    WHERE p.route_id=$route AND r.account=$account COLLATE NOCASE AND p.src_file<>''
                        AND s.start_at_ms>=p.end_at_ms AND s.start_at_ms<$next_second_end
                        AND s.end_at_ms>s.start_at_ms AND s.state='Finished'
                    LIMIT 2
                )
                SELECT f.end_at_ms,e.ts_ms,e.raw_text FROM following f
                JOIN raw_event e ON e.account=f.account AND e.src_file=f.src_file AND e.source_day=$day
                    AND e.ts_ms>=f.start_at_ms AND e.ts_ms<f.end_at_ms
                WHERE (SELECT count(*) FROM following)=1 AND (instr(e.raw_text,'战斗')>0 OR instr(e.raw_text,'传送')>0)
                ORDER BY e.ts_ms,e.chunk_offset,e.line_offset,e.raw_id;
                """;
            Add(cmd, "$route", "");
            Add(cmd, "$account", account);
            Add(cmd, "$day", "");
            Add(cmd, "$next_second_end", 0L);
            cmd.Prepare();
            return cmd;
        }

        private static ScriptTeleport? ReadFollowingScriptTeleport(SqliteCommand cmd, LedgerWindow route)
        {
            cmd.Parameters["$route"].Value = route.RouteId;
            cmd.Parameters["$day"].Value = DayOf(route.End);
            cmd.Parameters["$next_second_end"].Value = route.End - route.End % 1000 + 2000;
            bool started = false;
            bool interrupted = false;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                switch (BgiLogParser.RouteActivity(BgiLogParser.Body(reader.GetString(2))))
                {
                    case BgiRouteEvidenceKind.CombatIntent:
                    case BgiRouteEvidenceKind.CombatStart:
                        return null;
                    case BgiRouteEvidenceKind.TeleportStart:
                        started = true;
                        interrupted = false;
                        break;
                    case BgiRouteEvidenceKind.TeleportFailure:
                    case BgiRouteEvidenceKind.TeleportRetry:
                    case BgiRouteEvidenceKind.TeleportCancel:
                        interrupted = true;
                        break;
                    case BgiRouteEvidenceKind.TeleportArrival:
                        return interrupted ? null : new(reader.GetInt64(0), reader.GetInt64(1), started);
                }
            }
            return null;
        }

        private static RouteCombat BuildRouteCombat(List<(long Time, BgiRouteEvidenceKind Kind)> facts)
        {
            var fights = new List<CombatWindow>();
            var teleports = new List<TeleportWindow>();
            long? tracking = null, coop = null, termination = null, completion = null, initialStart = null, initialArrival = null;
            long? fight = null, teleport = null;
            long? intent = null, round = null;
            bool hasInitialTeleportFailure = false;
            bool trackingInferredFromLoop = false;
            RouteCompletionKind? completionKind = null;
            foreach (var (at, kind) in facts)
            {
                if (termination.HasValue) break;
                switch (kind)
                {
                    case BgiRouteEvidenceKind.CoopTracking:
                        coop ??= at;
                        tracking ??= at;
                        break;
                    case BgiRouteEvidenceKind.Tracking:
                        if (!tracking.HasValue || trackingInferredFromLoop)
                        {
                            tracking = at;
                            trackingInferredFromLoop = false;
                        }
                        break;
                    case BgiRouteEvidenceKind.InheritedTracking:
                        if (tracking.HasValue) break;
                        tracking = at;
                        trackingInferredFromLoop = true;
                        break;
                    case BgiRouteEvidenceKind.RoundStart:
                        round ??= at;
                        break;
                    case BgiRouteEvidenceKind.CombatIntent:
                        intent ??= at;
                        break;
                    case BgiRouteEvidenceKind.CombatStart:
                        if (teleport.HasValue) StopTeleport(at, TeleportStopKind.Interrupted);
                        fight ??= at;
                        break;
                    case BgiRouteEvidenceKind.CombatEnd:
                    case BgiRouteEvidenceKind.CombatStop:
                        if (fight is long started)
                        {
                            fights.Add(kind == BgiRouteEvidenceKind.CombatEnd ? new(started, at) : new(started, null, at));
                            fight = null;
                        }
                        break;
                    case BgiRouteEvidenceKind.TeleportStart:
                        if (teleport.HasValue && teleport != at) StopTeleport(at, TeleportStopKind.Interrupted);
                        teleport ??= at;
                        break;
                    case BgiRouteEvidenceKind.TeleportArrival:
                        if (tracking.HasValue && !fight.HasValue && fights.Count == 0 && !initialArrival.HasValue &&
                            (teleport.HasValue || !hasInitialTeleportFailure))
                        {
                            initialStart = teleport;
                            initialArrival = at;
                        }
                        if (teleport is long begun) teleports.Add(new(begun, at));
                        teleport = null;
                        break;
                    case BgiRouteEvidenceKind.TeleportFailure:
                    case BgiRouteEvidenceKind.TeleportRetry:
                    case BgiRouteEvidenceKind.TeleportCancel:
                        hasInitialTeleportFailure = true;
                        StopTeleport(at, kind == BgiRouteEvidenceKind.TeleportRetry ? TeleportStopKind.Retry :
                            kind == BgiRouteEvidenceKind.TeleportFailure ? TeleportStopKind.Failed : TeleportStopKind.Interrupted);
                        break;
                    case BgiRouteEvidenceKind.RouteCompleted:
                    case BgiRouteEvidenceKind.TrackingTaskEnded:
                        completion = at;
                        completionKind = kind == BgiRouteEvidenceKind.RouteCompleted
                            ? RouteCompletionKind.ExplicitRouteCompleted : RouteCompletionKind.NamedTaskEnd;
                        goto case BgiRouteEvidenceKind.RouteStop;
                    case BgiRouteEvidenceKind.RouteStop:
                        termination = at;
                        if (fight is long stopped) { fights.Add(new(stopped, null, at)); fight = null; }
                        StopTeleport(at, TeleportStopKind.Interrupted);
                        break;
                }
            }
            if (fight is long openFight) fights.Add(new(openFight, null));
            if (teleport is long openTeleport) teleports.Add(new(openTeleport, null));
            return new(fights, tracking, coop, termination, teleports, initialStart, initialArrival, completion, completionKind,
                intent, round, trackingInferredFromLoop);

            void StopTeleport(long at, TeleportStopKind why)
            {
                if (teleport is long started) teleports.Add(new(started, null, at, why));
                teleport = null;
            }
        }

        // Older databases archived selected anchors without binding them to a route ID. Only
        // inspect the indexed source window. A route-loop start can stand in for a missing
        // tracking line only when matching completion and execution progress close the loop.
        private static List<(long Time, BgiRouteEvidenceKind Kind)> ReadLegacyRouteEvidence(SqliteConnection db,
            string account, LedgerWindow route, Dictionary<(string RunId, string Day), long?> legacyCoop)
        {
            var facts = new List<(long Time, BgiRouteEvidenceKind Kind)>();
            if (route.Start >= route.End || route.Kind is not ("route" or "cd_line")) return facts;
            string day = DayOf(route.Start);
            long? tracking = null;
            bool trackingInferredFromLoop = false;
            bool loopProgress = false, loopSuccess = false, loopFailed = false;
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT e.ts_ms,e.raw_text,t.state FROM route t
                    JOIN run r ON r.run_id=t.run_id
                    JOIN raw_event e ON e.account=r.account AND e.src_file=t.src_file AND e.source_day=$day
                    WHERE t.route_id=$route AND r.account=$account COLLATE NOCASE AND t.src_file<>''
                        AND e.ts_ms BETWEEN $start AND $end
                        AND (instr(e.raw_text,'战斗')>0 OR instr(e.raw_text,'传送')>0 OR instr(e.raw_text,'地图追踪任务')>0
                             OR instr(e.raw_text,'脚本执行结束')>0 OR instr(e.raw_text,'条线路')>0 OR instr(e.raw_text,'已放弃')>0
                             OR instr(e.raw_text,'进入路线循环')>0)
                        AND NOT EXISTS (SELECT 1 FROM route other WHERE other.run_id=t.run_id AND other.kind=t.kind
                            AND other.route_id<>t.route_id AND other.src_file=t.src_file
                            AND e.ts_ms>=other.start_at_ms AND (other.end_at_ms IS NULL OR e.ts_ms<other.end_at_ms))
                        AND NOT EXISTS (SELECT 1 FROM run other WHERE other.account=r.account AND other.run_id<>r.run_id
                            AND {RecordedRun("other")} AND e.ts_ms>=other.start_at_ms AND (other.end_at_ms IS NULL OR e.ts_ms<other.end_at_ms))
                    ORDER BY e.ts_ms,e.chunk_offset,e.line_offset,e.raw_id;
                    """;
                Add(cmd, "$day", day); Add(cmd, "$route", route.RouteId); Add(cmd, "$account", account);
                Add(cmd, "$start", route.Start); Add(cmd, "$end", route.End);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    long at = reader.GetInt64(0);
                    string body = BgiLogParser.Body(reader.GetString(1));
                    if ((!tracking.HasValue || trackingInferredFromLoop) &&
                        BgiLogParser.IsNamedOutcome(BgiLogParser.MapTrackingStart.Match(body), route.RouteName))
                    {
                        tracking = at;
                        trackingInferredFromLoop = false;
                        facts.Clear();
                        facts.Add((at, BgiRouteEvidenceKind.Tracking));
                        continue;
                    }
                    if (!tracking.HasValue)
                    {
                        if (!route.IsOpen && at == route.Start &&
                            BgiLogParser.IsNamedOutcome(BgiLogParser.RouteLoopEnter.Match(body), route.RouteName))
                        {
                            tracking = at;
                            trackingInferredFromLoop = true;
                            facts.Add((at, BgiRouteEvidenceKind.InheritedTracking));
                        }
                        continue;
                    }
                    if (BgiLogParser.IsNamedOutcome(BgiLogParser.RouteIndexDone.Match(body), route.RouteName) ||
                        BgiLogParser.IsNamedOutcome(BgiLogParser.CdLineOk.Match(body), route.RouteName))
                    {
                        facts.Add((at, BgiRouteEvidenceKind.RouteCompleted));
                        loopSuccess |= at == route.End && reader.GetString(2) == "Finished";
                    }
                    else if (BgiLogParser.IsNamedOutcome(BgiLogParser.ScriptEndPlain.Match(body), route.RouteName))
                    {
                        facts.Add((at, reader.GetString(2) == "Finished" ? BgiRouteEvidenceKind.TrackingTaskEnded : BgiRouteEvidenceKind.RouteStop));
                        loopSuccess |= at == route.End && reader.GetString(2) == "Finished";
                    }
                    else if (BgiLogParser.IsNamedOutcome(BgiLogParser.RouteAbandoned.Match(body), route.RouteName))
                    {
                        facts.Add((at, BgiRouteEvidenceKind.RouteStop));
                        loopFailed = true;
                    }
                    else if (at < route.End && BgiLogParser.RouteActivity(body) is { } activity)
                    {
                        facts.Add((at, activity));
                        loopProgress |= activity is BgiRouteEvidenceKind.TeleportArrival or BgiRouteEvidenceKind.CombatStart;
                    }
                }
            }
            if (!tracking.HasValue) return facts;
            if (trackingInferredFromLoop && (!loopSuccess || !loopProgress || loopFailed)) return [];
            var key = (route.RunId, day);
            if (!legacyCoop.TryGetValue(key, out long? coopAt))
                legacyCoop[key] = coopAt = ReadLegacyCoopStart(db, account, route, day);
            if (coopAt <= tracking) facts.Add((tracking.Value, BgiRouteEvidenceKind.CoopTracking));
            return facts;
        }

        private static long? ReadLegacyCoopStart(SqliteConnection db, string account, LedgerWindow route, string day)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT e.ts_ms,e.raw_text FROM route t JOIN run r ON r.run_id=t.run_id
                JOIN raw_event e ON e.account=r.account AND e.src_file=t.src_file AND e.source_day=$day
                WHERE t.route_id=$route AND r.account=$account COLLATE NOCASE
                    AND e.ts_ms BETWEEN r.start_at_ms AND COALESCE(r.end_at_ms,$limit)
                    AND (instr(e.raw_text,'上报路线列表')>0 OR instr(e.raw_text,'联机状态')>0 OR instr(e.raw_text,'[多世界]')>0)
                ORDER BY e.ts_ms,e.chunk_offset,e.line_offset;
                """;
            Add(cmd, "$day", day); Add(cmd, "$route", route.RouteId); Add(cmd, "$account", account);
            Add(cmd, "$limit", ToMs(DateTimeOffset.FromUnixTimeMilliseconds(route.Start).LocalDateTime.Date.AddDays(1)));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (BgiLogParser.IsExplicitCoopRun(BgiLogParser.Body(reader.GetString(1)))) return reader.GetInt64(0);
            return null;
        }

        // Keep unfinished routes as attribution guards. In a closed run, an unfinished
        // sibling stops guarding once a later sibling with a recorded end starts.
        internal static Task<List<LedgerWindow>?> QueryLedgerWindowsAsync(string account, long lo, long hi,
            bool forIncrementalLinker = false, CancellationToken ct = default, bool includeDogfood = false,
            string? currentRunId = null, bool includeCdLines = false, bool includeRunHistory = false)
            => Core.Value.EnqueueQuery<List<LedgerWindow>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"SELECT run_id,group_name,'','',start_at_ms,COALESCE(end_at_ms,$hi),'',end_at_ms IS NULL,dogfood_mora FROM run
                    WHERE account=$a COLLATE NOCASE AND start_at_ms<$hi AND {RecordedRun()}
                    AND (end_at_ms>$lo OR (end_at_ms IS NULL AND ($incremental=1 OR run_id=$currentRun)))
                    UNION ALL SELECT r.run_id,r.group_name,t.route_id,t.name,t.start_at_ms,
                    COALESCE(t.end_at_ms, MIN(r.end_at_ms, COALESCE((
                        SELECT MIN(next.start_at_ms) FROM route next
                        WHERE next.run_id=t.run_id AND next.kind=t.kind AND next.parent_route_id IS t.parent_route_id
                            AND next.start_at_ms>t.start_at_ms AND next.end_at_ms>next.start_at_ms
                            AND {WithinRun("r", "next.start_at_ms")}
                    ),r.end_at_ms)),$hi),
                    t.kind,t.end_at_ms IS NULL,0 FROM route t
                    JOIN run r ON r.run_id=t.run_id WHERE r.account=$a COLLATE NOCASE
                    AND {WithinRun("r", "t.start_at_ms")} AND {RecordedRun("r")}
                    AND (t.kind='route' OR (($incremental=1 OR $cdLines=1) AND t.kind='cd_line')
                        OR ($dogfood=1 AND t.kind='script' AND instr(r.group_name,'狗粮')>0))
                    AND t.start_at_ms<$hi AND ((t.end_at_ms>t.start_at_ms AND (t.end_at_ms>$lo OR
                        ($runHistory=1 AND (r.end_at_ms>$lo OR (r.end_at_ms IS NULL AND ($incremental=1 OR r.run_id=$currentRun))))))
                        OR (t.end_at_ms IS NULL AND ($incremental=1 OR (r.run_id=$currentRun AND r.end_at_ms IS NULL))
                            AND (r.end_at_ms>$lo OR r.end_at_ms IS NULL)))
                    ORDER BY 5,1,3;";
                Add(cmd,"$a",account); Add(cmd,"$lo",lo); Add(cmd,"$hi",hi); Add(cmd,"$incremental",forIncrementalLinker ? 1 : 0);
                Add(cmd,"$dogfood",includeDogfood ? 1 : 0);
                Add(cmd,"$cdLines",includeCdLines ? 1 : 0);
                Add(cmd,"$runHistory",includeRunHistory ? 1 : 0);
                Add(cmd,"$currentRun",currentRunId ?? "");
                using var reader = cmd.ExecuteReader();
                var rows = new List<LedgerWindow>();
                while (reader.Read()) rows.Add(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),
                    reader.GetString(3),reader.GetInt64(4),reader.GetInt64(5),reader.GetString(6),reader.GetBoolean(7),reader.GetInt64(8)));
                return rows;
            }, null, ct);

        internal static Task<Dictionary<string, long>?> QueryInitialRouteTeleportsAsync(
            string account, IReadOnlyList<LedgerWindow> routes)
            => Core.Value.EnqueueQuery<Dictionary<string, long>?>(db =>
            {
                const long lookaheadMs = 15_000;
                var arrivals = new Dictionary<string, long>(StringComparer.Ordinal);
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT e.ts_ms,e.raw_text FROM route t JOIN raw_event e
                    ON e.src_file=t.src_file AND e.account=$account AND e.source_day=$day
                    WHERE t.route_id=$route AND e.ts_ms BETWEEN $start AND $end
                    ORDER BY e.ts_ms,e.chunk_offset,e.line_offset;";
                Add(cmd, "$account", account);
                var day = cmd.Parameters.AddWithValue("$day", "");
                var id = cmd.Parameters.AddWithValue("$route", "");
                var start = cmd.Parameters.AddWithValue("$start", 0L);
                var end = cmd.Parameters.AddWithValue("$end", 0L);
                cmd.Prepare();
                foreach (var route in routes)
                {
                    var localDay = DateTimeOffset.FromUnixTimeMilliseconds(route.Start).LocalDateTime.Date;
                    day.Value = localDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    id.Value = route.RouteId;
                    start.Value = route.Start;
                    end.Value = Math.Min(route.End - 1, route.Start + lookaheadMs);
                    bool tracking = false;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string line = reader.GetString(1).Trim();
                        if (BgiLogParser.IsRouteCombatStarted(line)) break;
                        if (BgiLogParser.IsNamedOutcome(BgiLogParser.MapTrackingStart.Match(line), route.RouteName))
                            tracking = true;
                        if (!tracking || !BgiLogParser.IsTeleportCompleted(line)) continue;
                        arrivals.Add(route.RouteId, reader.GetInt64(0));
                        break;
                    }
                }
                return arrivals;
            }, null, default);

        internal readonly record struct DogfoodTotals(long CalendarExp, long CalendarMora, long BusinessExp, long BusinessMora, long SoloExp, long SoloMora, long CoopExp, long CoopMora);
        internal sealed record CoopDogfoodGain(long CompletedAtMs, string Mode, long Experience, long Mora);
        private const string DogfoodSolo = """
            EXISTS(SELECT 1 FROM route WHERE route.run_id=run.run_id AND kind='script'
                AND name IN ('AAA狗粮批发','AAA-Artifacts-Bulk-Supply'))
            """;
        private const string DogfoodCoop = """
            (round_index>0 OR EXISTS(SELECT 1 FROM route WHERE route.run_id=run.run_id AND kind='script'
                AND name IN ('AAA狗粮联机团购','ArtifactsGroupPurchasing')))
            """;

        internal static Task<IReadOnlyList<CoopDogfoodGain>?> ReadCoopDogfoodGainsAsync(string account,
            long bindingStartMs, long afterMs, string afterMode, long finishedByMs, CancellationToken ct)
            => Core.Value.EnqueueQuery<IReadOnlyList<CoopDogfoodGain>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"WITH tagged AS (
                        SELECT end_at_ms,dogfood_exp,dogfood_mora,{DogfoodSolo} AS solo,{DogfoodCoop} AS coop
                        FROM run WHERE account=$account COLLATE NOCASE AND end_at_ms BETWEEN $after AND $until
                            AND state='Finished' AND start_at_ms>=$bindingStart AND end_at_ms>start_at_ms
                            AND dogfood_exp BETWEEN 0 AND 1000000000 AND dogfood_mora BETWEEN 0 AND 1000000000
                            AND (dogfood_exp>0 OR dogfood_mora>0) AND {RecordedRun()}),
                    qualified AS (
                        SELECT end_at_ms,dogfood_exp,dogfood_mora,CASE WHEN solo THEN 'solo' ELSE 'coop' END AS mode
                        FROM tagged WHERE solo<>coop)
                    SELECT end_at_ms,mode,min(dogfood_exp),min(dogfood_mora) FROM qualified
                    WHERE (end_at_ms,mode)>($after,$mode)
                    GROUP BY end_at_ms,mode
                    HAVING min(dogfood_exp)=max(dogfood_exp) AND min(dogfood_mora)=max(dogfood_mora)
                    ORDER BY end_at_ms,mode LIMIT 32";
                Add(cmd, "$account", account);
                Add(cmd, "$bindingStart", bindingStartMs);
                Add(cmd, "$after", afterMs);
                Add(cmd, "$until", finishedByMs);
                Add(cmd, "$mode", afterMode);
                var result = new List<CoopDogfoodGain>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
                return result;
            }, null, ct);

        internal static Task<Dictionary<string, DogfoodTotals>?> QueryDogfoodTotalsAsync(DateTime calendarDay, DateTime businessStart)
        {
            long calendarFrom = ToMs(calendarDay.Date);
            long businessFrom = ToMs(businessStart);
            long businessUntil = ToMs(businessStart.AddDays(1));
            return Core.Value.EnqueueQuery<Dictionary<string, DogfoodTotals>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"WITH dogfood AS (
                        SELECT account,dogfood_exp,dogfood_mora,COALESCE(end_at_ms,start_at_ms) AS at_ms,
                               {DogfoodSolo} AS solo,{DogfoodCoop} AS coop
                        FROM run
                        WHERE (dogfood_exp>0 OR dogfood_mora>0))
                    SELECT account,
                        SUM(CASE WHEN at_ms >= $calendarFrom THEN dogfood_exp ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $calendarFrom THEN dogfood_mora ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil THEN dogfood_exp ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil THEN dogfood_mora ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil AND solo AND NOT coop THEN dogfood_exp ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil AND solo AND NOT coop THEN dogfood_mora ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil AND coop AND NOT solo THEN dogfood_exp ELSE 0 END),
                        SUM(CASE WHEN at_ms >= $businessFrom AND at_ms < $businessUntil AND coop AND NOT solo THEN dogfood_mora ELSE 0 END)
                    FROM dogfood WHERE at_ms >= $earliest
                    GROUP BY account COLLATE NOCASE";
                Add(cmd, "$calendarFrom", calendarFrom);
                Add(cmd, "$businessFrom", businessFrom);
                Add(cmd, "$businessUntil", businessUntil);
                Add(cmd, "$earliest", Math.Min(calendarFrom, businessFrom));
                var totals = new Dictionary<string, DogfoodTotals>(StringComparer.OrdinalIgnoreCase);
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) totals[reader.GetString(0)] = new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8));
                return totals;
            }, null, default);
        }

        public static Task<IReadOnlyList<RunRecord>> QueryRunsAsync(
            string account, int days = 1, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account)) return Task.FromResult<IReadOnlyList<RunRecord>>(Array.Empty<RunRecord>());
            long cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 365)).ToUnixTimeMilliseconds();
            return Core.Value.EnqueueQuery<IReadOnlyList<RunRecord>>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = RunItemColumns + $@" WHERE account=$account COLLATE NOCASE AND {RecordedRun()}
                    AND COALESCE(end_at_ms,start_at_ms) >= $cutoff
                    ORDER BY COALESCE(end_at_ms,start_at_ms) DESC;";
                cmd.Parameters.AddWithValue("$account", account);
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                return ReadRunList(cmd);
            }, Array.Empty<RunRecord>(), ct);
        }

        internal static Task<IReadOnlyList<RunRecord>?> QueryCalendarRunsAsync(string account, DateTime day)
        {
            long from = new DateTimeOffset(day.Date).ToUnixTimeMilliseconds();
            long until = new DateTimeOffset(day.Date.AddDays(1)).ToUnixTimeMilliseconds();
            return Core.Value.EnqueueQuery<IReadOnlyList<RunRecord>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = RunItemColumns + $@" WHERE account=$account COLLATE NOCASE AND {RecordedRun()}
                    AND start_at_ms < $until AND COALESCE(end_at_ms,start_at_ms) >= $from
                    ORDER BY start_at_ms DESC, end_at_ms DESC, run_id;";
                Add(cmd, "$account", account); Add(cmd, "$from", from); Add(cmd, "$until", until);
                return ReadRunList(cmd);
            }, null, default);
        }

        /// <summary>按 run_id 精确取一行（只读查询门面，供 /api/bgi/runs/detail 用）；取不到返回 null。</summary>
        public static Task<RunRecord?> FindRunAsync(string runId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(runId)) return Task.FromResult<RunRecord?>(null);
            return Core.Value.EnqueueQuery<RunRecord?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = RunItemColumns + $" WHERE run_id=$id AND {RecordedRun()} LIMIT 1;";
                cmd.Parameters.AddWithValue("$id", runId);
                using var reader = cmd.ExecuteReader();
                return reader.Read() ? ReadRun(reader) : null;
            }, null, ct);
        }

        public static Task<IReadOnlyList<RouteRecord>> QueryRoutesAsync(string runId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(runId)) return Task.FromResult<IReadOnlyList<RouteRecord>>(Array.Empty<RouteRecord>());
            return Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"WITH route_picks AS (
                    SELECT t.*, CASE WHEN json_valid(t.pick_detail)
                        THEN json_extract(pick_detail,'$.{BgiLogParser.Investigation}') END AS investigations
                    FROM route t JOIN run r ON r.run_id=t.run_id
                    WHERE t.run_id=$id AND {WithinRun("r", "t.start_at_ms")}
                )
                SELECT route_id,run_id,kind,name,parent_route_id,start_at_ms,end_at_ms,dur_ms,state,
                    MAX(0,pick_count-COALESCE(investigations,0)),
                    CASE WHEN investigations IS NOT NULL THEN json_remove(pick_detail,'$.{BgiLogParser.Investigation}') ELSE pick_detail END,
                    src_file,MAX(0,picked-COALESCE(investigations,0)),skipped,no_target,outcome_detail
                FROM route_picks ORDER BY start_at_ms,kind,name;";
                cmd.Parameters.AddWithValue("$id", runId);
                var result = new List<RouteRecord>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) result.Add(ReadRoute(reader));
                ExplainHistoricalRouteOutcomes(db, runId, result);
                return (IReadOnlyList<RouteRecord>)result;
            }, Array.Empty<RouteRecord>(), ct);
        }

        private static void ExplainHistoricalRouteOutcomes(SqliteConnection db, string runId, List<RouteRecord> routes)
        {
            var candidates = routes.Where(route => route.EndAtMs.HasValue &&
                ((route.OutcomeDetail.Length == 0 && route.State is "Failed" or "Interrupted")
                    || route.OutcomeDetail == BgiLogParser.UnconfirmedTeleportRetry)).ToArray();
            if (candidates.Length == 0) return;

            using var run = db.CreateCommand();
            run.CommandText = "SELECT account,end_at_ms,state,detail FROM run WHERE run_id=$id;";
            Add(run, "$id", runId);
            string account, groupState, groupDetail;
            long? groupEnd;
            using (var reader = run.ExecuteReader())
            {
                if (!reader.Read()) return;
                account = reader.GetString(0);
                groupEnd = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                groupState = reader.GetString(2);
                groupDetail = reader.GetString(3);
            }

            var failedIds = candidates.Where(route => route.State == "Failed" ||
                route.OutcomeDetail == BgiLogParser.UnconfirmedTeleportRetry)
                .Select(route => route.RouteId).ToHashSet(StringComparer.Ordinal);
            var errorEvidence = new Dictionary<string, (bool Fatal, long? LastRetry)>(StringComparer.Ordinal);
            if (failedIds.Count > 0)
            {
                using var errors = db.CreateCommand();
                errors.CommandText = $@"SELECT e.route_id,e.message,e.ts_ms FROM err e JOIN run r ON r.run_id=e.run_id
WHERE e.run_id=$id AND e.route_id IS NOT NULL AND {WithinRun("r", "e.ts_ms")};";
                Add(errors, "$id", runId);
                using var reader = errors.ExecuteReader();
                while (reader.Read())
                {
                    string id = reader.GetString(0);
                    if (!failedIds.Contains(id)) continue;
                    string message = reader.GetString(1);
                    errorEvidence.TryGetValue(id, out var evidence);
                    if (BgiLogParser.IsTeleportRetry(message))
                        evidence.LastRetry = Math.Max(evidence.LastRetry ?? 0, reader.GetInt64(2));
                    else if (!BgiLogParser.IsMissingRequiredRole(message))
                        evidence.Fatal = true;
                    errorEvidence[id] = evidence;
                }
            }

            foreach (var route in candidates)
            {
                long end = route.EndAtMs!.Value;
                var next = routes.FirstOrDefault(r => r.StartAtMs > route.StartAtMs
                    && r.StartAtMs >= end && r.State != "Skipped" && r.SrcFile == route.SrcFile);
                if (errorEvidence.TryGetValue(route.RouteId, out var errors) && !errors.Fatal)
                {
                    ReadHistoricalRouteOutcome(db, account, route, end, next, errors.LastRetry);
                }
                if (route.State == "Interrupted" && route.OutcomeDetail.Length == 0)
                {
                    route.OutcomeDetail = end == groupEnd ? groupState switch
                    {
                        "Cancelled" => "配置组已取消，路线缺少结束日志",
                        "Failed" => "配置组执行失败，路线缺少结束日志",
                        "Finished" => "配置组已结束，路线缺少结束日志",
                        _ => groupDetail.Length > 0 ? groupDetail : "配置组中断，路线缺少结束日志",
                    } : next != null
                        ? $"路线缺少结束日志，随后开始「{next.Name}」"
                        : "路线缺少结束日志";
                }
            }
        }

        private static void ReadHistoricalRouteOutcome(SqliteConnection db, string account, RouteRecord route,
            long end, RouteRecord? next, long? lastRetry)
        {
            route.State = "Interrupted";
            route.OutcomeDetail = lastRetry.HasValue ? BgiLogParser.UnconfirmedTeleportRetry : "";
            if (!BgiLogParser.TryFileDate(route.SrcFile, out var day)) return;
            // BGI can emit the named completion after the ScriptService end message. Keep the
            // short lookahead inside this execution. Different routes can share one timestamp.
            long nextBoundary = next?.StartAtMs ?? long.MaxValue;
            if (next != null && string.Equals(next.Name, route.Name, StringComparison.OrdinalIgnoreCase))
                nextBoundary--;
            long until = Math.Max(end, Math.Min(end + 1_000, nextBoundary));
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT ts_ms,raw_text FROM raw_event
                WHERE account=$account AND src_file=$file AND source_day=$day AND ts_ms BETWEEN $from AND $until
                    AND (instr(anchor,'script_end')>0 OR instr(anchor,'route_index')>0
                        OR instr(anchor,'cd_line')>0 OR instr(anchor,'route_abandoned')>0
                        OR instr(anchor,'teleport_completed')>0)
                ORDER BY ts_ms,chunk_offset,line_offset;";
            Add(cmd, "$account", account); Add(cmd, "$file", route.SrcFile);
            Add(cmd, "$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Add(cmd, "$from", lastRetry.HasValue ? route.StartAtMs : end); Add(cmd, "$until", until);
            bool genericEnd = false, explicitEnd = false, teleportCompleted = false;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long ts = reader.GetInt64(0);
                string line = reader.GetString(1);
                var abandoned = BgiLogParser.RouteAbandoned.Match(line);
                if (abandoned.Success && (ts <= end || abandoned.Groups["name"].Success)
                    && (!abandoned.Groups["name"].Success || BgiLogParser.IsNamedOutcome(abandoned, route.Name)))
                {
                    route.State = "Failed";
                    route.OutcomeDetail = line;
                    return;
                }
                if (ts == end && BgiLogParser.IsNamedOutcome(BgiLogParser.ScriptEndPlain.Match(line), route.Name))
                    genericEnd = true;
                if (ts >= end && (BgiLogParser.IsNamedOutcome(BgiLogParser.RouteIndexDone.Match(line), route.Name)
                    || BgiLogParser.IsNamedOutcome(BgiLogParser.CdLineOk.Match(line), route.Name)))
                    explicitEnd = true;
                if (ts > lastRetry && ts <= end && BgiLogParser.IsTeleportCompleted(line))
                    teleportCompleted = true;
            }

            if (explicitEnd || (genericEnd && (!lastRetry.HasValue || teleportCompleted)))
            {
                route.State = "Finished";
                route.OutcomeDetail = lastRetry.HasValue
                    ? teleportCompleted ? "传送重试成功，路线已完成" : "传送报错后路线已完成"
                    : "";
            }
        }

        public static Task<IReadOnlyList<ErrorRecord>> QueryErrorsAsync(string runId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(runId)) return Task.FromResult<IReadOnlyList<ErrorRecord>>(Array.Empty<ErrorRecord>());
            return Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"SELECT e.err_id,e.run_id,e.route_id,e.ts_ms,e.level,e.exception_type,e.message,e.detail,e.source,e.content_hash,e.src_file
FROM err e JOIN run r ON r.run_id=e.run_id
WHERE e.run_id=$id AND {WithinRun("r", "e.ts_ms")} ORDER BY e.ts_ms,e.err_id;";
                cmd.Parameters.AddWithValue("$id", runId);
                var result = new List<ErrorRecord>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add(ReadError(reader));
                return (IReadOnlyList<ErrorRecord>)result;
            }, Array.Empty<ErrorRecord>(), ct);
        }

        internal static Task<Dictionary<string, int>?> QueryRunErrorCountsAsync(IReadOnlyList<RunRecord> runs)
        {
            if (runs.Count == 0) return Task.FromResult<Dictionary<string, int>?>(new());

            var ids = System.Text.Json.JsonSerializer.Serialize(runs.Select(run => run.RunId));
            return Core.Value.EnqueueQuery<Dictionary<string, int>?>(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"SELECT e.run_id, COUNT(*) FROM err e JOIN run r ON r.run_id=e.run_id
                    WHERE e.run_id IN (SELECT value FROM json_each($ids)) AND {WithinRun("r", "e.ts_ms")}
                    GROUP BY e.run_id;";
                Add(cmd, "$ids", ids);
                using var reader = cmd.ExecuteReader();
                var result = new Dictionary<string, int>(StringComparer.Ordinal);
                while (reader.Read()) result.Add(reader.GetString(0), reader.GetInt32(1));
                return result;
            }, null, default);
        }

        public static Task<IReadOnlyList<RunGroupSummary>> QueryGroupsAsync(
            string account, int days = 7, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(account)) return Task.FromResult<IReadOnlyList<RunGroupSummary>>(Array.Empty<RunGroupSummary>());
            long cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 365)).ToUnixTimeMilliseconds();
            return Core.Value.EnqueueQuery(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $@"SELECT group_name,COUNT(*) AS runs,
                    SUM(CASE WHEN state IN ('Failed','Cancelled')
                        OR (state='Interrupted' AND COALESCE(detail,'') NOT LIKE $hotkeyInterrupt
                            AND COALESCE(detail,'') NOT LIKE $teaBagInterrupt)
                        THEN 1 ELSE 0 END) AS failures,
                    CAST(ROUND(AVG(exp)) AS INTEGER),CAST(ROUND(AVG(mora)) AS INTEGER),
                    SUM(exp),SUM(mora),SUM({RunItemPickCount}),SUM(dur_ms),MAX(end_at_ms)
                    FROM run WHERE account=$account COLLATE NOCASE AND {RecordedRun()}
                    AND COALESCE(end_at_ms,start_at_ms) >= $cutoff
                    GROUP BY group_name COLLATE NOCASE
                    ORDER BY failures DESC,group_name COLLATE NOCASE;";
                cmd.Parameters.AddWithValue("$account", account);
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                cmd.Parameters.AddWithValue("$hotkeyInterrupt", BgiLogParser.HotkeyInterruption + "%");
                cmd.Parameters.AddWithValue("$teaBagInterrupt", BgiLogParser.TeaBagInterruption + "%");
                var result = new List<RunGroupSummary>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add(new RunGroupSummary
                {
                    Group = reader.GetString(0), Runs = reader.GetInt32(1), Failures = reader.GetInt32(2),
                    AvgExp = reader.GetInt64(3), AvgMora = reader.GetInt64(4),
                    TotalExp = reader.GetInt64(5), TotalMora = reader.GetInt64(6),
                    TotalPicks = reader.GetInt64(7), TotalDurMs = reader.GetInt64(8),
                    LastEndAtMs = reader.IsDBNull(9) ? null : reader.GetInt64(9)
                });
                return (IReadOnlyList<RunGroupSummary>)result;
            }, Array.Empty<RunGroupSummary>(), ct);
        }

        /// <summary>异步入队清理；days 小于 1 取默认 7，最大 365。</summary>
        public static void PurgeOlderThan(int days)
            => Core.Value.EnqueueWrite(db => Purge(db, days, DateTimeOffset.UtcNow));

        public static Task<int> PurgeOlderThanAsync(int days, CancellationToken ct = default)
            => Core.Value.EnqueueQuery(db => Purge(db, days, DateTimeOffset.UtcNow), 0, ct);

        /// <summary>
        /// t49 存储策略A：删除无锚点且非错误/警告的 raw_event 噪音行，并 VACUUM 收缩文件。
        /// 返回删除行数；VACUUM 必须在事务外执行（用 EnqueueWrite 在单线程队列里串行跑）。
        /// ★ 只影响 raw_event 噪音行，绝不触碰 run/route/err/pick_event 结构化数据。
        /// </summary>
        public static Task<long> PurgeNoiseRawEventsAsync(CancellationToken ct = default)
            => Core.Value.EnqueueQuery(db =>
            {
                long deleted = 0;
                using (var tx = db.BeginTransaction())
                using (var del = db.CreateCommand())
                {
                    del.Transaction = tx;
                    deleted = DeleteRawWithRevision(del, "anchor='' AND level NOT IN ('ERR','WRN','FTL')");
                    tx.Commit();
                }
                // ★ SQLite 删除行不自动缩文件，必须 VACUUM（事务外）。
                //   EnqueueWrite 的写循环不在显式事务里，直接执行即可。
                using (var vac = db.CreateCommand())
                {
                    vac.CommandText = "VACUUM;";
                    vac.ExecuteNonQuery();
                }
                return deleted;
            }, 0L, ct);

        /// <summary>等待此前已接受的操作完成；拒绝、不可用或写入失败均显式失败。</summary>
        public static Task FlushAsync(CancellationToken ct = default)
            => Core.Value.FlushAsync(ct);

        /// <summary>故障修复后显式重连；普通写入/查询不会自动刷错误日志。</summary>
        public static void RetryDatabase() => Core.Value.Retry();

        private static long ToMs(DateTime at) => new DateTimeOffset(at.ToUniversalTime()).ToUnixTimeMilliseconds();

        private static string DayOf(long ms)
            => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Apply the owning run's bounds to legacy projections while keeping raw evidence intact.
        private static string WithinRun(string run, string ts)
            => $"({ts}>={run}.start_at_ms AND ({run}.end_at_ms IS NULL OR {ts}<={run}.end_at_ms))";

        // Older collectors projected unmatched terminal anchors as synthetic zero-length runs.
        private static string RecordedRun(string run = "run")
            => $"({run}.end_at_ms IS NULL OR {run}.end_at_ms<>{run}.start_at_ms OR {run}.is_backfilled=0"
               + $" OR instr({run}.detail,'（缺开始事件，ghost）')=0)";

        // Older replays could also corrupt the stored total. Use the in-window facts when that occurred.
        private static readonly string RunItemPickCount = $@"CASE WHEN EXISTS (SELECT 1 FROM pick_event p
            WHERE p.run_id=run.run_id AND NOT {WithinRun("run", "p.ts_ms")})
            THEN (SELECT COUNT(*) FROM pick_event p WHERE p.run_id=run.run_id AND p.kind='picked'
                AND p.item<>'{BgiLogParser.Investigation}' AND {WithinRun("run", "p.ts_ms")})
            ELSE MAX(0,picks-(SELECT COUNT(*) FROM pick_event p WHERE p.run_id=run.run_id
                AND p.kind='picked' AND p.item='{BgiLogParser.Investigation}')) END";
        private const string RunColumnsBeforePicks = @"SELECT run_id,account,group_name,start_at_ms,end_at_ms,dur_ms,state,
            script_count,exp,mora,";
        private const string RunColumnsAfterPicks = @",src_file_start,src_file_end,start_day,end_day,is_cross_day,is_backfilled,detail,
            planned_routes,day_split,pick_unattributed,round_index,round_total,round_host,round_count,dogfood_exp,dogfood_mora,
            dogfood_gain_state FROM run";
        private const string RunColumns = RunColumnsBeforePicks + "picks" + RunColumnsAfterPicks;
        private static readonly string RunItemColumns = RunColumnsBeforePicks + RunItemPickCount + RunColumnsAfterPicks;

        private static List<RunRecord> ReadOpenRuns(SqliteConnection db, string? account, bool legacyOnly = false)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = RunColumns + " WHERE end_at_ms IS NULL";
            if (!string.IsNullOrWhiteSpace(account))
            {
                cmd.CommandText += " AND account=$account COLLATE NOCASE";
                cmd.Parameters.AddWithValue("$account", account);
            }
            if (legacyOnly) cmd.CommandText += " AND NOT EXISTS (SELECT 1 FROM bgi_ingest_progress p WHERE p.open_run_id=run.run_id)";
            cmd.CommandText += " ORDER BY account,start_at_ms;";
            return ReadRunList(cmd);
        }

        private static List<RunRecord> ReadRunList(SqliteCommand cmd)
        {
            var result = new List<RunRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result.Add(ReadRun(reader));
            return result;
        }

        private static RunRecord ReadRun(SqliteDataReader r) => new()
        {
            RunId = r.GetString(0), Account = r.GetString(1), GroupName = r.GetString(2),
            StartAtMs = r.GetInt64(3), EndAtMs = r.IsDBNull(4) ? null : r.GetInt64(4),
            DurMs = r.GetInt64(5), State = r.GetString(6), ScriptCount = r.GetInt32(7),
            Exp = r.GetInt64(8), Mora = r.GetInt64(9), Picks = r.GetInt32(10),
            SrcFileStart = r.GetString(11), SrcFileEnd = r.GetString(12),
            StartDay = r.GetString(13), EndDay = r.GetString(14),
            IsCrossDay = r.GetInt64(15) != 0, IsBackfilled = r.GetInt64(16) != 0, Detail = r.GetString(17),
            PlannedRoutes = r.FieldCount > 18 && !r.IsDBNull(18) ? r.GetInt32(18) : 0,
            DaySplit = r.FieldCount > 19 && !r.IsDBNull(19) && r.GetInt64(19) != 0,
            PickUnattributed = r.FieldCount > 20 && !r.IsDBNull(20) ? r.GetInt32(20) : 0,
            RoundIndex = r.FieldCount > 21 && !r.IsDBNull(21) ? r.GetInt32(21) : 0,
            RoundTotal = r.FieldCount > 22 && !r.IsDBNull(22) ? r.GetInt32(22) : 0,
            RoundHost = r.FieldCount > 23 && !r.IsDBNull(23) ? r.GetString(23) : "",
            RoundCount = r.FieldCount > 24 && !r.IsDBNull(24) ? r.GetInt32(24) : 0,
            DogfoodExp = r.FieldCount > 25 && !r.IsDBNull(25) ? r.GetInt64(25) : 0,
            DogfoodMora = r.FieldCount > 26 && !r.IsDBNull(26) ? r.GetInt64(26) : 0,
            DogfoodGains = r.FieldCount > 27 && !r.IsDBNull(27) ? (DogfoodGainState)r.GetInt32(27) : 0,
        };

        private static RouteRecord ReadRoute(SqliteDataReader r) => new()
        {
            RouteId = r.GetString(0), RunId = r.GetString(1), Kind = r.GetString(2), Name = r.GetString(3),
            ParentRouteId = r.IsDBNull(4) ? null : r.GetString(4), StartAtMs = r.GetInt64(5),
            EndAtMs = r.IsDBNull(6) ? null : r.GetInt64(6), DurMs = r.GetInt64(7), State = r.GetString(8),
            PickCount = r.GetInt32(9), PickDetail = r.GetString(10), SrcFile = r.GetString(11),
            Picked = r.FieldCount > 12 && !r.IsDBNull(12) ? r.GetInt32(12) : 0,
            Skipped = r.FieldCount > 13 && !r.IsDBNull(13) ? r.GetInt32(13) : 0,
            NoTarget = r.FieldCount > 14 && !r.IsDBNull(14) ? r.GetInt32(14) : 0,
            OutcomeDetail = r.GetString(15)
        };

        private static ErrorRecord ReadError(SqliteDataReader r)
        {
            string message = r.GetString(6);
            return new ErrorRecord
            {
                ErrId = r.GetInt64(0), RunId = r.GetString(1), RouteId = r.IsDBNull(2) ? null : r.GetString(2),
                TsMs = r.GetInt64(3), Level = r.GetString(4), ExceptionType = r.GetString(5),
                Message = message, Kind = BgiLogParser.ErrorKind(message, r.GetString(7)),
                RequiredRoles = BgiLogParser.RequiredRoleNames(message),
                Detail = r.GetString(7), Source = r.GetString(8), ContentHash = r.GetString(9), SrcFile = r.GetString(10)
            };
        }

        private static void WriteRun(SqliteConnection db, RunRecord row)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"INSERT OR IGNORE INTO run
                (run_id,account,group_name,start_at_ms,end_at_ms,dur_ms,state,script_count,exp,mora,picks,
                 src_file_start,src_file_end,start_day,end_day,is_cross_day,is_backfilled,detail,
                 planned_routes,day_split,pick_unattributed,
                 round_index,round_total,round_host,round_count,dogfood_exp,dogfood_mora)
                VALUES($id,$account,$group,$start,$end,$dur,$state,$scripts,$exp,$mora,$picks,
                 $srcStart,$srcEnd,$startDay,$endDay,$cross,$backfilled,$detail,
                 $planned,$daySplit,$pickUnattr,
                 $rdIdx,$rdTotal,$rdHost,$rdCount,$dfExp,$dfMora);";
            Add(cmd,"$id",row.RunId); Add(cmd,"$account",row.Account); Add(cmd,"$group",row.GroupName);
            Add(cmd,"$start",row.StartAtMs); Add(cmd,"$end",row.EndAtMs); Add(cmd,"$dur",row.DurMs);
            Add(cmd,"$state",row.State); Add(cmd,"$scripts",row.ScriptCount); Add(cmd,"$exp",row.Exp);
            Add(cmd,"$mora",row.Mora); Add(cmd,"$picks",row.Picks); Add(cmd,"$srcStart",row.SrcFileStart);
            Add(cmd,"$srcEnd",row.SrcFileEnd); Add(cmd,"$startDay",row.StartDay); Add(cmd,"$endDay",row.EndDay);
            Add(cmd,"$cross",row.IsCrossDay ? 1 : 0); Add(cmd,"$backfilled",row.IsBackfilled ? 1 : 0);
            Add(cmd,"$planned",row.PlannedRoutes); Add(cmd,"$daySplit",row.DaySplit ? 1 : 0);
            Add(cmd,"$pickUnattr",row.PickUnattributed);
            Add(cmd,"$rdIdx",row.RoundIndex); Add(cmd,"$rdTotal",row.RoundTotal);
            Add(cmd,"$rdHost",row.RoundHost); Add(cmd,"$rdCount",row.RoundCount);
            Add(cmd,"$dfExp",row.DogfoodExp); Add(cmd,"$dfMora",row.DogfoodMora);
            Add(cmd,"$detail",row.Detail); cmd.ExecuteNonQuery();
        }

        private static void WriteRoute(SqliteConnection db, RouteRecord row)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"INSERT INTO route
                (route_id,run_id,kind,name,parent_route_id,start_at_ms,end_at_ms,dur_ms,state,pick_count,pick_detail,src_file,
                 picked,skipped,no_target,outcome_detail)
                VALUES($id,$run,$kind,$name,$parent,$start,$end,$dur,$state,$picks,$pickDetail,$src,
                 $pickedCnt,$skippedCnt,$noTargetCnt,$outcome)
                ON CONFLICT(route_id) DO UPDATE SET
                    end_at_ms=COALESCE(route.end_at_ms,excluded.end_at_ms),
                    dur_ms=CASE WHEN route.end_at_ms IS NULL THEN excluded.dur_ms ELSE route.dur_ms END,
                    state=CASE WHEN route.end_at_ms IS NULL THEN excluded.state ELSE route.state END,
                    pick_count=CASE WHEN route.end_at_ms IS NULL THEN excluded.pick_count ELSE route.pick_count END,
                    pick_detail=CASE WHEN route.end_at_ms IS NULL THEN excluded.pick_detail ELSE route.pick_detail END,
                    src_file=CASE WHEN route.end_at_ms IS NULL THEN excluded.src_file ELSE route.src_file END,
                    picked=CASE WHEN route.end_at_ms IS NULL THEN excluded.picked ELSE route.picked END,
                    skipped=CASE WHEN route.end_at_ms IS NULL THEN excluded.skipped ELSE route.skipped END,
                    no_target=CASE WHEN route.end_at_ms IS NULL THEN excluded.no_target ELSE route.no_target END,
                    outcome_detail=CASE WHEN route.end_at_ms IS NULL THEN excluded.outcome_detail ELSE route.outcome_detail END;";
            Add(cmd,"$id",row.RouteId); Add(cmd,"$run",row.RunId); Add(cmd,"$kind",row.Kind);
            Add(cmd,"$name",row.Name); Add(cmd,"$parent",row.ParentRouteId); Add(cmd,"$start",row.StartAtMs);
            Add(cmd,"$end",row.EndAtMs); Add(cmd,"$dur",row.DurMs); Add(cmd,"$state",row.State);
            Add(cmd,"$picks",row.PickCount); Add(cmd,"$pickDetail",row.PickDetail); Add(cmd,"$src",row.SrcFile);
            Add(cmd,"$outcome",row.OutcomeDetail);
            Add(cmd,"$pickedCnt",row.Picked); Add(cmd,"$skippedCnt",row.Skipped); Add(cmd,"$noTargetCnt",row.NoTarget);
            cmd.ExecuteNonQuery();
        }

        private static bool WriteError(SqliteConnection db, ErrorRecord row)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"INSERT OR IGNORE INTO err
                (run_id,route_id,ts_ms,level,exception_type,message,detail,source,content_hash,src_file)
                VALUES($run,$route,$ts,$level,$type,$message,$detail,$source,$hash,$src);";
            Add(cmd,"$run",row.RunId); Add(cmd,"$route",row.RouteId); Add(cmd,"$ts",row.TsMs);
            Add(cmd,"$level",row.Level); Add(cmd,"$type",row.ExceptionType); Add(cmd,"$message",row.Message);
            Add(cmd,"$detail",row.Detail); Add(cmd,"$source",row.Source); Add(cmd,"$hash",row.ContentHash);
            Add(cmd,"$src",row.SrcFile); return cmd.ExecuteNonQuery() != 0;
        }

        private static void WriteRunClose(SqliteConnection db, RunClose close)
        {
            var settlement = new DogfoodRunSettlement(close.RunId, close.EndAtMs,
                close.DogfoodExpSettled ? close.DogfoodExp : null, close.DogfoodMoraSettled ? close.DogfoodMora : null);
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"UPDATE run SET end_at_ms=$end,dur_ms=MAX(0,$end-start_at_ms),state=$state,
                detail=$detail,src_file_end=$src,end_day=$endDay,
                is_cross_day=CASE WHEN start_day<>$endDay OR $cross=1 THEN 1 ELSE 0 END,
                is_backfilled=CASE WHEN $backfilled=1 THEN 1 ELSE is_backfilled END,
                day_split=CASE WHEN $daySplit=1 THEN 1 ELSE day_split END,
                pick_unattributed=$pickUnattr,
                planned_routes=CASE WHEN $planned>0 THEN $planned ELSE planned_routes END,
                round_index=CASE WHEN $rdIdx>0 THEN $rdIdx ELSE round_index END,
                round_total=CASE WHEN $rdTotal>0 THEN $rdTotal ELSE round_total END,
                round_host=CASE WHEN $rdHost<>'' THEN $rdHost ELSE round_host END,
                round_count=CASE WHEN $rdCount>0 THEN $rdCount ELSE round_count END,
                dogfood_exp=CASE WHEN $dfExp>0 OR $expSettled THEN $dfExp ELSE dogfood_exp END,
                dogfood_mora=CASE WHEN $dfMora>0 OR $moraSettled THEN $dfMora ELSE dogfood_mora END,
                dogfood_gain_state=$dfState,
                exp=$exp,mora=$mora,picks=$picks WHERE run_id=$id AND end_at_ms IS NULL;";
            Add(cmd,"$id",close.RunId); Add(cmd,"$end",close.EndAtMs); Add(cmd,"$state",close.State);
            Add(cmd,"$detail",close.Detail); Add(cmd,"$src",close.SrcFileEnd); Add(cmd,"$endDay",close.EndDay);
            Add(cmd,"$cross",close.IsCrossDay ? 1 : 0); Add(cmd,"$backfilled",close.IsBackfilled ? 1 : 0);
            Add(cmd,"$daySplit",close.DaySplit ? 1 : 0); Add(cmd,"$pickUnattr",close.PickUnattributed);
            Add(cmd,"$planned",close.PlannedRoutes);
            Add(cmd,"$rdIdx",close.RoundIndex); Add(cmd,"$rdTotal",close.RoundTotal);
            Add(cmd,"$rdHost",close.RoundHost); Add(cmd,"$rdCount",close.RoundCount);
            Add(cmd,"$dfExp",close.DogfoodExp); Add(cmd,"$dfMora",close.DogfoodMora);
            Add(cmd,"$expSettled",close.DogfoodExpSettled ? 1 : 0); Add(cmd,"$moraSettled",close.DogfoodMoraSettled ? 1 : 0);
            Add(cmd,"$dfState",(int)(close.DogfoodFullyObserved
                ? settlement.State : settlement.State & ~DogfoodGainState.Reviewed));
            Add(cmd,"$exp",close.Exp); Add(cmd,"$mora",close.Mora); Add(cmd,"$picks",close.Picks);
            if (cmd.ExecuteNonQuery() != 1)
            {
                if (close.State == "Finished" && close.SrcFileEnd.Length > 0 && (settlement.Exp.HasValue || settlement.Mora.HasValue))
                    WriteDogfoodSettlement(db, close.SrcFileEnd, settlement);
            }
            else if (close.LiveAccount.Length > 0 && !close.DaySplit && LiveRunClosed != null)
                AfterIngestCommit(() => LiveRunClosed?.Invoke(close));
        }

        // A replay may repair verified reward facts while keeping the original run and all other projections.
        private static int WriteDogfoodSettlement(SqliteConnection db, string sourceFile, DogfoodRunSettlement settlement)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE run SET dogfood_exp=COALESCE($exp,dogfood_exp),dogfood_mora=COALESCE($mora,dogfood_mora),
                    dogfood_gain_state=dogfood_gain_state | $dfState
                WHERE run_id=$id AND end_at_ms=$end AND state='Finished' AND end_at_ms>start_at_ms
                    AND src_file_start=$source AND src_file_end=$source AND (dogfood_gain_state & $reviewed)=0;
                """;
            Add(cmd, "$id", settlement.RunId); Add(cmd, "$end", settlement.EndAtMs); Add(cmd, "$source", sourceFile);
            Add(cmd, "$exp", settlement.Exp); Add(cmd, "$mora", settlement.Mora);
            Add(cmd, "$dfState", (int)settlement.State); Add(cmd, "$reviewed", (int)DogfoodGainState.Reviewed);
            return cmd.ExecuteNonQuery();
        }

        // ── t54：负时长防线（去重限流，同一 id 只报一次，避免刷屏）──
        private static readonly ConcurrentDictionary<string, byte> NegativeDurationWarned =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 记录一次「end &lt; start」的数据错误。只记一次（按 id 去重），
        /// 写进 App 错误日志（用户在设置里能看到），绝不静默。
        /// </summary>
        private static void WarnNegativeDurationOnce(string id, string kind, long startMs, long endMs, string srcFile)
        {
            if (string.IsNullOrEmpty(id) || !NegativeDurationWarned.TryAdd(id, 0)) return;
            try
            {
                long diff = endMs - startMs;
                string msg = "[" + kind + "] 负时长数据错误（已夹到0，请反馈）：id=" + id
                    + " start=" + DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " end=" + DateTimeOffset.FromUnixTimeMilliseconds(endMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " diff=" + (diff / 1000) + "s"
                    + (srcFile.Length > 0 ? " src=" + srcFile : "");
                try { App.AppendErrorLog("RunRecordStore.NegativeDuration", new InvalidOperationException(msg)); } catch { }
                try { DiagnosticSink?.Invoke(msg, null); } catch { }
            }
            catch { }
        }

        private static void WriteRouteClose(SqliteConnection db, RouteClose close)
        {
            // ★★ t54 防线：end < start 是数据错误（曾因跨日误判产生 57 条 route 负时长）。
            //   不静默写库 —— 记警告（按 route_id 去重，避免同一 run 刷屏），
            //   同时把 end 夹到 start（dur=0），保证库里不再出现 end<start 的脏数据。
            //   ★ 警告只是「兜底」：根因已在 RunRecordCollector.ResolveTs 修掉（跨日需 lastHour>=20 && curHour<=4）。
            if (close.EndAtMs > 0)
            {
                long startAt;
                using (var q = db.CreateCommand())
                {
                    q.CommandText = "SELECT start_at_ms FROM route WHERE route_id=$id;";
                    Add(q, "$id", close.RouteId);
                    object? v = q.ExecuteScalar();
                    startAt = v == null || v == DBNull.Value ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
                }
                if (startAt > 0 && close.EndAtMs < startAt)
                {
                    WarnNegativeDurationOnce(close.RouteId, "route", startAt, close.EndAtMs, "");
                    close = close with { EndAtMs = startAt, DurMs = 0 };
                }
            }
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"UPDATE route SET end_at_ms=$end,
                dur_ms=CASE WHEN $dur>0 THEN $dur ELSE MAX(0,$end-start_at_ms) END,
                state=$state,outcome_detail=$outcome,pick_count=$picks,pick_detail=$pickDetail,
                picked=CASE WHEN $pickedCnt>0 THEN $pickedCnt ELSE picked END,
                skipped=$skippedCnt,no_target=$noTargetCnt
                WHERE route_id=$id AND end_at_ms IS NULL;";
            Add(cmd,"$id",close.RouteId); Add(cmd,"$end",close.EndAtMs); Add(cmd,"$dur",close.DurMs);
            Add(cmd,"$state",close.State); Add(cmd,"$picks",close.PickCount); Add(cmd,"$pickDetail",close.PickDetail);
            Add(cmd,"$outcome",close.OutcomeDetail);
            Add(cmd,"$pickedCnt",close.Picked); Add(cmd,"$skippedCnt",close.Skipped); Add(cmd,"$noTargetCnt",close.NoTarget);
            cmd.ExecuteNonQuery();
        }

        private static int Purge(SqliteConnection db, int days, DateTimeOffset now)
        {
            days = days <= 0 ? 7 : Math.Min(days, 365);
            long cutoff = now.AddDays(-days).ToUnixTimeMilliseconds();
            int deleted;
            int deletedHistory;
            using (var tx = db.BeginTransaction())
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"DELETE FROM run WHERE
                    (end_at_ms IS NOT NULL AND end_at_ms<$cutoff)
                    OR (end_at_ms IS NULL AND start_at_ms<$cutoff);";
                Add(cmd,"$cutoff",cutoff);
                deleted = cmd.ExecuteNonQuery();
                // state_span/pick_event/day_span 与 run 同期留存；pick_event 走 run 外键级联。
                cmd.CommandText=@"DELETE FROM state_span WHERE COALESCE(end_at_ms,start_at_ms)<$cutoff;
DELETE FROM day_span WHERE day<$dayCutoff;
DELETE FROM bgi_native_task_index WHERE day<$dayCutoff;";
                cmd.Parameters.Clear();Add(cmd,"$cutoff",cutoff);
                Add(cmd,"$dayCutoff",now.AddDays(-days).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
                deletedHistory = cmd.ExecuteNonQuery();
                deletedHistory += DeleteRawWithRevision(cmd,
                    "(source_day<>'' AND source_day<$dayCutoff) OR (source_day='' AND collected_at_ms<$cutoff)");
                tx.Commit();
            }
            if (deleted > 0 || deletedHistory > 0)
            {
                using var checkpoint = db.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                checkpoint.ExecuteNonQuery();
                using var free = db.CreateCommand();
                free.CommandText = "PRAGMA freelist_count;";
                long freePages = Convert.ToInt64(free.ExecuteScalar(), CultureInfo.InvariantCulture);
                using var count = db.CreateCommand();
                count.CommandText = "PRAGMA page_count;";
                long pages = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (pages > 0 && freePages * 5 > pages)
                {
                    using var vacuum = db.CreateCommand();
                    vacuum.CommandText = "PRAGMA incremental_vacuum(128);";
                    vacuum.ExecuteNonQuery();
                }
            }
            return deleted;
        }

        private static void Add(SqliteCommand cmd, string name, object? value)
            => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

        private static int DeleteRawWithRevision(SqliteCommand cmd, string condition)
        {
            cmd.CommandText = $"INSERT INTO run_mora_revision(account,revision) SELECT DISTINCT account,1 " +
                $"FROM raw_event WHERE ts_ms IS NOT NULL AND ({condition}) " +
                "ON CONFLICT(account) DO UPDATE SET revision=revision+1;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DELETE FROM raw_event WHERE {condition};";
            return cmd.ExecuteNonQuery();
        }

        // 内部实例使隔离数据库和“重启”测试无需依赖全局状态。生产只使用上方静态门面。
        internal sealed class RunRecordStoreCore
        {
            private readonly Func<string> _getPath;
            // ★ t55：8192 太小 —— 历史回填时 4MB 日志块可产生上万事件，队列溢出会静默丢弃
        //   （实测「运行记录队列已满，本条已丢弃」→ AddRun 丢失 → AddRoute 外键失败）。
        //   放宽到 65536（约 8 倍），内存代价可忽略（每个 DbOp 几百字节）。
        private readonly BlockingCollection<DbOp> _queue = new(new ConcurrentQueue<DbOp>(), 65536);
            private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Lock _healthLock = new();
            private readonly Thread _writer;
            private SqliteConnection? _db;
            private bool _disabled;
            private bool _warningWritten;
            private int _queueWarning;
            internal long ConnectionRevision { get; private set; }

            internal RunRecordStoreCore(Func<string> getPath)
            {
                _getPath = getPath;
                _writer = new Thread(WriteLoop) { IsBackground = true, Name = "RunDbStore.Writer" };
                _writer.Start();
            }

            internal bool IsHealthy { get { lock (_healthLock) return !_disabled; } }

            internal string DatabasePath => Path.GetFullPath(_getPath());

            internal bool EnqueueWrite(Action<SqliteConnection> write)
            {
                if (_ingestCapture is { } capture)
                {
                    capture.Writes.Add(write);
                    return true;
                }
                if (!IsHealthy) return false;
                return TryEnqueue(new DbOp { Execute = db => { write(db); return true; }, Fallback = false });
            }

            internal Task<T> EnqueueQuery<T>(Func<SqliteConnection,T> query, T fallback, CancellationToken ct)
            {
                if (ct.IsCancellationRequested) return Task.FromCanceled<T>(ct);
                if (!IsHealthy) return Task.FromResult(fallback);
                var op = new DbOp { Execute = db => query(db), Fallback = fallback, Cancellation = ct };
                if (!TryEnqueue(op)) return Task.FromResult(fallback);
                return AwaitQuery(op, fallback, ct);
            }

            private static async Task<T> AwaitQuery<T>(DbOp op, T fallback, CancellationToken ct)
            {
                object? value = await op.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                return value is T typed ? typed : fallback;
            }

            /// <summary>
            /// ★ t55：把「排空」实现为一个排到队尾的同步 op —— 它执行完说明之前入队的写都已落库。
            /// 不引入额外锁，复用同一个单线程写队列，天然有序。
            /// </summary>
            /// <summary>★ t63：队列当前积压条数（阻塞队列的 Count 是 O(1)）。</summary>
            internal int PendingWriteCount
            {
                get { try { return _queue.Count; } catch { return 0; } }
            }


            /// <summary>
            /// ★ t68：某账号某天的 run 条数（回填的「库缺失」判据）。
            /// ★ 走 EnqueueQuery（与其它查询一致的串行队列），**不自己开连接** ——
            ///   避免与写线程抢 SQLite 锁，也复用同一套降级/重试。
            /// </summary>
            internal Task<int> CountRunsOnDayAsync(string account, string day, CancellationToken ct = default)
                => EnqueueQuery<int>(db =>
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM run WHERE account=$a AND start_day=$d;";
                    cmd.Parameters.AddWithValue("$a", account);
                    cmd.Parameters.AddWithValue("$d", day);
                    object? o = cmd.ExecuteScalar();
                    return o == null || o == DBNull.Value ? 0 : Convert.ToInt32(o);
                }, 0, ct);

            internal async Task FlushAsync(CancellationToken ct)
            {
                var op = new DbOp { Execute = db => { if (!IsHealthy) throw new InvalidOperationException("数据库已降级。"); return true; }, Fallback = false };
                if (!TryEnqueue(op)) throw new InvalidOperationException("运行记录队列已满，无法确认排空。");
                object? result = await op.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                if (result is not true) throw new InvalidOperationException("运行记录队列排空失败或数据库不可用。");
            }

            internal bool WaitForWritesDrain(TimeSpan timeout)
            {
                try { return FlushAsync(CancellationToken.None).Wait(timeout); }
                catch { return false; }
            }
            internal void Retry()
            {
                var op = new DbOp { Retry = true, Fallback = 0 };
                TryEnqueue(op);
            }

            internal Task ShutdownAsync()
            {
                _queue.CompleteAdding();
                return _stopped.Task;
            }

            private bool TryEnqueue(DbOp op)
            {
                try
                {
                    if (_queue.TryAdd(op)) return true;
                }
                catch (InvalidOperationException) { }
                if (!_queue.IsAddingCompleted && Interlocked.Exchange(ref _queueWarning, 1) == 0)
                {
                    ThreadPool.QueueUserWorkItem(_ => ReportWarning(
                        "RunRecordStore.Queue", new InvalidOperationException("运行记录队列已满，本条已丢弃。")));
                }
                return false;
            }

            private void WriteLoop()
            {
                try
                {
                    foreach (var op in _queue.GetConsumingEnumerable())
                    {
                        try
                        {
                            if (op.Cancellation.IsCancellationRequested)
                            {
                                op.Completion.TrySetCanceled(op.Cancellation);
                                continue;
                            }
                            if (op.Retry)
                            {
                                _db?.Dispose(); _db = null;
                                lock (_healthLock) _disabled = false;
                                _warningWritten = false;
                                EnsureOpen();
                                op.Completion.TrySetResult(0);
                                continue;
                            }
                            if (_disabled)
                            {
                                op.Completion.TrySetResult(op.Fallback);
                                continue;
                            }
                            EnsureOpen();
                            object? result = op.Execute?.Invoke(_db!);
                            op.Completion.TrySetResult(result);
                        }
                        catch (Exception ex) when (ex is SqliteException or IOException
                            or UnauthorizedAccessException or InvalidOperationException or DataException)
                        {
                            op.Completion.TrySetResult(op.Fallback);
                            Disable(ex);
                        }
                        catch (Exception ex)
                        {
                            // 屏障：任何存储问题都不能终结写线程或冒泡到日志解析线程。
                            op.Completion.TrySetResult(op.Fallback);
                            Disable(ex);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        _db?.Dispose();
                        _stopped.TrySetResult();
                    }
                    catch (Exception ex) { _stopped.TrySetException(ex); }
                    finally { _db = null; }
                }
            }

            private void EnsureOpen()
            {
                if (_db != null) return;
                string path = Path.GetFullPath(_getPath());
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate,
                    Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 5
                };
                var db = new SqliteConnection(csb.ToString());
                try
                {
                    db.Open();
                    using (var pragma = db.CreateCommand())
                    {
                        pragma.CommandText = @"PRAGMA busy_timeout=5000;
                            PRAGMA journal_mode=WAL;
                            PRAGMA synchronous=NORMAL;
                            PRAGMA foreign_keys=ON;
                            PRAGMA auto_vacuum=INCREMENTAL;";
                        pragma.ExecuteNonQuery();
                    }
                    EnsureSchema(db);
                    _db = db;
                    ConnectionRevision++;
                    lock (_healthLock) _disabled = false;
                }
                catch { db.Dispose(); throw; }
            }

            private void Disable(Exception ex)
            {
                lock (_healthLock) _disabled = true;
                try { _db?.Dispose(); } catch { }
                _db = null;
                if (!_warningWritten)
                {
                    _warningWritten = true;
                    ReportWarning("RunRecordStore.Writer", ex);
                }
            }

            private static void ReportWarning(string source, Exception ex)
            {
                try
                {
                    var sink = DiagnosticSink;
                    if (sink != null) sink(source, ex);
                    else App.AppendErrorLog(source, ex);
                }
                catch { }
            }
        }

        private sealed class DbOp
        {
            internal Func<SqliteConnection,object?>? Execute;
            internal object? Fallback;
            internal bool Retry;
            internal CancellationToken Cancellation;
            internal TaskCompletionSource<object?> Completion { get; init; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

        }

        private static void EnsureSchema(SqliteConnection db)
        {
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS feedback_outbox (
 endpoint TEXT NOT NULL,event_id TEXT NOT NULL,developer TEXT NOT NULL,rule TEXT NOT NULL,
 queued_at INTEGER NOT NULL,sequence INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(endpoint,event_id)
);
CREATE INDEX IF NOT EXISTS ix_feedback_outbox_sequence ON feedback_outbox(endpoint,sequence);
CREATE TABLE IF NOT EXISTS feedback_batch_state (
 endpoint TEXT PRIMARY KEY,sequence INTEGER NOT NULL,last_attempt INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS run (
 run_id TEXT PRIMARY KEY,account TEXT NOT NULL,group_name TEXT NOT NULL,start_at_ms INTEGER NOT NULL,
 end_at_ms INTEGER,dur_ms INTEGER NOT NULL DEFAULT 0,state TEXT NOT NULL,
 script_count INTEGER NOT NULL DEFAULT 0,exp INTEGER NOT NULL DEFAULT 0,mora INTEGER NOT NULL DEFAULT 0,
 picks INTEGER NOT NULL DEFAULT 0,src_file_start TEXT NOT NULL DEFAULT '',src_file_end TEXT NOT NULL DEFAULT '',
 start_day TEXT NOT NULL DEFAULT '',end_day TEXT NOT NULL DEFAULT '',is_cross_day INTEGER NOT NULL DEFAULT 0,
 is_backfilled INTEGER NOT NULL DEFAULT 0,detail TEXT NOT NULL DEFAULT '',
 round_index INTEGER NOT NULL DEFAULT 0,round_total INTEGER NOT NULL DEFAULT 0,
 round_host TEXT NOT NULL DEFAULT '',round_count INTEGER NOT NULL DEFAULT 0,
 dogfood_exp INTEGER NOT NULL DEFAULT 0,dogfood_mora INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS bgi_native_task_index (
 account TEXT COLLATE NOCASE NOT NULL,file_path TEXT COLLATE NOCASE NOT NULL,day TEXT NOT NULL,
 file_length INTEGER NOT NULL,created_ticks INTEGER NOT NULL,written_ticks INTEGER NOT NULL,runs_json TEXT NOT NULL,
 PRIMARY KEY(account,file_path));
CREATE TABLE IF NOT EXISTS bgi_ingest_progress (
 account TEXT COLLATE NOCASE NOT NULL,source_path TEXT COLLATE NOCASE NOT NULL,
 identity TEXT NOT NULL,fingerprint TEXT NOT NULL,byte_offset INTEGER NOT NULL,
 file_length INTEGER NOT NULL,write_ticks INTEGER NOT NULL,
 open_run_id TEXT NOT NULL DEFAULT '',open_state TEXT NOT NULL DEFAULT '',
 PRIMARY KEY(account,source_path)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS route (
 route_id TEXT PRIMARY KEY,run_id TEXT NOT NULL REFERENCES run(run_id) ON DELETE CASCADE,
 kind TEXT NOT NULL,name TEXT NOT NULL,parent_route_id TEXT,start_at_ms INTEGER NOT NULL,end_at_ms INTEGER,
 dur_ms INTEGER NOT NULL DEFAULT 0,state TEXT NOT NULL,pick_count INTEGER NOT NULL DEFAULT 0,
 pick_detail TEXT NOT NULL DEFAULT '{}',src_file TEXT NOT NULL DEFAULT '');
CREATE TABLE IF NOT EXISTS route_evidence (
 route_id TEXT NOT NULL REFERENCES route(route_id) ON DELETE CASCADE,at_ms INTEGER NOT NULL,
 source_pos INTEGER NOT NULL,kind INTEGER NOT NULL,
 PRIMARY KEY(route_id,at_ms,source_pos,kind)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS err (
 err_id INTEGER PRIMARY KEY AUTOINCREMENT,run_id TEXT NOT NULL REFERENCES run(run_id) ON DELETE CASCADE,
 route_id TEXT,ts_ms INTEGER NOT NULL,level TEXT NOT NULL DEFAULT 'ERR',
 exception_type TEXT NOT NULL DEFAULT '',message TEXT NOT NULL DEFAULT '',detail TEXT NOT NULL DEFAULT '',
 source TEXT NOT NULL DEFAULT '',content_hash TEXT NOT NULL,src_file TEXT NOT NULL DEFAULT '');
-- t6：拾取事件投影（picked/no_target/skipped 三类，原话照抄；自然键含行序号+偏移保幂等）
CREATE TABLE IF NOT EXISTS pick_event (
 pick_id INTEGER PRIMARY KEY AUTOINCREMENT,run_id TEXT NOT NULL REFERENCES run(run_id) ON DELETE CASCADE,
 route_id TEXT,kind TEXT NOT NULL,item TEXT NOT NULL DEFAULT '',ts_ms INTEGER NOT NULL,
 line_no INTEGER NOT NULL,line_offset INTEGER NOT NULL,src_file TEXT NOT NULL DEFAULT '',
 chunk_offset INTEGER NOT NULL DEFAULT 0);
-- t6：BGI 状态时段（三态 running/idle/not_running，只在切换时开/闭段）
CREATE TABLE IF NOT EXISTS state_span (
 span_id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL,
 state TEXT NOT NULL,start_at_ms INTEGER NOT NULL,end_at_ms INTEGER,dur_ms INTEGER NOT NULL DEFAULT 0,
 src_file TEXT NOT NULL DEFAULT '');
-- t11/t12：按自然日裁切的全天事实桶，未明确状态归 unknown。
CREATE TABLE IF NOT EXISTS day_span (
 account TEXT NOT NULL,day TEXT NOT NULL,running_ms INTEGER NOT NULL DEFAULT 0,
 idle_ms INTEGER NOT NULL DEFAULT 0,not_running_ms INTEGER NOT NULL DEFAULT 0,
 unknown_ms INTEGER NOT NULL DEFAULT 86400000,computed_at_ms INTEGER NOT NULL,is_final INTEGER NOT NULL DEFAULT 0,
 PRIMARY KEY(account,day),
 CHECK(running_ms>=0 AND idle_ms>=0 AND not_running_ms>=0 AND unknown_ms>=0),
 CHECK(running_ms+idle_ms+not_running_ms+unknown_ms=86400000));
CREATE TRIGGER IF NOT EXISTS trg_day_span_nonnegative_insert BEFORE INSERT ON day_span
WHEN NEW.running_ms<0 OR NEW.idle_ms<0 OR NEW.not_running_ms<0 OR NEW.unknown_ms<0
 OR NEW.running_ms+NEW.idle_ms+NEW.not_running_ms+NEW.unknown_ms<>86400000
BEGIN SELECT RAISE(ABORT,'day_span invariant violated'); END;
CREATE TRIGGER IF NOT EXISTS trg_day_span_nonnegative_update BEFORE UPDATE ON day_span
WHEN NEW.running_ms<0 OR NEW.idle_ms<0 OR NEW.not_running_ms<0 OR NEW.unknown_ms<0
 OR NEW.running_ms+NEW.idle_ms+NEW.not_running_ms+NEW.unknown_ms<>86400000
BEGIN SELECT RAISE(ABORT,'day_span invariant violated'); END;
-- t8：原始日志事实，不能因内容“无效”而丢弃。
CREATE TABLE IF NOT EXISTS raw_event (
 raw_id TEXT PRIMARY KEY,account TEXT NOT NULL,src_file TEXT NOT NULL,
 chunk_offset INTEGER NOT NULL,line_offset INTEGER NOT NULL,line_no INTEGER NOT NULL,
 ts_ms INTEGER,level TEXT NOT NULL DEFAULT '',logger TEXT NOT NULL DEFAULT '',
 raw_text TEXT NOT NULL,raw_chars INTEGER NOT NULL,raw_truncated INTEGER NOT NULL DEFAULT 0,
 anchor TEXT NOT NULL DEFAULT '',collected_at_ms INTEGER NOT NULL,
 content_hash TEXT NOT NULL,occurrence INTEGER NOT NULL DEFAULT 0,source_day TEXT NOT NULL DEFAULT '',
 byte_offset INTEGER NOT NULL DEFAULT 0,byte_length INTEGER NOT NULL DEFAULT 0,
 file_size_at_collection INTEGER NOT NULL DEFAULT 0,file_write_at_ticks INTEGER NOT NULL DEFAULT 0);";
                cmd.ExecuteNonQuery();
            }

            EnsureColumn(db,"day_span","is_final","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"bgi_ingest_progress","open_run_id","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"bgi_ingest_progress","open_state","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"raw_event","source_day","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"raw_event","byte_offset","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"raw_event","byte_length","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"raw_event","file_size_at_collection","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"raw_event","file_write_at_ticks","INTEGER NOT NULL DEFAULT 0");
            // t6：路线三分类拾取计数（picked 语义不变=pick_count；另两列补记「没拾到」）
            EnsureColumn(db,"route","picked","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"route","skipped","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"route","no_target","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"route","outcome_detail","TEXT NOT NULL DEFAULT ''");
            // t6：计划对账（只有数量没有名字的锚点落到 run 行）
            EnsureColumn(db,"run","planned_routes","INTEGER NOT NULL DEFAULT 0");
            // t6：跨天换文件分段标记（O5 两条都置 1 的「参与跨天分段」语义）
            EnsureColumn(db,"run","day_split","INTEGER NOT NULL DEFAULT 0");
            // t6：拾取守恒差异（sum(route.picked)+run级 ≠ 实际行数时写 N，不许静默吞掉）
            EnsureColumn(db,"run","pick_unattributed","INTEGER NOT NULL DEFAULT 0");
            // 轮次（2026-11-26）：锄地类 `[第 N/M 轮 房主]`；无轮次的组保持 0/空。
            EnsureColumn(db,"run","round_index","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"run","round_total","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"run","round_host","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"run","round_count","INTEGER NOT NULL DEFAULT 0");
            // 狗粮收益（2026-11-26）：来自日志锚点，空组保持 0。
            EnsureColumn(db,"run","dogfood_exp","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"run","dogfood_mora","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"run","dogfood_gain_state","INTEGER NOT NULL DEFAULT 0");
            // 初版已使用自然键；若部署过草稿库，仅补缺失列，不删除已有行。
            EnsureColumn(db,"run","src_file_end","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"run","end_day","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"run","is_cross_day","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"run","is_backfilled","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"route","parent_route_id","TEXT");
            EnsureColumn(db,"route","pick_count","INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(db,"route","pick_detail","TEXT NOT NULL DEFAULT '{}'");
            EnsureColumn(db,"err","content_hash","TEXT NOT NULL DEFAULT ''");
            EnsureColumn(db,"err","src_file","TEXT NOT NULL DEFAULT ''");
            // t35：pick_event 跨 chunk 去重维度（LineNo 是 chunk 内偏移，跨 chunk 重复）
            EnsureColumn(db,"pick_event","chunk_offset","INTEGER NOT NULL DEFAULT 0");
            // ★ 2026-11-26：chunk_offset 是进程内自增序号（RawChunkSequences），重启/断点续传
            //   会归零，导致同一物理行以不同 chunk_offset 重复入库（实测 11426 组重复）。
            //   去重键改为 (run_id,ts_ms,line_no,line_offset,kind) —— 全部由日志内容派生、
            //   跨重启稳定。chunk_offset 列保留（读侧 ORDER BY 仍用），但不再参与唯一约束。

            using var index = db.CreateCommand();
            index.CommandText = $@"
CREATE INDEX IF NOT EXISTS ix_run_account_end ON run(account,end_at_ms DESC);
CREATE INDEX IF NOT EXISTS ix_run_mora_scope ON run(account COLLATE NOCASE,start_at_ms);
CREATE INDEX IF NOT EXISTS ix_run_group ON run(group_name);
CREATE INDEX IF NOT EXISTS ix_run_end_day ON run(end_day);
CREATE INDEX IF NOT EXISTS ix_run_open ON run(account) WHERE end_at_ms IS NULL;
CREATE INDEX IF NOT EXISTS ix_route_run ON route(run_id);
CREATE INDEX IF NOT EXISTS ix_route_mora_sibling ON route(run_id,kind,parent_route_id,start_at_ms);
CREATE INDEX IF NOT EXISTS ix_err_run ON err(run_id);
CREATE INDEX IF NOT EXISTS ix_err_route ON err(route_id);
CREATE INDEX IF NOT EXISTS ix_err_ts ON err(ts_ms);
CREATE UNIQUE INDEX IF NOT EXISTS ux_err_dedup ON err(run_id,ts_ms,level,content_hash);
DROP INDEX IF EXISTS ux_pick_dedup;
CREATE UNIQUE INDEX IF NOT EXISTS ux_pick_dedup ON pick_event(run_id,ts_ms,line_no,line_offset,kind);
CREATE INDEX IF NOT EXISTS ix_pick_run ON pick_event(run_id);
CREATE INDEX IF NOT EXISTS ix_pick_investigation_run ON pick_event(run_id) WHERE kind='picked' AND item='{BgiLogParser.Investigation}';
CREATE INDEX IF NOT EXISTS ix_pick_route ON pick_event(route_id);
CREATE INDEX IF NOT EXISTS ix_pick_kind_ts ON pick_event(kind,ts_ms);
CREATE INDEX IF NOT EXISTS ix_pick_ts ON pick_event(ts_ms);
CREATE INDEX IF NOT EXISTS ix_span_account ON state_span(account,start_at_ms);
CREATE INDEX IF NOT EXISTS ix_day_span_day ON day_span(account,day);
CREATE INDEX IF NOT EXISTS ix_raw_account_file ON raw_event(account,src_file);
CREATE INDEX IF NOT EXISTS ix_raw_scope ON raw_event(account,src_file,source_day,ts_ms,chunk_offset,line_offset,raw_id);
CREATE INDEX IF NOT EXISTS ix_raw_ts ON raw_event(ts_ms);
CREATE INDEX IF NOT EXISTS ix_raw_source_day ON raw_event(source_day);";
            index.ExecuteNonQuery();
            BgiRouteArchiveRepair.Upgrade(db);
            BgiPickArchiveRepair.Upgrade(db);
            EnsureMoraRevisions(db);
        }

        private static void EnsureMoraRevisions(SqliteConnection db)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS run_mora_revision(account TEXT PRIMARY KEY COLLATE NOCASE, revision INTEGER NOT NULL) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS run_mora_ingest(active INTEGER PRIMARY KEY CHECK(active=1)) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
            foreach (string table in new[] { "run", "route", "route_evidence", "bgi_native_task_index" })
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string Account(string row) => table switch
                {
                    "route" => $"(SELECT account FROM run WHERE run_id={row}.run_id)",
                    "route_evidence" => $"(SELECT r.account FROM route t JOIN run r ON r.run_id=t.run_id WHERE t.route_id={row}.route_id)",
                    _ => row + ".account"
                };
                string Bump(string actor, string guard) =>
                    $"INSERT INTO run_mora_revision(account,revision) SELECT {actor},1 WHERE {actor} IS NOT NULL {guard} " +
                    "ON CONFLICT(account) DO UPDATE SET revision=revision+1;";
                string owner = Account(operation == "DELETE" ? "OLD" : "NEW");
                string body = Bump(owner, "");
                if (operation == "UPDATE")
                    body += Bump(Account("OLD"), $"AND {Account("OLD")} IS NOT {owner} COLLATE NOCASE");
                cmd.CommandText = $"CREATE TRIGGER IF NOT EXISTS {table}_mora_{operation} AFTER {operation} ON {table} " +
                    $"WHEN NOT EXISTS(SELECT 1 FROM run_mora_ingest) BEGIN {body} END;";
                cmd.ExecuteNonQuery();
            }
        }

        private static void EnsureColumn(SqliteConnection db, string table, string column, string ddl)
        {
            // table/column/ddl 仅来自上方常量；用户数据全部走参数，绝不拼 SQL。
            bool exists = false;
            using (var check = db.CreateCommand())
            {
                check.CommandText = "PRAGMA table_info(" + table + ");";
                using var reader = check.ExecuteReader();
                while (reader.Read())
                    if (string.Equals(reader.GetString(1),column,StringComparison.OrdinalIgnoreCase)) exists = true;
            }
            if (exists) return;
            using var alter = db.CreateCommand();
            alter.CommandText = "ALTER TABLE " + table + " ADD COLUMN " + column + " " + ddl + ";";
            alter.ExecuteNonQuery();
        }
    }
}
