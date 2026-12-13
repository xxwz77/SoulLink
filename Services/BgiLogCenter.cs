using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SoulLink.Models;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    /// <summary>
    /// BGI 日志数据中心：**唯一**读取 BGI 日志的地方。
    ///
    /// ── 为什么重写（2.17.44 实测）──────────────────────────────────
    ///   旧版 BusinessDayData + AccountStateCenter 在 A1 满速写日志时：
    ///     每 1.5 秒把「今天 53 MB + 昨天 61 MB」拼接成 88 MB 字符串，
    ///     Split 成 150 万行，逐行正则 + DateTime.TryParse，再 Tail(50MB)。
    ///   代价：88% 单核、1.1 GB 工作集、每秒 1.1 GB 垃圾对象。
    ///   同一条日志单遍流式扫描只要 130 ms、分配 1 MB。
    ///
    /// ── 现在的模型 ────────────────────────────────────────────────
    ///   · 每个账号一个**字节游标**，从 cursor 读到 EOF，读过的字节永不再读；
    ///   · 启动时（或首次见到该文件）一次全量扫，之后只吃增量；
    ///   · 不保留原文，只留「关键信息 + 很小的尾窗」；
    ///   · 扫完立刻丢掉缓冲，必要时压缩 LOH（内存及时还给系统）。
    ///
    /// ── 未绑定 BGI 路径的账号 ─────────────────────────────────────
    ///   零 IO。不探测、不开文件、不建跟随器，界面按「未绑定」显示。
    /// </summary>
    public static partial class BgiLogCenter
    {
        // ── 预算 ────────────────────────────────────────────────────
        /// <summary>尾窗最多保留多少行（界面展示 + 日志条件匹配用）。</summary>
        /// ★ 2026-11-26 用户要求：日志快照可减少到 200 行。尾窗只用于界面展示与
        ///   日志条件匹配，200 行足够；更少的内存与更少的快照深拷贝成本。
        public const int TailMaxLines = 200;
        /// <summary>尾窗最多保留多少字符（硬上限，防止超长行撑爆内存）。</summary>
        public const int TailBudgetChars = 200_000;
        /// <summary>单次 tick 最多读多少字节；超了下个 tick 继续，避免长卡顿。</summary>
        ///
        /// ★★ t63（architect 审查 P0-1，卡死元凶之一）：
        ///   原来是 32MB —— 首次全量扫描时，一个账号一个 tick 就可能读满 32MB，
        ///   而 ProcessChunk 要跑 5 个解析器 × ~15 个正则：
        ///     32MB × 15 正则 × 5 解析器 ≈ 单账号 10 秒
        ///   而 ServiceTick 是**串行 foreach 所有账号、无单轮超时**：
        ///     3 个账号 × 10 秒 = 30 秒卡死一轮
        ///   用户实测「有配置就卡死、无配置就流畅」正是这个原因（无账号时 Tick 直接 return）。
        ///
        ///   2MB 的依据：真实 A1 4MB chunk 实测扫描约 1.3s，2MB 约 0.65s；
        ///   3 个账号串行约 2s，在一秒节拍内可接受；积压靠字节游标幂等续读，不会丢数据。
        private const int MaxBytesPerTick = 2 * 1024 * 1024;

        /// <summary>
        /// ★★ t63：单轮 ServiceTick 的总耗时预算。
        ///   即使每账号只读 2MB，账号多时仍会超时；超预算就让出，剩下的下 tick 继续。
        ///   （字节游标保证幂等，绝不会漏读。）
        /// </summary>
        private const int ServiceTickBudgetMs = 1200;
        private const int LiveTickBudgetMs = 900;
        private const int LiveSliceBytes = 512 * 1024;
        private const int HistorySliceBytes = 256 * 1024;
        private static int _nextLive;
        private static int _nextHistory;
        /// <summary>进程/日志目录探测的缓存时间。</summary>
        private static readonly TimeSpan DiscoverTtl = TimeSpan.FromSeconds(2);

        private sealed class Entry
        {
            public string AccountId = "";
            public string UserName = "";
            public string RecordAccount => LanSource ? LanAgentLogs.RecordAccount(AccountId) : UserName;
            public string BgiExe = "";
            public bool? TeaBagVersion;
            public bool LanSource;
            public TimeSpan? SourceUtcOffset;
            public string LogFile = "";
            public string MissingPath = "";
            public readonly object StepGate = new();
            public readonly BgiLogReadCursor ReadCursor = new();
            public long Cursor => ReadCursor.Offset;
            public string SourceIdentity = "";
            public string SourceFingerprint = "";
            public PendingIngest? PendingIngest;
            public bool NotifyFileChanged;
            public bool RescanFromStart;
            public string RestoreIngestState = "";
            public long FileLength;
            public DateTime LastWrite = DateTime.MinValue;

            /// <summary>
            /// 该账号日志文件的 FileSystemWatcher（事件驱动）。
            /// ★ 有了它，状态判断不再依赖 AccountStateCenter 的轮询周期：
            ///   BGI 一写日志（实测 flush 约 0.16 秒）这里就醒，
            ///   延迟从 10 秒降到 0.2 秒左右。
            /// ★ 兜底仍保留：watcher 在某些场景会漏事件（网络盘、
            ///   缓冲区溢出、文件被整体替换），所以 Tick() 的轮询不清除。
            /// </summary>
            public FileSystemWatcher? Watcher;
            /// <summary>
            /// watcher 只置这个标记，真正的解析交给 1 秒合并窗口做。
            /// ★ 关键：不在 watcher 回调里直接解析。
            ///   BGI 满速写日志时每秒可触发几十次事件，
            ///   每次都跑一遍解析会让 CPU 飙到 25%（实测）。
            /// </summary>
            public int Dirty;
            /// <summary>BGI 进程 PID（用于低成本判活，GetProcessById 仅 0.012ms）。</summary>
            public int BgiPid;
            public DateTime BgiProcessStart;
            public bool ProcessObserved;
            public long GroupRevision;
            public DateTime DisplaySourceChangedAt;
            public bool ResumedFile;
            /// <summary>上次判活的时间（避免每秒都查）。</summary>
            public DateTime LastAliveCheck = DateTime.MinValue;

            /// <summary>
            /// 当前**正在运行**的配置组名。
            /// ★ 粘性：出现新的才替换，跨天滚动时继承。
            /// ★ 但日志一旦出现「停止」（执行结束 / 未成功完成 / 取消 / 停止快捷键），
            ///   立刻清空 —— 用户要求"判断为停止，不再保留运行状态"。
            /// </summary>
            public string CurrentGroup = "";
            public DateTime CurrentGroupAt = DateTime.MinValue;
            public bool CurrentGroupFromDb;
            /// <summary>最近一次结束/停止的配置组（仅供参考，不代表在运行）。</summary>
            public string LastGroup = "";
            /// <summary>最近一次判定为"停止"的时刻。</summary>
            public DateTime StoppedAt = DateTime.MinValue;
            public string OneDragon = "";

            public readonly ScriptGroupTracker Groups = new();
            public DailyStats Today = new DailyStats();
            public readonly Dictionary<string, Dictionary<string, int>> PicksByGroup
                = new(StringComparer.OrdinalIgnoreCase);
            public int ErrorCount, WarnCount, FailCount;

            /// <summary>尾窗（按行，环形增长到上限后丢弃最旧）。</summary>
            public readonly Queue<BgiLogLine> Tail = new();
            public object AutomationSource = new();
            public volatile BgiLogTail PublishedTail = new(Array.Empty<BgiLogLine>(), 0);
            public int TailChars;
            public string TailDisplayLevel = "";

            public void InvalidateAutomationSource()
            {
                AutomationSource = new();
                Tail.Clear();
                TailChars = 0;
                PublishedTail = new(Array.Empty<BgiLogLine>(), NextSeq - 1, AccountId, AutomationSource);
            }

            /// <summary>
            /// 该账号日志流的下一个行序号（单调递增，跨天滚动/文件重建后不归零）。
            /// ★ 日志触点的「事件锁存」靠它识别「新增行」，与时间窗无关。
            ///   仅当整份 Entries 被清空（清账号）时才真正归零。
            /// </summary>
            public long NextSeq = 1;

            public BgiStatus Status = new();
            public BgiSessionProgress? SessionProgress;
            public string StatusSourceFile = "";
            public BgiSessionProgress? PausedTask;

            public void ClearSessionStatus()
            {
                Status = new BgiStatus();
                StatusSourceFile = "";
                Volatile.Write(ref PausedTask, null);
                Volatile.Write(ref SessionProgress, null);
            }

            public void ClearCurrentGroup()
            {
                GroupRevision++;
                CurrentGroup = "";
                CurrentGroupAt = DateTime.MinValue;
                CurrentGroupFromDb = false;
                StoppedAt = DateTime.MinValue;
                OneDragon = "";
                ClearSessionStatus();
            }

            /// <summary>最近一条带时间戳的日志时刻（无时间戳的续行沿用）。</summary>
            public DateTime LastEventAt = DateTime.MinValue;
            public string LastTaskLine = "";
            public readonly BgiLogParser.Stream LogStream = new();

            /// <summary>是否已经做过首次全量扫描。</summary>
            public bool Primed;

            /// <summary>当前绑定的回填队列。与该账号的 Step 共用 StepGate。</summary>
            public BackfillState Backfill = new();
            /// <summary>t52：本次启动是否因持久化游标跳过了全量重扫（可观测）。</summary>
            public bool SkippedRescan;
            /// <summary>t52：跳过重扫时起跳的游标字节数（本次启动零读取的历史字节）。</summary>
            public long SkippedRescanBytes;

            /// <summary>
            /// 数据版本：任何可见变化都 +1。
            /// ★ 快照按版本缓存，读侧不再每次深拷贝 800 行尾窗 + 上百条拾取。
            ///   原来 Build() 在每次 Snapshot() 里都 ToArray + 复制字典，
            ///   而 Snapshot 每账号每秒被调用多次（刷新循环 + 界面），
            ///   等于每秒造几万个对象 —— 这是自找的 GC 压力。
            /// </summary>
            public long Version;

            /// <summary>按 Version 缓存的不可变快照。</summary>
            public BgiLogSnapshot? Cached;
            public long CachedVersion = -1;
            public string Error = "";

            public void ResetForNewFile(string file)
            {
                bool continuesAtMidnight = !Status.Stopped && !Status.TaskEnded
                    && BgiLogParser.TryFileDate(StatusSourceFile, out var previousDay)
                    && BgiLogParser.TryFileDate(file, out var nextDay)
                    && nextDay == previousDay.AddDays(1)
                    && string.Equals(Path.GetDirectoryName(StatusSourceFile), Path.GetDirectoryName(file),
                        StringComparison.OrdinalIgnoreCase);
                var previous = Status;
                Version++;
                GroupRevision++;
                LogFile = file;
                LogStream.Reset();
                SourceIdentity = "";
                SourceFingerprint = "";
                ReadCursor.Reset();
                ResumedFile = false;
                NotifyFileChanged = true;
                RestoreIngestState = "";
                FileLength = 0;
                LastWrite = DateTime.MinValue;
                // ★ 注意：CurrentGroup / OneDragon **不清空**。
                //   用户要求：当前配置组做快照，跨天滚动时延续，出现新的才丢弃。
                //   但如果它已经被"停止"标记清空过，这里保持空 —— 停止状态同样跨天延续。
                Groups.Reset();
                // ★ 2026-11-26 修复「自动化读不到配置组运行状态」：
                //   跳过重扫（持久化游标已在 EOF）时，Tracker 内存态刚被 Reset 清空，
                //   而历史日志不会再读 → 自动化条件（CondScriptGroupState/TrigScriptGroup）
                //   读到的永远是 Never。这里从 SQLite run 表（权威）异步把「今天」的
                //   运行状态灌回 Tracker，与实时增量无缝衔接（尽力而为，不阻塞采集）。
                Today = new DailyStats();
                PicksByGroup.Clear();
                ErrorCount = WarnCount = FailCount = 0;
                Tail.Clear(); TailChars = 0;
                PublishedTail = new(Array.Empty<BgiLogLine>(), NextSeq - 1, AccountId, AutomationSource);
                if (continuesAtMidnight)
                {
                    Status = new BgiStatus
                    {
                        TaskName = previous.TaskName,
                        RouteFile = previous.RouteFile,
                        Round = previous.Round,
                        RoleName = previous.RoleName,
                        RouteEta = previous.RouteEta,
                        RouteProgress = previous.RouteProgress,
                        RoundRemain = previous.RoundRemain,
                        AreaName = previous.AreaName,
                        RoundRunning = previous.RoundRunning
                    };
                    Status.InheritMapActivityFrom(previous);
                    Status.InheritActiveTaskTimingFrom(previous);
                }
                else ClearSessionStatus();
                StatusSourceFile = file;
                LastEventAt = DateTime.MinValue;
                LastTaskLine = "";
                Primed = false;
                // 行序号**不**归零：跨天滚动后新文件首行接着上一行的序号，
                // 触点事件游标才不会被「同一天的文件重建」误判成回退。
                _ = NextSeq;
            }
        }

        private sealed class PendingIngest(string account, string path, RunRecordStore.IngestCheckpoint checkpoint,
            RunRecordStore.IngestBatch batch, bool flushStatus)
        {
            private Task<bool> _write = RunRecordStore.CommitIngestAsync(account, path, checkpoint, batch);

            internal bool TryComplete()
            {
                if (!_write.IsCompleted) return false;
                if (!_write.IsCompletedSuccessfully || !_write.Result)
                {
                    if (RunRecordStore.IsHealthy)
                        _write = RunRecordStore.CommitIngestAsync(account, path, checkpoint, batch);
                    return false;
                }

                if (flushStatus)
                    IngestCursorStore.Flush(account, path, checkpoint.Identity, checkpoint.Fingerprint,
                        checkpoint.Offset, checkpoint.Length, checkpoint.WriteTicks, projectionOnly: true);
                else
                    IngestCursorStore.Advance(account, path, checkpoint.Identity, checkpoint.Fingerprint,
                        checkpoint.Offset, checkpoint.Length, checkpoint.WriteTicks, projectionOnly: true);
                return true;
            }
        }

        private static bool FinishPendingIngest(ref PendingIngest? pending)
        {
            if (pending == null) return true;
            if (!pending.TryComplete()) return false;
            pending = null;
            return true;
        }

        private static readonly Lock Sync = new();
        private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

        // ── t52 启动跳过重扫可观测 + 手动全量重扫 ────────────────────────
        /// <summary>本次启动跳过重扫的账号数（冷启动后累计；供 /api/bgi/ingest/status 反映优化是否生效）。</summary>
        public static int SkippedRescanCount => Interlocked.CompareExchange(ref _skippedRescanCount, 0, 0);
        private static int _skippedRescanCount;
        /// <summary>本次启动因持久化游标而免于全量读取的历史字节总数。</summary>
        public static long SkippedRescanTotalBytes => Interlocked.Read(ref _skippedRescanTotalBytes);
        private static long _skippedRescanTotalBytes;

        internal static (int Accounts, long Bytes) ScopedSkippedRescans(IReadOnlySet<string> accountIds)
        {
            int count = 0;
            long bytes = 0;
            lock (Sync)
            {
                foreach (var entry in Entries.Values)
                {
                    if (!entry.SkippedRescan || !accountIds.Contains(entry.AccountId)) continue;
                    count++;
                    bytes += entry.SkippedRescanBytes;
                }
            }
            return (count, bytes);
        }
        private static Dictionary<int, BgiLogWatcher.Instance> _instances = new();
        private static DateTime _instancesAt = DateTime.MinValue;

        /// <summary>快照变更通知（在后台线程触发）。</summary>
        public static event Action? Changed;

        // ── 正则（只在初始化时编译一次）──────────────────────────────
        private static readonly Regex RxAnyGroup = new(
            @"配置组\s*=\s*""(?<a>[^""]+)""" +
            @"|配置组\s*:\s*""(?<b>[^""]+)""" +
            @"|配置组\s*""(?<c>[^""]+)""" +
            @"|总文件夹\s*=\s*""(?<d>[^""]+)""" +
            @"|启用一条龙配置\s*[:：]\s*(?<e>.+?)\s*$",
            RegexOptions.Compiled);

        /// <summary>
        /// 「脚本/配置组停了」的日志锚点（实测自 20261120 日志）：
        ///   配置组 "X" 执行结束
        ///   配置组 "X" 未成功完成，结果: Cancelled / Failed
        ///   取消执行配置组: "X"
        ///   检测到您配置的停止快捷键"F12"按下，停止当前执行任务
        ///   任务已停止 / 任务结束 / → "任务结束"
        ///
        /// ★ 用户要求：日志出现停止 → 判断为停止，**不再保留运行状态**。
        ///   这比"粘着上一次的组名"更符合事实：脚本都停了，
        ///   界面还挂着"当前：CD采集-全采集"就是在骗人。
        /// </summary>
        private static readonly Regex RxStopped = new(
            @"配置组\s*""[^""]+""\s*(?:执行结束|未成功完成)" +
            @"|取消执行配置组\s*[:：]" +
            @"|停止快捷键.*?按下" +
            @"|停止当前执行任务" +
            @"|任务已停止|任务结束|→\s*""任务结束""" +
            @"|已停止运行|中断执行",
            RegexOptions.Compiled);

        // ── 对外读接口（全部无锁读不可变快照）────────────────────────

        /// <summary>取某账号的快照；没有则返回 null（= 未绑定或尚未扫描）。</summary>
        public static BgiLogSnapshot? Snapshot(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            bool lan = LanAgentHost.IsPaired(accountId);
            lock (Sync) return Entries.TryGetValue(accountId, out var e) && e.LanSource == lan ? Cached(e) : null;
        }

        internal static BgiLogTail? ReadAutomationTail(string accountId, string userName, bool refresh)
        {
            Entry? entry;
            string file;
            bool lan = LanAgentHost.IsPaired(accountId);
            lock (Sync)
            {
                if (!Entries.TryGetValue(accountId, out entry) && !lan && userName.Length > 0)
                    entry = Entries.Values.FirstOrDefault(e =>
                        !e.LanSource && string.Equals(e.UserName, userName, StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.LanSource != lan) return null;
                file = entry.LogFile;
            }
            if (refresh && file.Length > 0)
            {
                // Sample the source on the automation's tick, even if the watcher was coalesced
                // or the collector's background tick hasn't run yet.
                bool changed = false;
                try
                {
                    if (entry.LanSource || LanAgentHost.IsPaired(accountId)) return entry.PublishedTail;
                    var info = new FileInfo(file);
                    if (info.Exists && (info.Length != entry.Cursor || info.LastWriteTime != entry.LastWrite ||
                        Volatile.Read(ref entry.Dirty) != 0))
                        lock (entry.StepGate)
                            if (string.Equals(entry.LogFile, file, StringComparison.OrdinalIgnoreCase))
                                changed = Pump(entry, new FileInfo(file));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (changed)
                    try { Changed?.Invoke(); } catch { }
            }
            return entry.PublishedTail;
        }

        internal static (string Name, DateTime StartedAt)? CurrentGroupForDisplay(AccountState? state)
        {
            if (state is not { BgiRunning: true, Bound: true }) return null;
            var runtime = BgiRuntimeStatus.ForDisplay(state);
            if (runtime is { Running: false }) return null;
            var fromLog = LogGroupForDisplay(state);
            if (runtime?.CurrentGroup is { } group && !IsBogusGroupName(group))
                return (group, fromLog is { } log && string.Equals(group, log.Name, StringComparison.OrdinalIgnoreCase)
                    ? log.StartedAt : DateTime.MinValue);
            if (runtime is { ExecutionIdentityAvailable: true, ExecutionKind.Length: > 0 }
                && !string.Equals(runtime.ExecutionKind, "Group", StringComparison.OrdinalIgnoreCase)) return null;
            return fromLog;
        }

        internal static (string Group, string RunId)? CurrentRunForDisplay(AccountState? state)
        {
            if (state == null || CurrentGroupForDisplay(state) is not { } group
                || RunRecordCollector.OpenGroupForDisplay(state.UserName) is not { } run
                || !string.Equals(run.Name, group.Name, StringComparison.OrdinalIgnoreCase))
                return null;
            lock (Sync)
            {
                if (!Entries.TryGetValue(state.AccountId, out var entry) || entry.BgiPid != state.BgiPid
                    || !OpenRunMatchesLog(entry, run.StartedAt, run.SourceFile)) return null;
                // After resuming a log cursor, the first repeated group tag can be newer than the recovered run.
                return entry.ResumedFile || GroupLogStart(run.StartedAt) >= GroupLogStart(group.StartedAt)
                    ? (run.Name, run.RunId) : null;
            }
        }

        private static (string Name, DateTime StartedAt)? LogGroupForDisplay(AccountState state)
        {
            var open = RunRecordCollector.OpenGroupForDisplay(state.UserName);
            lock (Sync)
            {
                if (!Entries.TryGetValue(state.AccountId, out var entry) || entry.BgiPid <= 0
                    || !string.Equals(entry.UserName, state.UserName, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(entry.BgiExe, state.BgiPath, StringComparison.OrdinalIgnoreCase)) return null;

                (string Name, DateTime StartedAt)? live = entry.CurrentGroup.Length > 0 && !IsBogusGroupName(entry.CurrentGroup)
                    && (!entry.CurrentGroupFromDb || entry.CurrentGroupAt >= entry.DisplaySourceChangedAt)
                    ? (entry.CurrentGroup, entry.CurrentGroupAt) : null;
                if (open is not { } run || string.IsNullOrWhiteSpace(run.Name) || IsBogusGroupName(run.Name)
                    || !OpenRunMatchesLog(entry, run.StartedAt, run.SourceFile)) return live;

                // A newer live start can arrive before the collector has opened its row.
                if (live is { } current && GroupLogStart(run.StartedAt) <= GroupLogStart(current.StartedAt)) return live;
                return (run.Name, run.StartedAt);
            }
        }

        private static bool OpenRunMatchesLog(Entry entry, DateTime startedAt, string sourceFile)
        {
            if (entry.BgiProcessStart == DateTime.MinValue || startedAt < GroupLogStart(entry.BgiProcessStart)
                || startedAt < entry.DisplaySourceChangedAt || GroupLogStart(startedAt) <= GroupLogStart(entry.StoppedAt))
                return false;

            // Restored SQLite runs store the basename. Live runs also carry the full path.
            string file = entry.LogFile.Length > 0 ? entry.LogFile : entry.StatusSourceFile;
            return file.Length > 0 && (string.Equals(sourceFile, file, StringComparison.OrdinalIgnoreCase)
                || string.Equals(sourceFile, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsBogusGroupName(string? name)
            => name != null && (name.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                || name.Contains("was canceled", StringComparison.OrdinalIgnoreCase)
                || name.Contains("was cancelled", StringComparison.OrdinalIgnoreCase));

        internal static BgiSessionProgress? SessionProgressFor(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            lock (Sync)
                return Entries.TryGetValue(accountId, out var entry) ? Volatile.Read(ref entry.SessionProgress) : null;
        }

        internal static string TaskElapsedForDisplay(AccountState? state)
            => state == null ? "" : TaskElapsedForDisplay(state, SessionProgressFor(state.AccountId),
                BgiRuntimeStatus.ForDisplay(state));

        internal static string TaskElapsedForDisplay(AccountState? state, BgiSessionProgress? progress,
            BgiRuntimeStatus.Snapshot? runtime)
        {
            if (state is not { BgiRunning: true, BgiPid: > 0 } || progress == null || progress.ProcessId != state.BgiPid
                || runtime is { Running: false } or { ExecutionStopRequested: true } || !progress.MatchesTask(runtime?.TaskName))
                return "";

            bool allowEstimate;
            lock (Sync)
            {
                if (!Entries.TryGetValue(state.AccountId, out var entry) || entry.BgiPid != progress.ProcessId
                    || !ReferenceEquals(Volatile.Read(ref entry.SessionProgress), progress)) return "";
                // A paused task can still report its own elapsed time. A wall-clock estimate cannot account for a pause.
                if (runtime is { TaskPaused: true } && progress.TaskStartedAt != DateTime.MinValue)
                    Volatile.Write(ref entry.PausedTask, progress);
                var paused = Volatile.Read(ref entry.PausedTask);
                allowEstimate = runtime is { Running: true, TaskPaused: false } && (paused == null || paused.ProcessId != progress.ProcessId
                    || paused.TaskStartedAt != progress.TaskStartedAt || paused.TimedTaskName != progress.TimedTaskName);
            }
            return BgiStatus.FormatTaskElapsed(progress.ReportedElapsed, progress.TaskStartedAt, DateTime.Now, allowEstimate);
        }

        // Only the earnings endpoint needs a detached daily aggregate. Copy it under
        // the account's log lock on the request thread, then serialize outside the lock.
        internal static DailyStats DailyStatsForWeb(string accountId)
        {
            Entry? entry;
            lock (Sync) Entries.TryGetValue(accountId, out entry);
            if (entry == null) return new DailyStats();
            lock (entry.StepGate)
            {
                if (entry.LanSource != LanAgentHost.IsPaired(accountId)) return new DailyStats();
                DateTime todayAtSource = entry.SourceUtcOffset is TimeSpan offset
                    ? DateTimeOffset.UtcNow.ToOffset(offset).Date : DateTime.Today;
                if ((!entry.LanSource && entry.BgiExe.Length == 0) || entry.Today.Day != todayAtSource)
                    return new DailyStats { Day = todayAtSource };
                var today = entry.Today;
                return new DailyStats
                {
                    Day = today.Day,
                    DogfoodExp = today.DogfoodExp,
                    DogfoodMora = today.DogfoodMora,
                    DogfoodRoutes = today.DogfoodRoutes,
                    LastDogfoodRoute = today.LastDogfoodRoute,
                    Picks = new Dictionary<string, int>(today.Picks, StringComparer.OrdinalIgnoreCase),
                    Groups = new HashSet<string>(today.Groups, StringComparer.OrdinalIgnoreCase)
                };
            }
        }

        public static BgiLogSnapshot? SnapshotByUser(string userName)
        {
            if (string.IsNullOrWhiteSpace(userName)) return null;
            lock (Sync)
            {
                foreach (var e in Entries.Values)
                    if (!e.LanSource && string.Equals(e.UserName, userName, StringComparison.OrdinalIgnoreCase)) return Cached(e);
            }
            return null;
        }

        /// <summary>尾窗拼成的原文（供日志条件匹配；按时间窗裁剪由调用方负责）。</summary>
        public static string RecentText(string accountId)
        {
            var snap = Snapshot(accountId);
            if (snap == null || snap.Tail.Count == 0) return "";
            var sb = new StringBuilder(snap.Tail.Count * 96);
            foreach (var l in snap.Tail) sb.AppendLine(l.Text);
            return sb.ToString();
        }

        /// <summary>数据中心当前常驻字符总量（界面哨兵）。</summary>
        public static long ResidentChars()
        {
            lock (Sync)
            {
                long n = 0;
                foreach (var e in Entries.Values)
                {
                    n += e.TailChars;
                    n += e.CurrentGroup.Length + e.OneDragon.Length;
                    foreach (var g in e.PicksByGroup.Values) n += g.Count * 32;
                }
                return n;
            }
        }

        // ── 事件驱动：文件变化即刻解析 ────────────────────────────────

        /// <summary>
        /// 为某账号的日志文件建立/更新 FileSystemWatcher。
        ///
        /// ★ 只在「已绑定且日志文件确定」时调用；未绑定账号零 IO。
        /// ★ 文件路径变化（换配置组、跨天滚动）时自动重建 watcher。
        /// </summary>
        private static void EnsureWatcher(Entry e)
        {
            try
            {
                string file = e.LogFile;
                if (string.IsNullOrWhiteSpace(file)) { StopWatcher(e); return; }
                string dir = Path.GetDirectoryName(file) ?? "";
                if (dir.Length == 0 || !Directory.Exists(dir)) { StopWatcher(e); return; }

                // 已经在跟同一个文件 → 不动
                if (e.Watcher != null)
                {
                    string cur = e.Watcher.Path ?? "";
                    string curFilter = e.Watcher.Filter ?? "";
                    if (string.Equals(Path.Combine(cur, curFilter), file, StringComparison.OrdinalIgnoreCase))
                        return;
                    StopWatcher(e);
                }

                var w = new FileSystemWatcher(dir)
                {
                    Filter = Path.GetFileName(file),
                    NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.FileName,
                    IncludeSubdirectories = false,
                    // ★ 不用 InternalBufferSize 默认值（8KB）：BGI 满速写日志时
                    //   容易被撑爆丢事件。32KB 足够，内存代价可忽略。
                    InternalBufferSize = 32 * 1024,
                };
                FileSystemEventHandler onChanged = (_, __) => PumpByEvent(e);
                RenamedEventHandler onRenamed = (_, __) => PumpByEvent(e);
                w.Changed += onChanged;
                w.Created += onChanged;
                w.Renamed += onRenamed;
                w.Error += (_, __) =>
                {
                    // 缓冲区溢出等：重建 watcher，靠轮询兜底期间不会丢数据
                    try { StopWatcher(e); EnsureWatcher(e); } catch { }
                };
                w.EnableRaisingEvents = true;
                e.Watcher = w;
            }
            catch
            {
                // watcher 建不起来不是致命问题：轮询仍会读，
                // 只是延迟回到轮询周期。
                StopWatcher(e);
            }
        }

        private static void StopWatcher(Entry e)
        {
            try
            {
                if (e.Watcher == null) return;
                e.Watcher.EnableRaisingEvents = false;
                e.Watcher.Dispose();
            }
            catch { }
            finally { e.Watcher = null; }
        }

        /// <summary>
        /// watcher 触发：**只置标记**，不做任何 IO 或解析。
        ///
        /// ★ 为什么不在这里直接解析：
        ///   BGI 满速写日志时每秒能触发几十次 Changed 事件，
        ///   每次解析都要读文件 + 正则匹配 + 更新统计（实测约 8ms），
        ///   叠加起来 CPU 直接飙到 25%。实测数据：日志每秒只写 1KB，
        ///   却消耗 25% 单核 —— 全是重复解析的开销。
        ///
        /// ★ 现在的做法：置标记后立刻返回（纳秒级），
        ///   由 ServiceTick() 每 1 秒统一消费一次。
        ///   无论写入多频繁，最多每秒解析一次，且**不会丢数据** ——
        ///   Pump() 用字节游标，从 Cursor 一路读到 EOF，中间不跳过任何字节。
        /// </summary>
        private static void PumpByEvent(Entry e)
        {
            try { Interlocked.Exchange(ref e.Dirty, 1); } catch { }
        }

        /// <summary>
        /// 1 秒合并窗口：消费所有待解析的账号。
        ///
        /// 调用方：TickHub 每 1 秒一次（见 EnsureServiceTick）。
        /// 与 Tick() 的区别：Tick 会顺便发现新账号/新文件；
        /// 这里只处理「已知且文件在动」的账号，开销极小。
        /// </summary>
        private static void ServiceTick()
        {
            List<Entry>? work = null;
            lock (Sync)
            {
                foreach (var e in Entries.Values)
                {
                    if (e.Dirty == 0 && e.BgiExe.Length == 0 && !e.LanSource) continue;
                    (work ??= new List<Entry>()).Add(e);
                }
            }
            if (work == null) return;

            var budgetSw = System.Diagnostics.Stopwatch.StartNew();
            bool any = false;
            int liveStart = _nextLive % work.Count;
            _nextLive = (liveStart + 1) % work.Count;
            for (int i = 0; i < work.Count && budgetSw.ElapsedMilliseconds < LiveTickBudgetMs; i++)
            {
                int index = (liveStart + i) % work.Count;
                var e = work[index];
                if (!Monitor.TryEnter(e.StepGate)) continue;
                try
                {
                    if (!IsTracked(e)) continue;
                    bool dirty = Interlocked.Exchange(ref e.Dirty, 0) != 0;
                    bool? alive = e.BgiPid > 0 ? ProcessAlive(e.BgiPid, e.BgiProcessStart) : null;
                    if (!dirty && !e.LanSource)
                    {
                        DateTime now = DateTime.Now;
                        if (e.BgiPid > 0 && (now - e.LastAliveCheck).TotalSeconds >= 30)
                        {
                            e.LastAliveCheck = now;
                            try { RunRecordCollector.ObserveBgiState(e.UserName, 0, alive, e.LogFile); } catch { }
                        }
                        if (alive != false) continue;
                    }
                    any |= StepEntry(e, e.UserName, null, alive == false, includeBackfill: false, LiveSliceBytes);
                    if (budgetSw.ElapsedMilliseconds >= LiveTickBudgetMs) _nextLive = (index + 1) % work.Count;
                }
                catch { }
                finally { Monitor.Exit(e.StepGate); }
            }

            if (any)
            {
                try { Changed?.Invoke(); } catch { }
            }

            int historyStart = _nextHistory % work.Count;
            _nextHistory = (historyStart + 1) % work.Count;
            for (int i = 0; i < work.Count && budgetSw.ElapsedMilliseconds < ServiceTickBudgetMs; i++)
            {
                int index = (historyStart + i) % work.Count;
                var e = work[index];
                if (!Monitor.TryEnter(e.StepGate)) continue;
                try
                {
                    var state = e.Backfill;
                    if (!IsTracked(e) || state.Suspended ||
                        (state.Initialized && state.PendingIngest == null && state.FileIndex >= state.Pending.Count))
                        continue;
                    if (e.LanSource)
                    {
                        if (!LanAgentHost.IsPaired(e.AccountId)) continue;
                    }
                    else if (e.BgiExe.Length == 0 || (e.LogFile.Length == 0 && e.Error != WaitingForDailyLog)
                        || LanAgentHost.IsPaired(e.AccountId)
                        || !string.Equals(e.BgiExe, BgiPathResolver.GetBoundPath(e.UserName), StringComparison.OrdinalIgnoreCase)
                        || BgiPathResolver.HasSharedBoundDirectory(e.UserName, e.BgiExe))
                        continue;
                    // A quiet round can preserve the normal throughput. Near the deadline leave a smaller slice.
                    int remainingMs = ServiceTickBudgetMs - (int)budgetSw.ElapsedMilliseconds;
                    PumpBackfill(e, e.BgiExe, remainingMs >= 600 ? BackfillBytesPerTick : HistorySliceBytes);
                    if (budgetSw.ElapsedMilliseconds >= ServiceTickBudgetMs) _nextHistory = (index + 1) % work.Count;
                }
                catch { }
                finally { Monitor.Exit(e.StepGate); }
            }
        }

        private static bool IsTracked(Entry entry)
        {
            lock (Sync) return Entries.TryGetValue(entry.AccountId, out var current) && ReferenceEquals(current, entry);
        }

        /// <summary>
        /// 用 PID 判断进程是否还活着。
        /// ★ 0.012ms，比枚举全部进程（23.7ms）便宜约 2000 倍。
        /// ★ PID 可能被复用（极端情况），但配合 30 秒一次的
        ///   AccountStateCenter 全量刷新足以兜住。
        /// </summary>
        private static bool? ProcessAlive(int pid, DateTime expectedStart = default)
        {
            if (pid <= 0) return false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return !p.HasExited && (expectedStart == DateTime.MinValue || p.StartTime == expectedStart);
            }
            catch (ArgumentException) { return false; }
            catch { return null; }
        }

        private static bool ObserveProcess(Entry entry, BgiLogWatcher.Instance? process)
        {
            entry.ProcessObserved = true;
            int pid = process?.Pid ?? 0;
            DateTime start = process?.StartTime ?? DateTime.MinValue;
            if (start == DateTime.MaxValue) start = DateTime.MinValue;
            if (pid != entry.BgiPid)
            {
                // 枚举偶发缺项，或同一会话暂时选中了另一个实例。只有原进程确实退出才切换。
                if (entry.BgiPid > 0 && ProcessAlive(entry.BgiPid, entry.BgiProcessStart) != false) return false;
                entry.ClearCurrentGroup();
                entry.BgiPid = pid;
                entry.BgiProcessStart = start;
            }
            else
            {
                if (start == DateTime.MinValue || entry.BgiProcessStart == start) return false;
                // 同一 PID 的两个已知启动时间不同，说明 PID 被复用。
                if (entry.BgiProcessStart != DateTime.MinValue ||
                    (entry.CurrentGroup.Length > 0 && entry.CurrentGroupAt < GroupLogStart(start)))
                    entry.ClearCurrentGroup();
                else
                    entry.GroupRevision++;
                entry.BgiProcessStart = start;
            }
            entry.Version++;
            return true;
        }

        // ── 1 秒节拍（TickHub）──────────────────────────────────────

        private static IDisposable? _tickSub;

        /// <summary>启动 1 秒合并窗口。幂等，重复调用无副作用。</summary>
        public static void EnsureServiceTick()
        {
            if (_tickSub != null) return;
            // ★ 后台订阅：ServiceTick 内部是同步文件读 + 行解析，跑在 UI 线程
            //   会每秒卡一次界面。迁到线程池；Changed 事件本身在后台线程抛，
            //   订阅方（LaunchPage.OnLogCenterChanged）已用 Dispatcher.InvokeAsync 切回 UI。
            try { _tickSub = TickHub.RegisterBackground("BgiLogCenter.Tick", 1, ServiceTick); } catch { }
        }

        /// <summary>停止节拍（退出时调用）。</summary>
        public static void StopServiceTick()
        {
            try { _tickSub?.Dispose(); } catch { }
            _tickSub = null;
        }

        /// <summary>账号是否已绑定 BGI 路径（= 用户填过）。</summary>
        public static bool IsBound(string userName) => BgiPathResolver.IsPinned(userName);

        // ── 主循环 ──────────────────────────────────────────────────

        /// <summary>
        /// 刷新一轮。只处理**已绑定**的账号；其余账号零 IO。
        /// 由 AccountStateCenter 的 1 Hz 循环调用。
        /// </summary>
        public static void Tick(IEnumerable<Account> accounts)
            => Tick(accounts, null);

        internal static void Tick(IEnumerable<Account> accounts, Func<Account, BgiLogWatcher.Instance?>? processForAccount)
        {
            var list = accounts?.Where(a => a != null).ToList() ?? new List<Account>();

            // 首次调用时启动 1 秒合并窗口（幂等）
            if (list.Count > 0) EnsureServiceTick();

            // ★ 不再枚举进程：日志路径由配置推导，PID 缓存在 Entry 里。
            bool any = false;
            foreach (var acc in list)
            {
                try
                {
                    bool lan = LanAgentHost.IsPaired(acc.Id);
                    if (Step(acc, lan ? null : processForAccount?.Invoke(acc), processForAccount != null,
                        includeBackfill: processForAccount == null)) any = true;
                }
                catch (Exception ex)
                {
                    lock (Sync)
                    {
                        if (!Entries.TryGetValue(acc.Id, out var e)) { e = new Entry { AccountId = acc.Id }; Entries[acc.Id] = e; }
                        e.UserName = acc.UserName ?? "";
                        e.Error = ex.GetType().Name + ": " + ex.Message;
                        e.Version++;
                    }
                }
            }

            // 清掉已删除账号的条目，避免越积越多。
            // ★★ t63（architect 审查 P0-3，watcher 泄漏）：
            //   原来直接 Entries.Remove(id) —— 但该 Entry 的 FileSystemWatcher 没 Dispose！
            //   watcher 持有内核句柄 + 线程池回调，且 onChanged 闭包捕获 Entry
            //   （钉住 64KB Pending + Tail + PicksByGroup）→ 反复改配置会只增不减。
            var alive = new HashSet<string>(list.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            var toRemove = new List<Entry>();
            lock (Sync)
            {
                foreach (var kv in Entries.ToList())
                    if (!alive.Contains(kv.Key)) { toRemove.Add(kv.Value); Entries.Remove(kv.Key); }
            }
            // ★ 必须在锁外 Dispose（StopWatcher 内部会 Stop/Timer 操作，避免死锁）
            foreach (var dead in toRemove) { try { StopWatcher(dead); } catch { } }

            if (any) { try { Changed?.Invoke(); } catch { } }
        }

        /// <summary>
        /// 接入文件时复用已加载的游标和长度，报告未读区间。
        /// 结果写入 LogBus（可观测）；补采由 Pump 按 MaxBytesPerTick 预算分批消化，不阻塞启动。
        /// </summary>
        private static void ReportBacklog(Entry e, long len)
        {
            try
            {
                long pending = Math.Max(0, len - e.Cursor);
                if (pending > 8 * 1024 * 1024)
                {
                    // 未读区间过大 → 记「补采中」，分多个 tick 消化
                    LogBus.Info("采集·补采中", e.UserName + " 未读 " + (pending / 1024 / 1024) + " MB，分批补采（不阻塞启动）");
                }
                else if (pending > 0)
                {
                    LogBus.Ok("采集·断点续传", e.UserName + " 从断点续读，待补 " + pending + " 字节");
                }
            }
            catch { }
        }

        // ── t55 历史回填 ─────────────────────────────────────────────
        //
        //  ★ 设计取舍：**不占用 Pump 的预算**，而是独立一次性扫（每份日志最多一次）。
        //    理由：历史日志是「补账」，不影响实时跟随；如果混进 Pump 会和今天的日志抢预算，
        //    导致实时数据延迟。这里按「每份文件一个标记」保证只扫一次。
        //  ★ 只回填 cursor 不存在的文件（= 从未采过）。已采过的靠断点续传，不重复。
        //  ★ 失败绝不抛出：回填是尽力而为，坏了不能影响主采集。
        // ── t56：回填改成「每 tick 一小片」，低优先级，不阻塞实时采集与 UI ──
        //
        //  为什么改：v1~v3 是**一次性同步跑完**（7 份日志约 250MB / 40 秒，CPU 满载），
        //  用户体感「刚启动就卡」。数据中心原则是「不能影响正常使用」。
        //
        //  新模型：
        //    · 状态机挂在每次 Step 里（1Hz），每 tick 最多处理 BackfillBytesPerTick 字节；
        //    · 默认 1MB/tick ≈ 每秒 1MB ≈ 250MB 约 4 分钟补齐，期间界面/游戏完全不受影响；
        //    · 优先级天然低于实时：Pump（今天的日志）先跑，回填用剩余时间；
        //    · 每片处理完立即落 cursor，断电/退出最多丢 1MB（幂等，下次续）。
        private const int BackfillBytesPerTick = 1024 * 1024;   // 1MB / 秒

        /// <summary>回填状态（按账号/文件推进，跨 tick 保持）。</summary>
        private sealed class BackfillState
        {
            public List<string> Pending = new();   // 待回填文件（按日期升序）
            public int FileIndex;
            public readonly BgiLogReadCursor ReadCursor = new();
            public bool Initialized;               // 是否已扫描过待办列表

            // ★★ t68（用户明确要求的三条保护机制）：

            /// <summary>
            /// 失败计数。**同一文件连续失败达到上限就放弃它，不再重试。**
            /// 用户原话：「失败不继续，也不再重试」。
            /// 为什么按文件计数而不是全局：一份日志坏了不该拖累其它文件；
            /// 但也不能无限重试同一份坏文件把日志刷爆。
            /// </summary>
            public int FailStreak;

            /// <summary>连续失败上限。达到即把该文件标记为「放弃」并前进。</summary>
            public const int MaxFailStreak = 3;

            /// <summary>
            /// 本次会话已消耗的回填时间（毫秒）。**总量封顶后天内不再继续。**
            /// 用户原话：「性能占用一定要控制」。
            /// 极端情况（21 天 900MB）也不允许长时间吃 CPU —— 用完预算就停，
            /// 下次启动重新计算（cursor 已落盘，不会重做）。
            /// </summary>
            public long SpentMs;

            /// <summary>单次会话回填总预算：5 分钟。超出即优雅停止。</summary>
            public const long SessionBudgetMs = 5 * 60 * 1000;

            /// <summary>是否已因超预算/连续失败而停止（本会话不再推进）。</summary>
            public bool Suspended;

            /// <summary>放弃的文件名列表（只用于日志与诊断，不参与推进）。</summary>
            public List<string> GaveUp = new();

            /// <summary>
            /// ★ B1（断点续传）：文件名 → 入队时确定的「期望起始读取偏移」。
            ///   两种来源：① 游标没读完 → ResumeFrom[f] = 持久化游标（续读）；
            ///   ② 库里该天零记录（CheckMissingDaysAsync 补入）→ 0（重读，幂等去重兜底）。
            ///   开始处理某文件时初始化读取位置，处理完移除。
            /// </summary>
            public readonly Dictionary<string, long> ResumeFrom = new(StringComparer.OrdinalIgnoreCase);
            public readonly BgiLogParser.Stream LogStream = new();
            public string LogStreamFile = "";
            public string SourceIdentity = "";
            public string SourceFingerprint = "";
            public PendingIngest? PendingIngest;
            public Dictionary<string, LanAgentLogs.LogFile>? LanFiles;
            public readonly Dictionary<string, long> LanQueuedLengths = new(StringComparer.OrdinalIgnoreCase);
            public LanAgentLogs.LogSnapshot? LastLanSnapshot;
            public bool DogfoodRepairQueued;
        }




        /// <summary>
        /// ★ t68：异步核查「游标已读完但库里没数据」的日志文件，补进回填队列。
        ///
        /// 用户明确要求：**回填必须有依据 —— 日志存在且数据库缺失**。
        /// 只有「日志读过了」不够，还要确认「库里真的有这天的记录」。
        ///
        /// ★ 全程异步，不阻塞 ServiceTick。★ 失败静默（回填是尽力而为）。
        /// </summary>
        private static async Task CheckMissingDaysAsync(Entry e, List<string> files, BackfillState bs)
        {
            try
            {
                await Task.Delay(3000).ConfigureAwait(false);   // 让启动先忙完
                foreach (string f in files)
                {
                    if (string.IsNullOrWhiteSpace(f)) continue;
                    // files contains only verified nonempty, fully-read historical files.
                    if (!RunRecordCollector.TryFileDay(f, out long fileDayMs)) continue;

                    string day = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                        .AddMilliseconds(fileDayMs).ToLocalTime().ToString("yyyy-MM-dd");

                    int cnt = 0;
                    try { cnt = await RunRecordStore.CountRunsOnDayAsync(e.UserName, day).ConfigureAwait(false); }
                    catch { continue; }

                    if (cnt <= 0)
                    {
                        lock (e.StepGate)
                        {
                            if (e.Backfill != bs) return;
                            if (!bs.Pending.Contains(f))
                            {
                                bs.Pending.Add(f);
                                // ★ B1：库里零记录 → 从头重读（0）；幂等去重兜底不产生重复。
                                bs.ResumeFrom[f] = 0;
                            }
                            // Append only: FileIndex and Offset must continue to identify the active file.
                        }
                        LogBus.Info("采集·历史回填补充", e.UserName + " " + Path.GetFileName(f)
                            + " 库中无 " + day + " 的记录，安排回填");
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 推进一小片历史回填（每次 Step 调一次）。返回 true 表示本次有进展（供 Changed 事件）。
        /// 设计：**绝不长时间占用线程** —— 单次最多读 BackfillBytesPerTick 字节。
        /// </summary>
        private static bool PumpBackfill(Entry e, string exe, int sliceBytes = BackfillBytesPerTick)
        {
            var bs = e.Backfill;
            if (string.IsNullOrWhiteSpace(exe) && bs.LanFiles == null) return false;
            if (!FinishPendingIngest(ref bs.PendingIngest)) return false;

            // ① 首次：扫描待回填文件列表（只扫一次，很轻）
            if (!bs.Initialized)
            {
                bs.Initialized = true;
                try
                {
                    // ★ t66：回填窗口用独立配置 BgiBackfillDays（默认 7，可调 1~60）。
                //   原来复用 RunDbRetentionDays（留存天数），两者语义不同：
                //   想多采历史但不留那么久，就会被绑死。
                int days = Math.Clamp(App.Config?.Settings?.BgiBackfillDays ?? 7, 1, 60);
                    var files = BgiLogWatcher.RecentHistory(exe, days);
                    QueueDogfoodRepair(e, files.Select(file => new DogfoodRepairFile(file.FullName))
                        .Prepend(new DogfoodRepairFile(e.LogFile)));
                    var verifyInDb = new List<string>();
                    foreach (var file in files)
                    {
                        string f = file.FullName;

                        // ★★ t66 修复（11-25 卡在 9/36.9 MB 的根因）：
                        //
                        //   原逻辑：只有「完全没有游标」的文件才加入待办。
                        //   后果：**采到一半中断的文件永远补不上**。
                        //   实测：11-25 的日志 cursor=9.44MB / file_length=36.89MB，
                        //   因为昨天 21:14 回填被中断，之后再启动就认为「已采过」直接跳过，
                        //   剩下 27.4 MB 永远进不了库 —— 那天只有 14 条 run（其它天 28~42 条）。
                        //
                        //   正确逻辑：**游标 < 文件长度 就要继续**（断点续传）。
                        //   LoadCursor 返回 -1 表示没游标，从 0 开始；
                        //   返回 >=0 且 < 长度 表示没采完，从游标处继续；
                        //   返回 == 长度 才是真采完了。
                        // ★★ t68（用户要求「回填要有依据：日志存在且数据库缺失」）：
                        //
                        //   原来只看游标 —— 后果是：如果数据库被清空（或换库）但 cursor 还在，
                        //   那天的数据**永远补不回来**（因为 cursor 说「采过了」）。
                        //   实测过这个坑：清空 run.db 后 11-25 只有 14 条，怎么重启都不补。
                        //
                        //   现在三重依据：
                        //     ① 日志文件存在且非空；
                        //     ② 游标 < 文件长度（没读完）；**或** 该日期在库里零记录（库缺失）；
                        //     ③ 文件名日期在回填窗口内（RecentHistory 已保证）。
                        long lenNow = file.Length;
                        long cur = -1;
                        try
                        {
                            using var input = OpenLog(f);
                            lenNow = input.Length;
                            cur = ResumeOffset(e.AccountId, f, BgiLogFileIdentity.Read(input), input, out _);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }

                        bool notFullyRead = cur < 0 || cur < lenNow;     // ② 没读完

                        // ★★ t68：**不在 tick 里同步查库**（会阻塞 ServiceTick）。
                        //   这里只按「游标没读完」筛选；「库里缺该日数据」的判定
                        //   交给独立的异步补查（见 CheckMissingDaysAsync），
                        //   由它在后台一次性算完再补进 Pending。
                        if (notFullyRead)
                        {
                            bs.Pending.Add(f);
                            // ★ B1：游标续读 —— 从持久化游标处继续，绝不从头重读。
                            bs.ResumeFrom[f] = cur < 0 ? 0 : cur;
                        }
                        else verifyInDb.Add(f);
                    }
                    if (bs.Pending.Count > 0)
                        LogBus.Ok("采集·历史回填", e.UserName + " 待回填 " + bs.Pending.Count
                            + " 份历史日志（低优先级后台分批处理）");

                    // ★★ t68（用户要求「回填要有依据：日志存在且数据库缺失」）：
                    //   **异步**核查「游标已读完、但库里没有该日数据」的文件，
                    //   补进 Pending。
                    //
                    //   为什么异步：查 COUNT(*) 要走 EnqueueQuery（单线程写队列），
                    //   在 1Hz 的 ServiceTick 里同步等待它会阻塞采集线程 ——
                    //   那正是我 t63 修掉的坑，不能又踩回去。
                    //
                    //   为什么要查：游标只说明「日志被读过」，不说明「数据在库里」。
                    //   清库/换库后游标仍在，那天的数据就永远补不回来（实测过）。
                    if (verifyInDb.Count > 0) _ = CheckMissingDaysAsync(e, verifyInDb, bs);
                }
                catch { }
                return false;   // 本 tick 只做初始化，不干活
            }

            // ★★ t68：熔断 —— 本会话已超预算或已停止，直接返回。
            //   用户要求「性能占用一定要控制」，所以宁可少采也不长期占用。
            if (bs.Suspended) return false;
            if (bs.SpentMs >= BackfillState.SessionBudgetMs)
            {
                if (!bs.Suspended)
                {
                    bs.Suspended = true;
                    LogBus.Warn("采集·历史回填暂停", e.UserName + " 已达单次上限 "
                        + (BackfillState.SessionBudgetMs / 60000) + " 分钟，剩余 "
                        + Math.Max(0, bs.Pending.Count - bs.FileIndex) + " 份下次启动继续");
                }
                return false;
            }

            // ② 没有待办 → 结束
            if (bs.FileIndex >= bs.Pending.Count) return false;
            if (!RunRecordStore.IsHealthy || RunRecordStore.PendingWriteCount > 2000) return false;

            string current = bs.Pending[bs.FileIndex];
            var sliceSw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                bool missing = false;
                LanAgentLogs.LogFile? lanFile = null;
                var fi = bs.LanFiles == null ? BgiLogWatcher.ProbeDailyPath(current, out missing)
                    : bs.LanFiles.TryGetValue(current, out lanFile) ? new FileInfo(current) : null;
                if (fi == null && !missing)
                {
                    // Unavailable, not confirmed absent: keep its persisted progress for re-entry.
                    bs.FileIndex++; bs.ReadCursor.Reset(); bs.FailStreak = 0;
                    return false;
                }
                if (fi == null || fi.Length <= 0)
                {
                    bs.FileIndex++; bs.ReadCursor.Reset();
                    bs.FailStreak = 0;
                    return false;
                }
                long len;
                string identity;
                long writeTicks;
                bool notifyFileChanged;
                string restoreState = "";

                // ★★ B1（2026-11-26 修复断点续传重复）：开始处理某文件时，按入队时记录的
                //   期望起始偏移初始化 bs.Offset。原实现只判断「游标 < 文件长度」就把文件塞进
                //   待办，却**从 0 开始重读** —— 重启一次，历史文件就从头回填一遍，叠加
                //   chunk_offset 去重失效造成海量重复（实测 11426 组 pick + 32936 组 raw）。
                //   恢复后：中断的文件从游标处续读，不漏不重。
                // ③ 读一小片（严格限量，不阻塞）
                string chunk = "";
                using (var fs = OpenLog(current))
                {
                    len = lanFile?.Length ?? fs.Length;
                    identity = BgiLogFileIdentity.Read(fs);
                    writeTicks = File.GetLastWriteTime(fs.SafeFileHandle).Ticks;
                    bool samePath = string.Equals(bs.LogStreamFile, current, StringComparison.OrdinalIgnoreCase);
                    bool replaced = samePath && (bs.SourceIdentity != identity || bs.ReadCursor.Offset > len ||
                        PrefixChanged(fs, bs.ReadCursor.CommittedOffset, bs.SourceFingerprint));
                    notifyFileChanged = !samePath || replaced;
                    if (notifyFileChanged)
                    {
                        bool replay = bs.ResumeFrom.Remove(current, out long wanted) && wanted == 0;
                        if (replaced || replay) IngestCursorStore.Reset(e.AccountId, current);
                        long offset = replaced || replay ? 0 : ResumeOffset(e.AccountId, current, identity, fs, out restoreState);
                        bs.ReadCursor.Reset(offset);
                        PrimeLogStream(fs, bs.ReadCursor.Offset, current, bs.LogStream, lanFile?.UtcOffset);
                        bs.LogStreamFile = current;
                        bs.SourceIdentity = identity;
                    }
                    int want = (int)Math.Min(len - bs.ReadCursor.Offset, sliceBytes);
                    if (want > 0) chunk = bs.ReadCursor.Read(fs, new byte[want], want);
                    bs.SourceFingerprint = BgiLogFileIdentity.Fingerprint(fs, bs.ReadCursor.CommittedOffset);
                }
                bool atEnd = bs.ReadCursor.Offset >= len;
                (string RunId, string Json) openState = default;
                var batch = RunRecordStore.CaptureIngest(() => {
                    using var _ = RunRecordCollector.EnterBackfillMode();
                    RunRecordCollector.RestoreIngestState(e.RecordAccount, current, restoreState, lanFile?.UtcOffset);
                    if (notifyFileChanged) RunRecordCollector.OnFileChanged(e.RecordAccount, current, lanFile?.UtcOffset);
                    if (chunk.Length > 0)
                        RunRecordCollector.Feed(e.RecordAccount, new BgiLogBatch(chunk, current, stream: bs.LogStream,
                                sourceUtcOffset: lanFile?.UtcOffset),
                            current, len, writeTicks, IngestSource(current, identity, bs.ReadCursor));
                    if (lanFile == null && atEnd && BgiDailyLogProbe.IsHistory(current, DateTime.Today))
                        RunRecordCollector.CloseOpenForBackfill(e.RecordAccount, current, bs.FileIndex >= bs.Pending.Count - 1);
                    openState = RunRecordCollector.CaptureIngestState(e.RecordAccount, current);
                }, e.RecordAccount);
                bs.PendingIngest = new(e.AccountId, current,
                    new(identity, bs.SourceFingerprint, bs.ReadCursor.CommittedOffset, len, writeTicks, openState.RunId, openState.Json), batch, atEnd);
                bs.FailStreak = 0;

                // 等待本文件的事务成功后，下一批才会开始。
                if (atEnd)
                {
                    bs.FileIndex++; bs.ReadCursor.Reset();
                    if (lanFile != null) bs.LogStreamFile = "";
                }
                return true;
            }
            catch (Exception ex)
            {
                // ★★ t68（用户要求「失败不继续，也不再重试」）：
                //   同一文件连续失败 MaxFailStreak 次 → **放弃它**，前进到下一个。
                //   不是无限重试：日志刷屏 + 白烧 CPU 都不可接受。
                bs.FailStreak++;
                if (bs.FailStreak >= BackfillState.MaxFailStreak)
                {
                    bs.GaveUp.Add(Path.GetFileName(current));
                    LogBus.Warn("采集·历史回填放弃", e.UserName + " " + Path.GetFileName(current)
                        + " 连续失败 " + bs.FailStreak + " 次（" + ex.GetType().Name + "），本会话不再重试");
                    bs.FileIndex++; bs.ReadCursor.Reset(); bs.FailStreak = 0;
                }
                else
                {
                    LogBus.Warn("采集·历史回填失败", e.UserName + " " + Path.GetFileName(current)
                        + "：" + ex.GetType().Name + "（第 " + bs.FailStreak + "/"
                        + BackfillState.MaxFailStreak + " 次）");
                }
                return false;
            }
            finally
            {
                // 累计本次消耗（用于总量封顶）
                bs.SpentMs += sliceSw.ElapsedMilliseconds;
            }
        }

        /// <summary>返回 true 表示该账号的可见数据发生了变化。</summary>
        private static bool Step(Account acc, BgiLogWatcher.Instance? process, bool observeProcess, bool includeBackfill)
        {
            string user = acc.UserName ?? "";

            Entry e;
            lock (Sync)
            {
                if (!Entries.TryGetValue(acc.Id, out var found))
                {
                    found = new Entry { AccountId = acc.Id };
                    Entries[acc.Id] = found;
                }
                e = found;
            }

            lock (e.StepGate) return StepEntry(e, user, process, observeProcess, includeBackfill,
                includeBackfill ? MaxBytesPerTick : LiveSliceBytes);
        }

        private static bool StepEntry(Entry e, string user, BgiLogWatcher.Instance? process, bool observeProcess,
            bool includeBackfill, int liveSliceBytes)
        {
            bool lan = LanAgentHost.IsPaired(e.AccountId);
            if (e.LanSource != lan && !SwitchLogSource(e, lan)) return false;
            return lan ? StepLan(e, user, includeBackfill, liveSliceBytes)
                : StepBound(e, user, BgiPathResolver.IsPinned(user), process, observeProcess, includeBackfill, liveSliceBytes);
        }

        private const string WaitingForDailyLog = "等待今日日志";

        private static bool StepBound(Entry e, string user, bool bound, BgiLogWatcher.Instance? process, bool observeProcess,
            bool includeBackfill, int liveSliceBytes)
        {
            if (!FinishPendingIngest(ref e.PendingIngest))
            {
                Interlocked.Exchange(ref e.Dirty, 1);
                return false;
            }
            string exe = bound ? BgiPathResolver.GetBoundPath(user) : "";
            string bindingError = BgiPathResolver.HasSharedBoundDirectory(user, exe)
                ? "多个账号共用该 BGI 日志目录，无法确认日志归属" : "";
            bool unavailable = !bound || bindingError.Length > 0;
            bool bindingChanged = false;
            lock (Sync)
            {
                if (!string.Equals(e.UserName, user, StringComparison.OrdinalIgnoreCase))
                {
                    if (e.UserName.Length > 0)
                    {
                        e.DisplaySourceChangedAt = DateTime.Now;
                        e.InvalidateAutomationSource();
                    }
                    e.ClearCurrentGroup();
                    e.Version++;
                }
                e.UserName = user;
                if (unavailable)
                {
                    bindingChanged = e.Primed || e.BgiExe.Length > 0 || e.LogFile.Length > 0 || e.Error != bindingError;
                    if (bindingChanged) e.Version++;
                    e.MissingPath = "";
                    e.BgiPid = 0;
                    e.BgiProcessStart = DateTime.MinValue;
                    e.ProcessObserved = false;
                    e.BgiExe = "";
                    e.LogFile = "";
                    e.ReadCursor.Reset();
                    e.FileLength = 0;
                    e.Primed = false;
                    e.Error = bindingError;
                    if (bindingChanged)
                    {
                        e.DisplaySourceChangedAt = DateTime.Now;
                        e.ClearCurrentGroup();
                        e.LastTaskLine = "";
                        e.Tail.Clear();
                        e.TailChars = 0;
                        e.PublishedTail = new(Array.Empty<BgiLogLine>(), e.NextSeq - 1, e.AccountId, e.AutomationSource);
                    }
                }
            }
            if (unavailable)
            {
                // ★★ t63（P0-3）：未绑定必须停掉 watcher —— 否则它继续监听一个
                //   已不该采集的文件，每次写入都触发回调（白烧 CPU），且句柄不释放。
                try { StopWatcher(e); } catch { }
                return bindingChanged;
            }

            // 绑定了：解析路径（不写回配置），再找该会话里正在跑的 BGI 日志。
            string expected = BgiDailyLogProbe.ExpectedPath(exe, DateTime.Today);
            var file = BgiLogWatcher.ProbeDailyPath(expected, out bool confirmedMissing);
            bool rebound = !string.Equals(e.BgiExe, exe, StringComparison.OrdinalIgnoreCase);
            if (rebound && !FinishPendingIngest(ref e.Backfill.PendingIngest)) return false;
            bool processChanged = false;
            lock (Sync)
            {
                if (rebound)
                {
                    e.TeaBagVersion = null;
                    if (e.BgiExe.Length > 0) e.DisplaySourceChangedAt = DateTime.Now;
                    e.BgiPid = 0;
                    e.BgiProcessStart = DateTime.MinValue;
                    e.Backfill = new BackfillState();
                    e.ClearCurrentGroup();
                    e.Version++;
                }
                if (observeProcess)
                {
                    if (!string.Equals(process?.ExePath, exe, StringComparison.OrdinalIgnoreCase)) process = null;
                    processChanged = ObserveProcess(e, process);
                    if (processChanged) e.TeaBagVersion = null;
                }
            }
            if (!rebound && expected.Length > 0 && e.LogFile.Length > 0
                && !string.Equals(e.LogFile, expected, StringComparison.OrdinalIgnoreCase)
                && BgiLogWatcher.ProbeDailyPath(e.LogFile, out _) is FileInfo previous && previous.Length > e.Cursor)
            {
                // Drain the previous day's outstanding bytes through its live parser before splitting the run.
                // Keep the existing per-step byte budget and switch files on a later tick.
                Interlocked.Exchange(ref e.Dirty, 1);
                return Pump(e, previous, byteLimit: liveSliceBytes);
            }
            if (file == null)
            {
                bool changed;
                lock (Sync)
                {
                    string error = expected.Length == 0 ? "绑定的 BGI 路径为空" :
                        confirmedMissing ? WaitingForDailyLog : "今日日志路径暂不可用";
                    changed = rebound || e.Error != error || !string.Equals(e.MissingPath, expected, StringComparison.OrdinalIgnoreCase);
                    e.BgiExe = exe;
                    e.MissingPath = expected;
                    if (e.LogFile.Length > 0)
                    {
                        // A recreated file can be larger than its predecessor. Never skip
                        // its prefix using the cursor of the file we observed disappear.
                        if (confirmedMissing && string.Equals(expected, e.LogFile, StringComparison.OrdinalIgnoreCase))
                        {
                            IngestCursorStore.Reset(e.AccountId, e.LogFile);
                            e.DisplaySourceChangedAt = DateTime.Now;
                            e.ClearCurrentGroup();
                        }
                    }
                    e.LogFile = "";
                    if (changed) e.GroupRevision++;
                    e.ResumedFile = false;
                    e.ReadCursor.Reset();
                    e.FileLength = 0;
                    e.Primed = false;
                    e.LastWrite = DateTime.MinValue;
                    e.Error = error;
                    if (changed) e.Version++;
                }
                StopWatcher(e);
                if (changed && expected.Length > 0)
                    LogBus.Warn("采集·日志", user + " " + e.Error + " " + expected);
                // 今天还没启动也可补历史；目录离线则等当天发现入口恢复。
                if (includeBackfill && confirmedMissing) PumpBackfill(e, exe);
                return changed || processChanged;
            }

            string logFile = file.FullName;

            lock (Sync)
            {
                e.BgiExe = exe;
                e.MissingPath = "";
                e.Error = "";
                if (!string.Equals(e.LogFile, logFile, StringComparison.OrdinalIgnoreCase))
                {
                    e.ResetForNewFile(logFile);
                }
                else if (processChanged && e.BgiPid > 0 && e.ResumedFile)
                {
                    _ = SeedGroupsFromDbAsync(e, logFile, e.GroupRevision);
                }
            }

            // ★ 日志文件确定后建立 watcher：之后 BGI 一写入就立刻解析，
            //   不再等 AccountStateCenter 的轮询周期。
            EnsureWatcher(e);

            // ★★ t55 历史回填：首次接入/清库后，把最近 N 天「还没采过」的日志补一遍。
            //   为什么必须做：FindTodayLog 只看今天那份 —— 昨天/前天的运行记录永远补不回来，
            //   与「留存 7 天」需求冲突。每份日志的日期由文件名唯一确定（用户原则：
            //   同一份日志就是同一天），所以按文件回填是安全且确定的。
            //   只在「该文件的持久化 cursor 不存在（-1）」时补，采过的不重复。
            bool updated = Pump(e, file, byteLimit: liveSliceBytes);
            if (includeBackfill) PumpBackfill(e, exe);
            return updated || processChanged;
        }

        /// <summary>把文件从 cursor 读到 EOF。返回是否有可见变化。</summary>
        private static bool Pump(Entry e, FileInfo fi, long? committedLength = null, int byteLimit = MaxBytesPerTick)
        {
            if (!FinishPendingIngest(ref e.PendingIngest)) return false;
            using var fs = OpenLog(fi.FullName);
            long len = committedLength ?? fs.Length;
            DateTime write = File.GetLastWriteTime(fs.SafeFileHandle);
            string identity = BgiLogFileIdentity.Read(fs);

            bool rotated = e.SourceIdentity.Length > 0 && (e.SourceIdentity != identity || len < e.Cursor ||
                ((len != e.FileLength || write != e.LastWrite) &&
                    PrefixChanged(fs, e.ReadCursor.CommittedOffset, e.SourceFingerprint)));
            if (rotated)
            {
                IngestCursorStore.Reset(e.AccountId, e.LogFile);
                lock (Sync)
                {
                    e.DisplaySourceChangedAt = DateTime.Now;
                    e.ClearCurrentGroup();
                    e.ResetForNewFile(e.LogFile);
                }
                LogBus.Warn("采集·轮转", e.UserName + " 日志被轮转/变小，游标已重置从头补采");
            }
            if (e.SourceIdentity.Length == 0)
            {
                long persisted = rotated || e.RescanFromStart ? 0 : ResumeOffset(e.AccountId, e.LogFile, identity, fs,
                    out e.RestoreIngestState);
                e.RescanFromStart = false;
                e.SourceFingerprint = BgiLogFileIdentity.Fingerprint(fs, persisted);
                lock (Sync)
                {
                    e.SourceIdentity = identity;
                    e.ReadCursor.Reset(persisted);
                    e.ResumedFile = persisted > 0;
                    if (e.ResumedFile && !e.SkippedRescan)
                    {
                        e.SkippedRescan = true;
                        e.SkippedRescanBytes = persisted;
                        Interlocked.Increment(ref _skippedRescanCount);
                        Interlocked.Add(ref _skippedRescanTotalBytes, persisted);
                        LogBus.Ok("采集·跳过重扫", e.UserName + " 持久化游标 " + persisted + " 字节，启动不读历史日志");
                    }
                    if (e.ResumedFile && e.UserName.Length > 0)
                        _ = SeedGroupsFromDbAsync(e, e.LogFile, e.GroupRevision);
                }
                ReportBacklog(e, len);
            }

            long budget = Math.Min(len - e.Cursor, byteLimit);
            if (budget <= 0 && !e.NotifyFileChanged) return rotated;

            // Let the writer catch up before consuming more real-time input. Retry the same offset.
            if (!RunRecordStore.IsHealthy || RunRecordStore.PendingWriteCount > 2000)
            {
                Interlocked.Exchange(ref e.Dirty, 1);
                return rotated;
            }

            long previous = e.ReadCursor.CommittedOffset;
            string chunk = "";
            if (budget > 0)
            {
                if (!e.Primed && e.ResumedFile) PrimeLogStream(fs, e.Cursor, e.LogFile, e.LogStream, e.SourceUtcOffset);
                int want = (int)budget;
                chunk = e.ReadCursor.Read(fs, new byte[want], want);
                e.Primed = true;
            }
            lock (Sync) { e.FileLength = len; e.LastWrite = write; }
            if (e.Cursor < len) Interlocked.Exchange(ref e.Dirty, 1);
            e.SourceFingerprint = BgiLogFileIdentity.Fingerprint(fs, e.ReadCursor.CommittedOffset);
            if (chunk.Length > 0 || e.NotifyFileChanged || previous != e.ReadCursor.CommittedOffset)
            {
                var batch = RunRecordStore.CaptureIngest(() => {
                    RunRecordCollector.RestoreIngestState(e.RecordAccount, e.LogFile, e.RestoreIngestState, e.SourceUtcOffset);
                    if (e.NotifyFileChanged) RunRecordCollector.OnFileChanged(e.RecordAccount, e.LogFile, e.SourceUtcOffset);
                    if (chunk.Length > 0) ProcessChunk(e, chunk, len, write.Ticks);
                }, e.RecordAccount);
                e.NotifyFileChanged = false;
                e.RestoreIngestState = "";
                var (runId, openState) = RunRecordCollector.CaptureIngestState(e.RecordAccount, e.LogFile);
                e.PendingIngest = new(e.AccountId, e.LogFile,
                    new(identity, e.SourceFingerprint, e.ReadCursor.CommittedOffset, len, write.Ticks, runId, openState), batch, false);
                Interlocked.Exchange(ref e.Dirty, 1);
            }
            return rotated || chunk.Length > 0;
        }

        private static FileStream OpenLog(string path) => new(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

        private static RunRecordCollector.IngestSource IngestSource(string path, string identity, BgiLogReadCursor cursor) =>
            RunRecordCollector.IngestSource.Create(path, identity, cursor.LastChunkOffset, cursor.LastLineEnds);

        private static long ResumeOffset(string account, string path, string identity, FileStream input, out string openState)
        {
            openState = "";
            var current = RunRecordStore.ReadIngestCheckpoint(account, path);
            var (saved, fingerprint) = current is { } checkpoint
                ? checkpoint.Identity == identity && checkpoint.Offset <= input.Length ? (checkpoint.Offset, checkpoint.Fingerprint) : (0, "")
                : IngestCursorStore.LoadCursor(account, path, identity, input.Length);
            if (saved <= 0) return 0;
            input.Position = saved - 1;
            if (input.ReadByte() != '\n' || PrefixChanged(input, saved, fingerprint)) return 0;
            openState = current?.OpenState ?? "";
            return saved;
        }

        private static bool PrefixChanged(FileStream stream, long offset, string fingerprint) =>
            fingerprint.Length > 0 && BgiLogFileIdentity.Fingerprint(stream, offset) != fingerprint;

        // Restore only parser context at a resumed cursor. Previously collected records stay untouched.
        private static void PrimeLogStream(FileStream input, long cursor, string source, BgiLogParser.Stream stream,
            TimeSpan? sourceUtcOffset = null)
        {
            stream.Reset();
            if (cursor <= 0) return;
            const int maxContextBytes = 64 * 1024;
            int count = (int)Math.Min(cursor, maxContextBytes);
            long start = cursor - count;
            var buffer = new byte[count];
            input.Seek(Math.Max(0, start - 1), SeekOrigin.Begin);
            bool aligned = start == 0 || input.ReadByte() == '\n';
            input.ReadExactly(buffer);
            int skip = aligned ? 0 : Array.IndexOf(buffer, (byte)'\n') + 1;
            if (!aligned && skip == 0) return;
            if (start == 0 && buffer.AsSpan().StartsWith(Encoding.UTF8.Preamble)) skip = Encoding.UTF8.Preamble.Length;
            _ = new BgiLogBatch(Encoding.UTF8.GetString(buffer, skip, count - skip), source, stream: stream,
                sourceUtcOffset: sourceUtcOffset).Lines;
        }

        /// <summary>解析一段完整的日志文本（行尾已闭合）。</summary>
        private static void ProcessChunk(Entry e, string chunk, long fileLen, long writeTicks)
        {
            if (chunk.Length == 0) return;
            if (!e.TeaBagVersion.HasValue && e.BgiExe.Length > 0)
            {
                try
                {
                    var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(e.BgiExe).ProductVersion;
                    e.TeaBagVersion = BgiLogParser.IsTeaBagVersion(product);
                }
                catch { e.TeaBagVersion = false; }
            }
            var batch = new BgiLogBatch(chunk, e.LogFile, e.LastEventAt, e.TeaBagVersion, e.LogStream, e.SourceUtcOffset);

            try { e.Status.Update(batch); } catch { }
            try { e.Groups.Update(batch); } catch { }
            try { DailyStatsCache.Accumulate(e.Today, batch); } catch { }
            // 两个台账消费同一增量块，落盘各自仍走后台写入队列。
            try { RouteLedger.Feed(e.RecordAccount, batch); } catch { }
            try { RunRecordCollector.Feed(e.RecordAccount, batch, e.LogFile, fileLen, writeTicks,
                IngestSource(e.LogFile, e.SourceIdentity, e.ReadCursor)); } catch { }

            var lines = batch.Lines;
            var processStart = e.BgiProcessStart == DateTime.MaxValue ? DateTime.MinValue : GroupLogStart(e.BgiProcessStart);
            for (int i = 0; i < lines.Length; i++)
            {
                ref var logLine = ref lines[i];
                string line = logLine.Text;
                if (line.Length == 0) continue;

                DateTime at = batch.Now;
                bool hasLogTime = false;
                string level = "";
                var stamp = logLine.Timestamp;
                if (stamp.Success)
                {
                    if (batch.TryWallTime(stamp, out var parsed)) { at = parsed; e.LastEventAt = parsed; hasLogTime = true; }
                    level = stamp.Groups["level"].Value;
                }
                else if (e.LastEventAt != DateTime.MinValue)
                {
                    at = e.LastEventAt;
                    hasLogTime = true;
                }

                var issues = logLine.Issues;
                if ((issues & BgiLogIssues.Error) != 0) e.ErrorCount++;
                if ((issues & BgiLogIssues.Warning) != 0) e.WarnCount++;
                if ((issues & BgiLogIssues.Failure) != 0) e.FailCount++;

                // ── 停止判定：先看"停了没有"，再看"有没有新的" ──────────
                //
                // ★ 用户要求：「日志出现停止，则不需要保留，判断为停止。
                //   出现快捷键停止也是这个逻辑，不再保留运行状态。」
                //   所以 CurrentGroup 不是"永久粘着"，而是"运行中的那个"：
                //   出现停止锚点就清空，直到下一条配置组行重新填上。
                bool currentProcess = !e.ProcessObserved || (e.BgiPid > 0 && at >= processStart);
                bool stopped = currentProcess && (logLine.IsInterruptionSignal || RxStopped.IsMatch(line));
                if (stopped)
                {
                    e.GroupRevision++;
                    if (e.CurrentGroup.Length > 0) e.LastGroup = e.CurrentGroup;
                    e.CurrentGroup = "";
                    e.CurrentGroupAt = DateTime.MinValue;
                    e.CurrentGroupFromDb = false;
                    e.StoppedAt = at;
                    e.OneDragon = "";
                }

                // 粘性当前配置组：出现新的才替换（用户明确要求）。
                // 注意顺���：同一行既有"结束"又有"开始"时（例如
                // 「配置组 "A" 执行结束」后紧跟「配置组 "B" 加载完成」），
                // 各自落在各自的行上，不会互相覆盖。
                var gm = RxAnyGroup.Match(line);
                if (gm.Success)
                {
                    string g = "";
                    string onedragon = "";
                    if (gm.Groups["a"].Success) g = gm.Groups["a"].Value.Trim();
                    else if (gm.Groups["b"].Success) g = gm.Groups["b"].Value.Trim();
                    else if (gm.Groups["c"].Success) g = gm.Groups["c"].Value.Trim();
                    else if (gm.Groups["d"].Success) g = gm.Groups["d"].Value.Trim();
                    else if (gm.Groups["e"].Success) onedragon = gm.Groups["e"].Value.Trim();

                    // ★ 被"取消执行配置组: ..."标记成取消的那种行，配置组名是
                    //   "The operation was canceled."，它不是真正的组名，直接忽略。
                    bool bogus = g.Length == 0
                        || g == "无"
                        || g.StartsWith("The operation was canceled", StringComparison.OrdinalIgnoreCase)
                        || g.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                        || g.Contains("取消", StringComparison.Ordinal);

                    if (onedragon.Length > 0) e.OneDragon = onedragon;
                    if (!bogus)
                    {
                        // 只有当这一行不是"结束/停止"行时，才算"开始运行这个组"。
                        if (currentProcess && !stopped && !string.Equals(e.CurrentGroup, g, StringComparison.Ordinal))
                        {
                            e.GroupRevision++;
                            e.CurrentGroup = g;
                            e.CurrentGroupAt = at;
                            e.CurrentGroupFromDb = false;
                            e.StoppedAt = DateTime.MinValue;
                        }
                        // 拾取按配置组归类。
                        if (!e.PicksByGroup.TryGetValue(g, out var bag))
                        { bag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); e.PicksByGroup[g] = bag; }
                    }
                }

                // 拾取行：归到当前配置组。
                foreach (var pick in logLine.PickEvents)
                {
                    if (!pick.IsPicked) continue;
                    string key = e.CurrentGroup.Length == 0 ? "（未标注配置组）" : e.CurrentGroup;
                    if (!e.PicksByGroup.TryGetValue(key, out var bag))
                    { bag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); e.PicksByGroup[key] = bag; }
                    bag.TryGetValue(pick.Item, out int count);
                    bag[pick.Item] = count + 1;
                }

                // 尾窗：只保留今天 + 最近一段。
                if (BgiLogParser.IsTaskDetail(line)) e.LastTaskLine = line.Length > 400 ? line[..400] + "…" : line;
                // Reset even for a header with no level. An empty tail also marks a source change.
                if (stamp.Success || e.Tail.Count == 0 || !hasLogTime) e.TailDisplayLevel = level;
                PushTail(e, at, level, line, logLine.OriginalText, hasLogTime);
            }

            e.StatusSourceFile = e.LogFile;
            PublishSessionProgress(e);
            lock (Sync)
            {
                e.PublishedTail = new(e.Tail.ToArray(), e.NextSeq - 1, e.AccountId, e.AutomationSource);
                e.Version++;
            }
        }

        private static void PublishSessionProgress(Entry e)
        {
            var status = e.Status;
            // Seeding the current log can replay records from an earlier instance of the executable.
            var (reported, taskStart) = status.TaskTimingForProcess(e.BgiPid > 0 ? e.BgiProcessStart : default);
            Volatile.Write(ref e.SessionProgress, new BgiSessionProgress(e.BgiPid, e.CurrentGroup,
                status.TaskName, status.RouteFile, status.RouteProgress, status.Round, status.RoleName, status.RouteEta,
                status.RoundRemain, status.PickTotal, status.LiveActivity, reported, taskStart, status.TimedTaskName));
        }

        private static void PushTail(Entry e, DateTime at, string level, string text, string raw, bool hasLogTime)
        {
            // 展示仍使用短行。自动化只使用完整原文，超出尾窗预算的单行不提供原文。
            string preview = text.Length > 400 ? text[..400] + "…" : text;
            string? original = raw.Length <= TailBudgetChars - preview.Length - 32 ? raw : null;
            var line = new BgiLogLine(at, level, preview, e.NextSeq++, original, hasLogTime)
                { DisplayLevel = e.TailDisplayLevel };
            e.Tail.Enqueue(line);
            e.TailChars += line.RetainedChars;
            while (e.Tail.Count > TailMaxLines || e.TailChars > TailBudgetChars)
            {
                var dropped = e.Tail.Dequeue();
                e.TailChars -= dropped.RetainedChars;
                if (e.Tail.Count == 0) e.TailChars = 0;
            }
        }

        /// <summary>
        /// 共用的 BGI 进程探测结果（2 秒缓存）。
        /// ★ 界面不要再各自调 BgiLogWatcher.Discover()：那是
        ///   "枚举全部进程 + 扫每个 BGI 目录找最新日志"，很贵。
        ///   一次刷新里被调用多次时会明显叠开销（实测占 4.8%）。
        /// </summary>
        public static Dictionary<int, BgiLogWatcher.Instance> SharedInstances() => DiscoverCached();

        private static Dictionary<int, BgiLogWatcher.Instance> DiscoverCached()
        {
            if (DateTime.UtcNow - _instancesAt < DiscoverTtl) return _instances;
            try { _instances = BgiLogWatcher.Discover(); } catch { _instances = new(); }
            _instancesAt = DateTime.UtcNow;
            return _instances;
        }

        /// <summary>按版本取缓存快照；版本没变就直接复用同一个对象。</summary>
        private static BgiLogSnapshot Cached(Entry e)
        {
            if (e.Cached != null && e.CachedVersion == e.Version) return e.Cached;
            e.Cached = Build(e);
            e.CachedVersion = e.Version;
            return e.Cached;
        }

        private static BgiLogSnapshot Build(Entry e)
        {
            var tail = e.PublishedTail;
            var picks = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in e.PicksByGroup)
                picks[kv.Key] = new Dictionary<string, int>(kv.Value, StringComparer.OrdinalIgnoreCase);

            return new BgiLogSnapshot
            {
                AccountId = e.AccountId,
                UserName = e.UserName,
                Bound = e.LanSource || BgiPathResolver.IsPinned(e.UserName),
                LanSource = e.LanSource,
                BgiExe = e.BgiExe,
                LogFile = e.LogFile,
                Cursor = e.Cursor,
                FileLength = e.FileLength,
                LastWrite = e.LastWrite,
                CurrentGroup = e.CurrentGroup,
                CurrentGroupAt = e.CurrentGroupAt,
                LastGroup = e.LastGroup,
                StoppedAt = e.StoppedAt,
                OneDragon = e.OneDragon,
                Status = e.Status,
                Groups = e.Groups.All(),
                Today = e.Today,
                PicksByGroup = picks,
                ErrorCount = e.ErrorCount,
                WarnCount = e.WarnCount,
                FailCount = e.FailCount,
                Tail = tail.Lines,
                LastTaskLine = e.LastTaskLine,
                LastSeq = tail.LastSeq,
                UpdatedAt = DateTime.Now,
                Error = e.Error
            };
        }

        /// <summary>
        /// 从 SQLite run 表（权威）把「今天」的配置组运行状态灌回内存 Tracker。
        /// ★ 只在跳过重扫（持久化游标已在 EOF）时调用，填补 Reset 之后空白的
        ///   运行状态，供自动化条件（CondScriptGroupState/TrigScriptGroup）读取。
        /// ★ 尽力而为：DB 不可用或查询失败时静默返回，不影响日志采集主链路。
        ///   结果按 start 升序喂入，与日志事件先后顺序一致。
        /// </summary>
        private static DateTime GroupLogStart(DateTime processStart)
            => processStart.AddTicks(-(processStart.Ticks % TimeSpan.TicksPerSecond));

        private static async Task SeedGroupsFromDbAsync(Entry e, string logFile, long revision)
        {
            try
            {
                string user = e.UserName;
                string recordAccount = e.RecordAccount;
                var rows = await RunRecordStore.QueryRunsAsync(recordAccount, 1).ConfigureAwait(false);
                if (rows == null || rows.Count == 0) return;

                // 只看今天（start 或 end 落在今天 0 点之后）。
                long todayStart = new DateTimeOffset(DateTime.SpecifyKind(DateTime.Now.Date, DateTimeKind.Local))
                    .ToUniversalTime().ToUnixTimeMilliseconds();
                var today = rows
                    .Where(r => r.StartAtMs >= todayStart || (r.EndAtMs ?? r.StartAtMs) >= todayStart)
                    .OrderBy(r => r.StartAtMs)
                    .ToList();
                if (today.Count == 0) return;
                var latest = today.LastOrDefault(r => string.Equals(Path.GetFileName(r.SrcFileStart),
                    Path.GetFileName(logFile), StringComparison.OrdinalIgnoreCase));

                var runs = today.Select(ToTrackedGroup).Where(r => r.Name.Length > 0).ToList();

                lock (e.StepGate)
                lock (Sync)
                {
                    // 增量日志里的开始/结束、解绑、换文件和换进程都优先于这次异步查询。
                    if (!Entries.TryGetValue(e.AccountId, out var cur) || !ReferenceEquals(cur, e)
                        || !cur.ResumedFile || cur.GroupRevision != revision
                        || !string.Equals(cur.RecordAccount, recordAccount, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(cur.UserName, user, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(cur.LogFile, logFile, StringComparison.OrdinalIgnoreCase)) return;
                    cur.Groups.Seed(runs);
                    if (cur.CurrentGroup.Length == 0 && cur.BgiPid > 0 && ProcessAlive(cur.BgiPid) == true
                        && cur.BgiProcessStart > DateTime.MinValue && cur.BgiProcessStart < DateTime.MaxValue
                        && latest is { EndAtMs: null, State: "Running", StartAtMs: > 0 }
                        && !string.IsNullOrWhiteSpace(latest.GroupName))
                    {
                        var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(latest.StartAtMs).LocalDateTime;
                        if (startedAt >= GroupLogStart(cur.BgiProcessStart) && startedAt <= DateTime.Now)
                        {
                            cur.CurrentGroup = latest.GroupName;
                            cur.CurrentGroupAt = startedAt;
                            cur.CurrentGroupFromDb = true;
                            cur.StoppedAt = DateTime.MinValue;
                            PublishSessionProgress(cur);
                        }
                    }
                    cur.Version++;
                }
                try { Changed?.Invoke(); } catch { }
            }
            catch { }
        }

        private static ScriptGroupRun ToTrackedGroup(RunRecord run) => new()
        {
            Name = run.GroupName ?? "",
            State = ParseRunState(run.State),
            StartedAt = run.StartAtMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(run.StartAtMs).LocalDateTime : DateTime.MinValue,
            EndedAt = run.EndAtMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(run.EndAtMs.Value).LocalDateTime : DateTime.MinValue,
            ScriptCount = run.ScriptCount,
            Detail = run.Detail ?? "",
            TimeIsExact = true,
        };

        private static ScriptGroupState ParseRunState(string? state) => state switch
        {
            "Running" => ScriptGroupState.Running,
            "Finished" => ScriptGroupState.Finished,
            "Failed" => ScriptGroupState.Failed,
            "Cancelled" => ScriptGroupState.Cancelled,
            "Interrupted" => ScriptGroupState.Interrupted,
            _ => ScriptGroupState.Never,
        };

        /// <summary>立即释放所有常驻（退出/切账号时用）。</summary>
        /// <summary>停止全部 watcher（退出 / 重置时调用）。</summary>
        private static void StopAllWatchers()
        {
            lock (Sync)
            {
                foreach (var e in Entries.Values) StopWatcher(e);
            }
        }

        /// <summary>
        /// 清除指定账号的持久化游标并重置内存状态，下次 Pump 从头重读该账号日志。
        /// </summary>
        internal static void ForceFullRescan(string accountId)
        {
            Entry? entry;
            lock (Sync) Entries.TryGetValue(accountId, out entry);
            if (entry == null) return;
            lock (entry.StepGate)
            {
                IngestCursorStore.Reset(entry.AccountId, entry.LogFile);
                lock (Sync)
                {
                    entry.ResetForNewFile(entry.LogFile);
                    entry.RescanFromStart = true;
                    entry.SkippedRescan = false;
                    entry.SkippedRescanBytes = 0;
                }
                Interlocked.Exchange(ref entry.Dirty, 1);
            }
            LogBus.Info("采集·手动重扫", entry.UserName + " 已重置游标，将全量重扫");
        }

        public static void Clear()
        {
            // ★ 必须先释放 watcher：Entries.Clear() 只是丢引用，
            //   FileSystemWatcher 内部持有系统句柄，不 Dispose 会泄漏。
            StopAllWatchers();
            // Pending writes advance their own checkpoint on commit. Never flush the read position here.
            lock (Sync) Entries.Clear();
        }
    }
}
