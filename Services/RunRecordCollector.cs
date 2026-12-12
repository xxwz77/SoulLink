using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    /// <summary>
    /// 采集器：把 BgiLogCenter 的增量日志文本归因成「配置组运行 / 路线 / 报错」记录，
    /// 经 RunRecordStore 队列落库（本类自身**零文件 IO**）。
    ///
    /// ── 分层（契约 docs/research/DATA-CENTER-RUN-DB-20261125.md）──────────
    ///   run    ：配置组「加载完成…开始执行」→ start 事件，INSERT open 行；
    ///            执行结束/未成功完成/取消 → end 事件，UPDATE 收尾。
    ///   route  ：两层 —— script（→ 开始执行JS脚本: "名"，带「耗时」结束）
    ///            与 route（联机锄地「进入路线循环 route="xxx.json"」，无耗时结束）。
    ///            一条龙路线不是配置组，别混。
    ///   err    ：[ERR] 头行 + 其后无时间戳续行（ClearScript 多行栈）→ 完整详情。
    ///
    /// ── 幂等 ─────────────────────────────────────────────────────────
    ///   run_id/route_id 为确定性自然键，RunRecordStore 写线程 INSERT OR IGNORE；
    ///   重启重扫（BgiLogCenter cursor=0 全量重喂）不产生重复行。
    ///
    /// ── 线程模型 ─────────────────────────────────────────────────────
    ///   Feed 由 ProcessChunk 在调用线程调用，只做正则 + 内存状态机 + 入队；
    ///   启动重建（EnsureBootedAsync）读取 DB open 行灌内存窗口，异步执行。
    /// </summary>
    public static class RunRecordCollector
    {
        // ── 常量 ──────────────────────────────────────────────────────
        private const char KeySep = '\u001f';
        /// <summary>跨天连续性阈值（契约 §4.3）：≤300s 视为同一运行续跑。</summary>
        private const long ContinuityGapMs = 300_000;

        // ── t6 常量 ──────────────────────────────────────────────────────
        /// <summary>
        /// 换文件后次日段惰性开窗兜底：BGI 正常 0 点换文件首行几秒内就到；
        /// 90s 覆盖时钟偏差/大文件首扫延迟。超过视为「BGI 已停」→ 不建次日段
        /// （旧段已 close，不产空窗；若事件迟到走陈旧 open 行兜底找回）。
        /// </summary>
        internal const long DaySegmentFirstEventTimeoutMs = 90_000;
        /// <summary>BGI 状态时段：静默 ≥60s 判 idle（契约 P，常量+注释）。</summary>
        internal const long IdleSilenceMs = 60_000;
        /// <summary>同账号两次判活最小间隔（契约 Q：用 LastAliveCheck 节流）。</summary>
        internal const long AliveCheckMinIntervalMs = 30_000;

        /// <summary>换文件待定状态（per account）：day-2 段尚未获得首事件。</summary>
        private sealed class PendingDaySplit
        {
            public string Group = "";         // 继承的组名（O2 核心：绝不能丢）
            public long OldSegEndMs;           // 第一段收尾时刻（=当日最后事件时刻）
            public string NewFile = "";
            public long DeadlineMs;            // 90s 兜底
        }

        /// <summary>
        /// ★ t56：当前是否处于「历史回填」模式。
        ///
        /// 回填是历史数据，墙钟判据（如 PendingSplit 的 90s 兜底）会误杀 ——
        /// 因为几十秒内要跑完几天的日志。回填期间这些判据要放宽。
        /// 用 AsyncLocal 保证不跨线程污染（回填在采集线程，实时也在采集线程，但分时）。
        /// </summary>
        private static readonly AsyncLocal<bool> BackfillMode = new();

        // Historic files and the current file may alternate on successive ticks for the same account.
        // Keep their open runs, date cursors and pending events separate without changing the stored account.
        private static readonly CollectorState LiveState = new();
        private static readonly CollectorState HistoryState = new();
        private static CollectorState CurrentState => BackfillMode.Value ? HistoryState : LiveState;

        private sealed class CollectorState
        {
            internal readonly Dictionary<string, PendingDaySplit> PendingSplits = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, OpenRun> OpenRuns = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, long> FirstLineTs = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, int[]> OrphanPicks = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, DayClock> Clocks = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, ErrAccum> ErrBlocks = new(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> RestoredIngestAccounts = new(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, (string RunId, string? RouteId, string File, long Ts, string Cause, bool Direct)>
                RecentCombatStrategyErrors = new(StringComparer.OrdinalIgnoreCase);

            internal void Clear()
            {
                PendingSplits.Clear();
                OpenRuns.Clear();
                FirstLineTs.Clear();
                OrphanPicks.Clear();
                Clocks.Clear();
                ErrBlocks.Clear();
                RestoredIngestAccounts.Clear();
                RecentCombatStrategyErrors.Clear();
            }
        }

        /// <summary>进入/退出回填模式（成对使用；只能用 using 或 try/finally 保证恢复）。</summary>
        public static IDisposable EnterBackfillMode()
        {
            bool prev = BackfillMode.Value;
            BackfillMode.Value = true;
            return new BackfillScope(prev);
        }

        private sealed class BackfillScope : IDisposable
        {
            private readonly bool _prev;
            public BackfillScope(bool prev) { _prev = prev; }
            public void Dispose() { BackfillMode.Value = _prev; }
        }

        private static Dictionary<string, PendingDaySplit> PendingSplits => CurrentState.PendingSplits;

        /// <summary>BGI 状态时段三态跟踪（per account；只在切换时开/闭段）。</summary>
        private sealed class SpanState
        {
            public string Current = "";       // "" 未开始 / running / idle / not_running
            public long LastEventMs;          // 最近日志事件（日志时钟）
            public long LastFeedWallMs;       // 最近一次 Feed 的墙钟（判静默用——回放日志时钟与墙钟差异大）
            public long LastAliveCheckMs;     // 判活节流（Q：≥30s）
            public bool Alive;               // 最近一次 BgiPid 判活结果
        }
        private static readonly Dictionary<string, SpanState> SpanStates
            = new(StringComparer.OrdinalIgnoreCase);

        // ── 正则锚点（契约 §1；全部来自实测日志样本）──────────────────

        // 脚本边界：结束带「耗时: …」
        private static readonly Regex RxScriptStart = new(
            @"→\s*开始执行(?:JS脚本|独立任务)\s*[:：]\s*""(?<name>[^""]+)""", RegexOptions.Compiled);
        private static readonly Regex RxScriptEndDur = new(
            @"→\s*脚本执行结束\s*[:：]\s*""(?<name>[^""]+)""\s*[,，]?\s*耗时\s*[:：]\s*(?<dur>[^，,]+)",
            RegexOptions.Compiled);

        // 联机锄地路线循环（契约 §1.3）：
        //   当前组 路径组1 共 5 条路线…（组头，不计为路线，只刷新上下文）
        //   [DEBUG] 开始遍历路线，共 5 条，startIndex=0
        //   [DEBUG] 进入路线循环，count=1，route="07【额外】….json"
        private static readonly Regex RxPathGroupHeader = new(
            @"当前组\s+(?<path>\S+)\s+共\s+(?<n>\d+)\s*条路线", RegexOptions.Compiled);
        private static readonly Regex RxTraverseStart = new(
            @"开始遍历路线[，,]?\s*共\s*(?<n>\d+)\s*条", RegexOptions.Compiled);

        // ── t6 A) 路线锚点族补齐 ────────────────────────────────────────────
        //   地图追踪任务（script 层）：→ 开始执行地图追踪任务: "X.json"（实测 A4 20261124 L2449/2965/3844/4291）

        //   激活CD 线路层（罐子激活，A4 20261124 L220/232/349/556…共 8 条）
        //     开始：线路 X.json 开始状态已保存 / 无历史记录，将首次执行
        //     成功：线路 X.json 成功，结束时间：…；记录已保存
        //     失败：脚本停止：线路 X.json 终点校验失败，距离：N（ERR 块归并）
        private static readonly Regex RxCdLineStart = new(
            @"线路\s*(?<name>[^\s，,；;]+?\.json)\s*(?:开始状态已保存|无历史记录，将首次执行)",
            RegexOptions.Compiled);

        //   锄地补充锚点（数量型 → run.planned_routes；名字型 → 路线边界交叉校验）
        private static readonly Regex RxRoutePlanCount = new(
            @"(?:共加载\s*(?<n1>\d+)\s*条路线|上报路线列表[:：]\s*(?<n3>\d+)\s*条)",
            RegexOptions.Compiled);
        private static readonly Regex RxRouteIdxStart = new(
            @"开始第\s*(?<idx>\d+)/(?<total>\d+)\s*条线路[:：]\s*""(?<name>[^""]+)""", RegexOptions.Compiled);

        // ── 轮次锚点（2026-11-26）────────────────────────────────────────
        //   实测 BGI 两种写法，同一轮会各出现一次，取任一即可：
        //     ① [第 1/4 轮 海带屁骨汤] "当前进度：开始第 1/78 条线路: ..."
        //     ② [多世界] 第 1/4 轮，房主: "海带屁骨汤"，我是"成员"
        private static readonly Regex RxRoundBracket = new(
            @"\[第\s*(?<idx>\d+)/(?<total>\d+)\s*轮\s*(?<host>[^\]]*)\]", RegexOptions.Compiled);
        private static readonly Regex RxRoundMultiWorld = new(
            @"\[多世界\]\s*第\s*(?<idx>\d+)/(?<total>\d+)\s*轮[，,]\s*房主\s*[:：]\s*""(?<host>[^""]*)""", RegexOptions.Compiled);

        // ── 狗粮收益锚点（2026-11-26）────────────────────────────────────
        //   ★ 用户要求「别人配置组名字可能跟我不一样，按日志格式来」→ 纯按格式匹配，
        //     **绝不写死组名**；归属交给「当前打开的 run」（AccumPick 同一套机制）。
        //
        //   实测 BGI + AAA 脚本的固定输出：
        //     `分解可获得经验: 61740`
        //     `思收益：经验 未识别，摩拉 19400`   （前缀是脚本作者名，会变）
        //
        //   ★ 为什么取「最后一次」而不是累加：狗粮类组开跑时会先清空背包分解一次
        //     （实测 04:00 分解出 35 万经验 —— 那是背包容量不是本轮收益），
        //     真正的本轮收益在结束前最后那次分解（实测 04:37 的 61740）。
        //     7 天实测数据全部符合此规律。
        //   ★ 实测同一天日志里有**两套格式**，不同脚本各用一种，必须都认：
        //     · 狗粮批发类（AAA-Artifacts-Bulk）：
        //         狗粮路线获取狗粮经验: 61740 / 狗粮路线获取摩拉: 21786
        //         （同时也输出 分解可获得经验: 61740，数值相同、冗余）
        //     · 联机狗粮类：
        //         分解可获得经验: 86940 / 思收益：经验 未识别，摩拉 19400
        //   只认其中一种会导致另一组的摩拉恒为 0（2026-11-26 用户实测踩到）。
        private static readonly Regex RxDogfoodExp = new(
            @"(?:分解可获得经验|狗粮路线获取狗粮经验)\s*[:：]\s*(?<v>\d+)", RegexOptions.Compiled);
        private static readonly Regex RxDogfoodMora = new(
            @"(?:狗粮路线获取摩拉|收益[：:]\s*经验\s*\S+\s*[，,]\s*摩拉)\s*[:：]?\s*(?<v>\d+)", RegexOptions.Compiled);

        // 错误头：[HH:mm:ss.fff] [ERR] ... <logger/category>
        private static readonly Regex RxErrHeader = new(
            @"^\[\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?\]\s*\[ERR\]", RegexOptions.Compiled);

        // ── 时间戳推断（契约 §1.6：日期 = 文件名 YYYYMMDD + 单调递增跨日）────
        // LogText 天轴：file day 00:00 起，行时刻 time-of-day；若比上一行回退
        // （如 23:59 → 00:00）则 +1 天 —— 这样 23:59:59 后的 00:00:01 落在次日。
        // ── 内存窗口模型（契约 §3.1）────────────────────────────────────

        /// <summary>当前打开的配置组运行窗口（每账号至多 1 个）。</summary>
        private sealed class OpenRun
        {
            public OpenRun() { }
            public string Account = "";
            public string Group = "";
            public long StartAtMs;
            public string RunId = "";
            public int ScriptCount;
            public string SrcFileStart = "";
            public string LiveSourcePath = "";
            public long LastEventMs;
            public long Exp, Mora;
            public int Picks;
            public OpenRoute? Route;      // 当前路线/脚本窗口
            public bool DirtyRoute;       // 拾取后需重投 route 行
            public bool DirtyRun;         // 收益后需重投 run 行
            public bool FromDb;           // 启动重建/跨天补全来源（is_backfilled 语义）
            public bool ExplicitCoopRun;
            // ── t6 ─────────────────────────────────────────────────────────
            public int Picked;           // run 级三类计数（守恒自检 H/L 用）
            public int Skipped;
            public int NoTarget;
            public int PlannedRoutes;    // C) 计划对账（数量型锚点）
            public int PickUnattributed; // H) 守恒差异（不该非 0；Feed 末尾自检）
            /// <summary>t6 惰性开窗：换文件后待定 start（首个事件到达才 AddRun）。</summary>
            public bool LazyStart;
            /// <summary>t6 换文件兜底：90s 无首事件则不建次日段。</summary>
            public long LazyDeadlineMs;
            /// <summary>t6：本段由跨天换文件拆出（收尾时 is_cross_day/day_split 置 1）。</summary>
            public bool DaySplitSeg;
            // ── 轮次（2026-11-26）──────────────────────────────────────────
            //   锄地类日志写出 `[第 N/M 轮 房主名]` 与 `[多世界] 第 N/M 轮，房主: "X"`。
            //   一次配置组启动内可能循环多轮；用户明确「仍算 1 次运行」，只额外记轮次。
            /// <summary>第几轮（N），0 = 无轮次概念。</summary>
            public int RoundIndex;
            /// <summary>共几轮（M），0 = 无轮次概念。</summary>
            public int RoundTotal;
            /// <summary>本轮房主名。</summary>
            public string RoundHost = "";
            /// <summary>本 run 内已见过的最大轮序号（收尾时作为 round_count）。</summary>
            public int RoundSeen;
            public long RoundStartedAtMs;
            // ── 狗粮收益（2026-11-26）────────────────────────────────────
            //   取「最后一次」而非累加：开跑前清空背包那次分解不是本轮收益。
            /// <summary>狗粮经验（分解可获得经验，后写覆盖前写 = 取最后一次）。</summary>
            public long DogfoodExp;
            /// <summary>狗粮摩拉（收益行，后写覆盖前写）。</summary>
            public long DogfoodMora;
        }

        /// <summary>当前打开的路线/脚本窗口（嵌套：route 挂在 script 下）。</summary>
        private sealed class OpenRoute
        {
            public OpenRoute() { }
            public string RouteId = "";
            public string RunId = "";
            public string Kind = "";      // "script" | "route"
            public string Name = "";
            public string? ParentRouteId;
            public long StartAtMs;
            public string SrcFile = "";
            public int PickCount;
            public Dictionary<string, int> PickDetail = new(StringComparer.Ordinal);
            public bool HasFailure;
            public bool TeleportRetried;
            public bool TeleportRetryPending;
            public bool TrackingObserved;
            public long RoundStartedAtMs;
            public string AbandonReason = "";
            // ── t6 硬要求二：三类拾取计数（picked=PickCount 语义不变）────────
            public int Picked;
            public int Skipped;
            public int NoTarget;
            /// <summary>t6 B)：锄地「第 x/y 条线路」序号（跳过推断用）。</summary>
            public int Idx;
            public int Total;
        }

        private static readonly Lock StateLock = new();
        private static Dictionary<string, OpenRun> OpenRuns => CurrentState.OpenRuns;

        internal static (string Name, DateTime StartedAt, string SourceFile, string RunId)? OpenGroupForDisplay(string user)
        {
            lock (StateLock)
            {
                if (!LiveState.OpenRuns.TryGetValue(user, out var run) || run.StartAtMs <= 0 || run.StartAtMs > NowMs())
                    return null;

                return (run.Group, DateTimeOffset.FromUnixTimeMilliseconds(run.StartAtMs).LocalDateTime,
                    run.LiveSourcePath.Length > 0 ? run.LiveSourcePath : run.SrcFileStart, run.RunId);
            }
        }

        /// <summary>t6：每账号最近一个 chunk 的首行时间戳（惰性开窗 start=次日日志首行时刻用）。</summary>
        private static Dictionary<string, long> FirstLineTs => CurrentState.FirstLineTs;

        /// <summary>
        /// t6 H)：无 run 窗口时的三类「孤儿」计数（不静默吞掉——用于守恒对账：
        /// pick_event 总数 + 孤儿数 == 日志三类行数）。按 (account, kind) 累计，只增不减。
        /// </summary>
        private static Dictionary<string, int[]> OrphanPicks => CurrentState.OrphanPicks;

        /// <summary>测试/自检：读某账号的三类孤儿计数 [picked,skipped,no_target]。</summary>
        internal static (int picked, int skipped, int noTarget) GetOrphanPicksForTest(string user)
        {
            lock (StateLock)
            {
                return OrphanPicks.TryGetValue(user, out var c)
                    ? (c[0], c[1], c[2]) : (0, 0, 0);
            }
        }

        /// <summary>测试：把某账号的「最近 Feed 墙钟」回拨 ms（模拟静默 ≥60s，免真等）。</summary>
        internal static void BackdateLastFeedForTest(string user, long ms)
        {
            lock (StateLock)
            {
                if (SpanStates.TryGetValue(user, out var st)) st.LastFeedWallMs -= ms;
            }
        }

        /// <summary>每账号的天轴：fileDay(00:00 epoch ms) + 上一个带时间戳行的绝对时刻。</summary>
        private sealed class DayClock
        {
            public long FileDayMs;       // 文件名日期 00:00 本地时间
            public long LastMs;          // 最近一个解析出的绝对时刻（单调基线）
            public long LastRawMs;       // 最近一行的“当日时刻”用于跨日判定
            public string VersionSourceFile = "";
            public bool? TeaBagVersion;
            public TimeSpan? SourceUtcOffset;
        }
        private static Dictionary<string, DayClock> Clocks => CurrentState.Clocks;

        private sealed record DurableIngestState(OpenRun? Run, long LastLogMs);
        private static readonly JsonSerializerOptions IngestJson = new() { IncludeFields = true };

        internal static (string RunId, string Json) CaptureIngestState(string user, string path)
        {
            lock (StateLock)
            {
                OpenRuns.TryGetValue(user, out var run);
                if (run != null && (!string.Equals(run.SrcFileStart, BaseName(path), StringComparison.OrdinalIgnoreCase) ||
                    (run.LiveSourcePath.Length > 0 && !string.Equals(run.LiveSourcePath, path, StringComparison.OrdinalIgnoreCase))))
                    run = null;
                return (run?.RunId ?? "", JsonSerializer.Serialize(new DurableIngestState(run,
                    Clocks.TryGetValue(user, out var clock) ? clock.LastMs : 0), IngestJson));
            }
        }

        internal static void RestoreIngestState(string user, string path, string json, TimeSpan? sourceUtcOffset = null)
        {
            if (json.Length == 0) return;
            DurableIngestState? state;
            try { state = JsonSerializer.Deserialize<DurableIngestState>(json, IngestJson); }
            catch (JsonException) { return; }
            if (state == null) return;
            lock (StateLock)
            {
                var run = state.Run;
                if (run != null && string.Equals(run.Account, user, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(run.SrcFileStart, BaseName(path), StringComparison.OrdinalIgnoreCase))
                {
                    run.LiveSourcePath = path;
                    OpenRuns[user] = run;
                }
                else OpenRuns.Remove(user);
                var clock = GetClock(user);
                clock.LastMs = state.LastLogMs;
                clock.SourceUtcOffset = sourceUtcOffset;
                if (TryFileDay(path, out long day, sourceUtcOffset)) clock.FileDayMs = day;
                CurrentState.RestoredIngestAccounts.Add(user);
            }
        }

        /// <summary>跨 chunk 的 [ERR] 块累积器（key=account）。</summary>
        private sealed class ErrAccum
        {
            public long TsMs;
            public (string RunId, string File, long Time)? LastCoopProhibition;
            public bool CoopProhibitionEmitted;
            public string Source = "";
            public string HeaderLevel = "ERR";
            public StringBuilder Detail = new();
            public bool InBlock;
            public bool TeaBagError;
            public int TrailingBlank;
            public string CurrentFile = "";
            /// <summary>异常正文模式（ClearScript 栈接在 DBG/INF 头后）。</summary>
            public bool PendingException;
            /// <summary>最近一次 ERR 头的时刻/来源（异常栈归并目标）。</summary>
            public long LastErrTsMs;
            public string LastErrSource = "";
            /// <summary>最近一次已结算 ERR 事件的 detail 构建器（异常栈追加目标）。</summary>
            public StringBuilder? LastErrDetail;
            /// <summary>块起始行在 chunk 内的位置（事件排序用）。</summary>
            public int StartPos;
        }
        private static Dictionary<string, ErrAccum> ErrBlocks => CurrentState.ErrBlocks;
        // ── 时间戳工具 ──────────────────────────────────────────────────

        private static readonly DateTime UnixEpoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        /// <summary>
        /// ★ t44 修复（时间偏 8h）：本地墙钟 → **真实 UTC epoch ms**。
        /// 原实现 (local - UnixEpoch) 把本地时刻当 UTC 存——存储值是「墙钟假 UTC」，
        /// 任何按真 UTC 解释的消费方（网页 JS new Date(ms)、DateTimeOffset.FromUnixTimeMilliseconds）
        /// 都会 +8h（东八区）。改为补上本地时区偏移，存真 UTC；显示端 new Date() 直接正确。
        /// </summary>
        private static long ToMs(DateTime local)
        {
            var offset = TimeZoneInfo.Local.GetUtcOffset(local);
            return (long)(local - UnixEpoch).TotalMilliseconds - (long)offset.TotalMilliseconds;
        }

        /// <summary>t44：与 ToMs 配套——真 UTC ms → 本地日期（跨天判定用本地日）。</summary>
        private static string DayOf(long ms)
            => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>从日志文件名解析日期锚（better-genshin-impactYYYYMMDD.log）。</summary>
        internal static bool TryFileDay(string srcFile, out long fileDayMs, TimeSpan? sourceUtcOffset = null)
        {
            fileDayMs = 0;
            if (!BgiLogParser.TryFileDate(srcFile, out var day)) return false;
            fileDayMs = FileDayMs(day, sourceUtcOffset);
            return true;
        }

        private static long FileDayMs(DateTime day, TimeSpan? sourceUtcOffset)
            => sourceUtcOffset is TimeSpan offset ? new DateTimeOffset(day, offset).ToUnixTimeMilliseconds() : ToMs(day);

        private static bool IsInFileDay(long eventMs, long fileDayMs, TimeSpan? sourceUtcOffset)
        {
            if (sourceUtcOffset.HasValue) return eventMs >= fileDayMs && eventMs < fileDayMs + 86_400_000;
            var localDay = DateTimeOffset.FromUnixTimeMilliseconds(eventMs).LocalDateTime.Date;
            return ToMs(localDay) == fileDayMs;
        }

        /// <summary>
        /// 把行内 [HH:mm:ss.fff] 解析成绝对时刻：基于天轴单调推断跨日。
        /// 返回 false = 行无时间戳（续行，沿用上一时刻）。
        /// </summary>
        /// <summary>
        /// 【t54 根本重写 · 用户明确原则】「同一份日志就是同一天，不同日志才存在跨天」。
        ///
        /// 实测验证（A1 20261125.log）：
        ///   · 文件名 better-genshin-impact20261125.log → 日期唯一权威 = 2026-11-25；
        ///   · 文件内时间戳从 [00:00:00.535] 到 [23:58:34.392]，整天都在这一份文件里；
        ///   · 所以 FileDayMs + 当日时刻 就是绝对时刻，不存在跨天推断的必要。
        ///
        /// 历史教训（为什么以前会错）：
        ///   · t44/t54 之前用「时间回退约24h → +1 天」推断跨日 —— 但那是错的前提：
        ///     同一份日志内时间戳本来就单调，回退 24h 在同一文件内不可能发生；
        ///   · 一旦发生，只可能是「增量喂入时基线来自另一段/另一个文件」或「乱序行」，
        ///     此时 +1 天会让 start 或 end 跑到次日 → 负时长(57 route) 或 24小时假时长(31 route)。
        ///
        /// 新逻辑（简单到不会错）：
        ///   · 绝对时刻 = FileDayMs + 当日时刻，永不 +1 天；
        ///   · LastRawMs 只用于时钟倒退的可观测（不参与计算），保留给跨文件/重扫诊断；
        ///   · 真跨天由 OnFileChanged（换文件）处理 —— 那是唯一合法的跨天边界，已有实现。
        /// </summary>
        private static bool ResolveTs(DayClock clock, ReadOnlySpan<char> timeText, out long ms)
        {
            ms = 0;
            if (!TimeSpan.TryParse(timeText, CultureInfo.InvariantCulture, out var ts)) return false;
            // 同一份日志 = 同一天：文件名日期 + 行内时刻 = 绝对时刻，绝不 +1 天。
            // 跨天只可能发生在「换文件」时（由 OnFileChanged 处理）。
            long raw = clock.FileDayMs + (long)ts.TotalMilliseconds;
            clock.LastRawMs = raw;
            clock.LastMs = raw;
            ms = raw;
            return true;
        }

        private static bool TryResolveLanTimestamp(BgiLogBatch batch, Match stamp, DayClock clock, out long ms)
        {
            ms = 0;
            if (!batch.TryWallTime(stamp, out var at)) return false;
            ms = new DateTimeOffset(at).ToUnixTimeMilliseconds();
            clock.LastMs = ms;
            return true;
        }

        // ── t8 原始事实归档（同 chunk、同一次逐行遍历，不读文件）────────────
        private const int RawLineCharLimit = 16 * 1024;
        private static readonly Dictionary<string,long> RawByteOffsets = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string,long> RawChunkSequences = new(StringComparer.OrdinalIgnoreCase);
        private static string RawHashOf(string text)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

        internal sealed record IngestSource(string Key, long PickScope, long FirstByte, ReadOnlyMemory<int> LineEnds)
        {
            internal static IngestSource Create(string path, string identity, long firstByte, ReadOnlyMemory<int> lineEnds)
            {
                byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                    System.IO.Path.GetFullPath(path).ToUpperInvariant() + "\u001f" + identity));
                // Legacy feed used only nonnegative chunk numbers. Reserve negative values for file identity.
                long pickScope = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(hash) | long.MinValue;
                return new(Convert.ToHexString(hash.AsSpan(0, 16)), pickScope, firstByte, lineEnds);
            }
        }

        private static void ArchiveRawLine(string user, string raw, string line, int lineStart, long lineMs,
            string level, string srcFile, List<RawEvent> output, long chunkOffset, string anchor, Match stamp,
            string rawFileKey, string sourceDay, long fileSize, long fileWriteTicks,
            IngestSource? source, long sourceOffset, int sourceLength)
        {
            // The raw line includes CR when present. The batch only gives the collector LF-terminated lines.
            int byteLength = source != null ? sourceLength : Encoding.UTF8.GetByteCount(raw) + 1;
            long byteOffset = sourceOffset;
            if (source == null)
            {
                lock (StateLock)
                {
                    byteOffset = RawByteOffsets.TryGetValue(rawFileKey, out long prior) ? prior : 0;
                    RawByteOffsets[rawFileKey] = byteOffset + byteLength;
                }
            }
            // Even discarded lines consume bytes, but they do not need a content hash or logger.
            if (anchor.Length == 0 && level is not ("ERR" or "WRN" or "FTL")) return;

            string hash = RawHashOf(line);
            long collected = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string rawId = source == null
                ? string.Join('\u001f', user, BaseName(srcFile), "chunk", chunkOffset, lineStart)
                : string.Join('\u001f', user, BaseName(srcFile), source.Key, byteOffset, hash);
            string logger = "";
            if (stamp.Success)
            {
                int close = line.IndexOf(']', stamp.Index + stamp.Length);
                if (close > stamp.Index + stamp.Length)
                    logger = line[(stamp.Index + stamp.Length)..close].Trim();
            }
            output.Add(new RawEvent
            {
                RawId = rawId, Account = user, SrcFile = BaseName(srcFile),
                ChunkOffset = source == null ? chunkOffset : byteOffset, LineOffset = lineStart,
                LineNo = source == null ? lineStart : byteOffset,
                TsMs = lineMs > 0 ? lineMs : null, Level = level, Logger = logger,
                // ★ t44 修复：原硬编码 RawText="" 导致 raw_text 全空（raw_chars 却有值，
                //   11.7 万条 A1 事件全不可诊断）。存原文并按 RawLineCharLimit 截断。
                RawText = line.Length > RawLineCharLimit ? line[..RawLineCharLimit] : line,
                RawChars = line.Length, RawTruncated = line.Length > RawLineCharLimit,
                ByteOffset = byteOffset, ByteLength = byteLength,
                FileSizeAtCollection = fileSize, FileWriteAtCollectionTicks = fileWriteTicks,
                Anchor = anchor, CollectedAtMs = collected, ContentHash = hash, Occurrence = 0,
                SourceDay = sourceDay
            });
        }

        // ── 对外 API ────────────────────────────────────────────────────

        /// <summary>
        /// 启动重建：把 DB 里的 open 行灌回内存窗口（跨重启续跑的锚点）。
        /// 幂等，线程安全；只应被集成层调用一次（不新增定时器）。
        /// </summary>
        public static async Task EnsureBootedAsync(CancellationToken ct = default)
        {
            List<RunRecord> rows;
            try
            {
                var open = await RunRecordStore.LoadLegacyOpenRunsAsync(ct).ConfigureAwait(false);
                rows = open?.ToList() ?? new List<RunRecord>();
            }
            catch { return; }   // DB 暂不可用：等下次调用再试

            // ★★ t58 修复（残留 Running 的根因）：**陈旧的 open 行必须在启动时清掉**。
            //
            //   原行为：把 DB 里所有 open 行灌回内存，不管它有多老。
            //   后果：几天前的 open 行永远等不到关闭事件（日志已轮转、BGI 已重启），
            //   于是永久停在 Running —— 实测残留 7 条（11-22 ~ 11-25 的联机锄地/混合精英）。
            //
            //   新行为：按「文件日期」判断 —— 如果 open 行属于**今天之外的日志**，
            //   它不可能还有后续事件（日志已经关闭轮转），直接 close 掉：
            //     · end = 该 run 的最后已知时刻（StartAtMs，没有更多信息）；
            //     · state = Interrupted；
            //     · detail 明确写「进程重启时日志已轮转，该组无后续事件」。
            //   今天的 open 行仍然保留（那可能是真在跑的，等事件来续）。
            long todayStart = ToMs(DateTime.Now.Date);
            int staleClosed = 0;
            lock (StateLock)
            {
                foreach (var row in rows)
                {
                    if (string.IsNullOrWhiteSpace(row.Account) || string.IsNullOrWhiteSpace(row.GroupName))
                        continue;
                    // 属于更早日期 → 陈旧，直接收尾（不进 OpenRuns）
                    if (row.StartAtMs > 0 && row.StartAtMs < todayStart)
                    {
                        try
                        {
                            RunRecordStore.CloseRun(new RunClose
                            {
                                RunId = row.RunId,
                                EndAtMs = row.StartAtMs,
                                State = "Interrupted",
                                Detail = "进程重启时该组所属日志已轮转，无后续事件（自动收尾）",
                                Exp = row.Exp,
                                Mora = row.Mora,
                                Picks = row.Picks,
                                PickUnattributed = 0,
                            });
                            staleClosed++;
                        }
                        catch { }
                        continue;
                    }

                    if (CurrentState.RestoredIngestAccounts.Contains(row.Account) ||
                        (OpenRuns.TryGetValue(row.Account, out var existing) && existing.StartAtMs >= row.StartAtMs))
                        continue;

                    var run = new OpenRun
                    {
                        Account = row.Account,
                        Group = row.GroupName,
                        StartAtMs = row.StartAtMs,
                        RunId = row.RunId,
                        ScriptCount = row.ScriptCount,
                        SrcFileStart = row.SrcFileStart,
                        LastEventMs = row.StartAtMs,
                        Exp = row.Exp,
                        Mora = row.Mora,
                        Picks = row.Picks,
                        FromDb = true,
                    };
                    OpenRuns[row.Account] = run;
                }
            }
            if (staleClosed > 0)
            {
                try
                {
                    LogBus.Ok("运行记录·陈旧收尾", staleClosed + " 条历史 Running 已自动关闭（日志已轮转）");
                }
                catch { }
            }
        }

        /// <summary>
        /// 文件滚动 / 新文件开始：跨天补全入口（契约 §4.4）。
        /// Feed 前调用一次（集成层在 BgiLogCenter 检测到 ResetForNewFile 时）。
        /// 内存有 open 窗口且 gap ≤ 300s → 续跑（不改名不改时刻）；
        /// gap &gt; 300s → close(Interrupted)，窗口移除。
        /// </summary>
        public static void OnFileChanged(string userName, string srcFile, TimeSpan? sourceUtcOffset = null)
        {
            if (string.IsNullOrWhiteSpace(userName)) return;

            long fileDayMs = TryFileDay(srcFile, out long day, sourceUtcOffset) ? day : 0;

            lock (StateLock)
            {
                var clock = GetClock(userName);
                clock.SourceUtcOffset = sourceUtcOffset;
                if (fileDayMs > 0)
                {
                    // 天轴跳到新文件日期；LastRawMs 用 -∞ 重置，避免跨日误判
                    clock.FileDayMs = fileDayMs;
                    clock.LastRawMs = long.MinValue;
                }

                // ★ t6 硬要求三主路径：换文件 = 拆两段（不是续跑也不是 ghost）。
                //   第一段：end=当日最后事件时刻（兜底 23:59:59.999）→ close Interrupted
                //           + detail 标「跨天换文件分段(非异常)」；day_split=1。
                //   第二段：惰性开窗——先记 PendingSplit（继承组名），首个事件到达时
                //           才 AddRun（start=首行 ts，确定性可重扫复现）；90s 无事件不建。
                if (OpenRuns.TryGetValue(userName, out var run) && run != null
                    && fileDayMs > 0 && clock.LastMs > 0
                    && (sourceUtcOffset.HasValue ? !IsInFileDay(clock.LastMs, fileDayMs, sourceUtcOffset)
                        : DayOf(clock.LastMs) != DayOf(fileDayMs)))   // 日期确实换了
                {
                    // ★★ t71 修复（实测：今天正在跑的「联机锄地-混合精英」被误判为中断）：
                    //
                    //   场景：回填历史日志（11-20…11-25）时，OnFileChanged 被逐份文件调用。
                    //   当处理到比「当前 open run」更早的文件时，上面的日期不等条件成立，
                    //   于是把**今天的** run 当成「跨天分段」关掉了：
                    //     start=08:32:20  end=08:32:20  state=Interrupted
                    //     detail=「跨天换文件分段(非异常)；结束时刻早于开始（乱序行），已夹齐」
                    //   而它其实一直在跑（日志 09:48 仍在写该组）。
                    //
                    //   根因：跨天分段的语义是「时间往前推进到新的一天」，
                    //   **绝不能用一份更早的文件去关闭一个更晚的 run**。
                    //   回填历史时 srcFile 比 run 旧，方向反了，必须直接跳过。
                    if (run.StartAtMs >= fileDayMs)
                    {
                        // run 的开始日期 >= 当前文件日期 → 这个 run 比文件还新，
                        // 是「回填历史文件时遇到的今天的 run」，不能关它。
                        // 只更新时钟基线到该文件日期，让后续解析落在那一天。
                        return;
                    }

                    long segEnd = run.LastEventMs > 0 ? run.LastEventMs : clock.LastMs;
                    // 兜底：当日最后事件晚于新文件 0 点（时钟漂移）就夹到 23:59:59.999
                    long dayEnd = fileDayMs - 1;
                    if (segEnd >= fileDayMs) segEnd = dayEnd;
                    // ★★ t56 修复（src_file_end 错误）：
                    //   原来用 FindPriorFile(srcFile) 猜「上一份日志」，但那是按目录里日期最大的
                    //   更早文件猜的，在历史回填（连续跨多份文件）时不可靠 —— 实测把 src_file_end
                    //   写成了 20261119.log（当时 srcFile 已不是相邻那份）。
                    //   正确做法：这条 run 本来就有 SrcFileStart（它开始时的文件名），那才是权威来源。
                    //   只有 SrcFileStart 为空（极端异常）才退回推断。
                    string endFile = run.SrcFileStart.Length > 0 ? run.SrcFileStart : FindPriorFile(srcFile);
                    CloseRunLocked(run, "Interrupted", "跨天换文件分段(非异常)",
                        segEnd, endFile,
                        backfilled: false, daySplit: true);
                    OpenRuns.Remove(userName);

                    PendingSplits[userName] = new PendingDaySplit
                    {
                        Group = run.Group,                 // O2：组名必须继承，绝不能丢
                        OldSegEndMs = segEnd,
                        NewFile = BaseName(srcFile),
                        DeadlineMs = NowMs() + DaySegmentFirstEventTimeoutMs,
                    };
                    return;
                }

                // 同一天内的文件重建（罕见）：维持原有续跑/陈旧兜底语义
                long firstTs = clock.LastMs;
                if (!OpenRuns.TryGetValue(userName, out var run2) || run2 == null) return;

                // ★ t5 O1 订正：重启后时钟无基线（LastMs=0）→ 不 close open 行
                //   （等首个事件来重建基线；若组已结束走 EndGroup/backfill，绝不 ghost）。
                if (firstTs <= 0) return;

                long gap = firstTs > 0 && run2.LastEventMs > 0 ? firstTs - run2.LastEventMs : long.MaxValue;
                if (gap <= ContinuityGapMs)
                {
                    // 续跑：组名/开始时刻保持权威。is_backfilled 仅在「重启后靠 DB open 行恢复」
                    // 或「结束事件时内存无窗口走 DB 补全」时置 1（契约 §4.5：正常续跑 = 0）。
                    return;
                }
                // 陈旧 open 兜底：close Interrupted，end = 最近归因时刻
                CloseRunLocked(run2, "Interrupted", RunRecordStore.InferredLogGap,
                    run2.LastEventMs, srcFile, backfilled: true);
                OpenRuns.Remove(userName);
            }
        }

        /// <summary>同目录按日期找上一份日志文件名（srcFile 的前一天）。</summary>
        private static string FindPriorFile(string srcFile)
        {
            try
            {
                string? dir = System.IO.Path.GetDirectoryName(srcFile);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return BaseName(srcFile);
                // 文件名形如 better-genshin-impactYYYYMMDD.log：取日期更小的最近一份
                string? best = null; long bestDay = 0;
                if (!TryFileDay(srcFile, out long curDay)) return BaseName(srcFile);
                foreach (string f in System.IO.Directory.GetFiles(dir, "better-genshin-impact*.log"))
                {
                    if (TryFileDay(f, out long d) && d < curDay && d > bestDay) { bestDay = d; best = f; }
                }
                return best != null ? BaseName(best) : BaseName(srcFile);
            }
            catch { return BaseName(srcFile); }
        }

        /// <summary>
        /// 用一段**新增**日志文本更新记录。只做内存归因 + 入队，零文件 IO。
        /// 重喂（重启重扫）安全：自然键确定性，写线程 INSERT OR IGNORE。
        /// </summary>
        public static void Feed(string userName, string logText, string srcFile,
            long fileSize = 0, long fileWriteTicks = 0)
        {
            if (!string.IsNullOrEmpty(logText))
                Feed(userName, new BgiLogBatch(logText, srcFile), srcFile, fileSize, fileWriteTicks);
        }

        internal static void Feed(string userName, BgiLogBatch batch, string srcFile,
            long fileSize = 0, long fileWriteTicks = 0, IngestSource? source = null)
        {
            if (string.IsNullOrWhiteSpace(userName) || batch.Text.Length == 0) return;
            try
            {
                List<Ev> events = ScanEvents(userName, batch, srcFile, fileSize, fileWriteTicks, source);
                if (events.Count > 0)
                {
                    events.Sort((a, b) => a.Pos.CompareTo(b.Pos));
                    lock (StateLock)
                    {
                        // ★ t6 惰性开窗：换文件后首个事件（无论什么类型）实体化次日段。
                        //   用第一条事件的时刻建段，随后的 StartGroup 等会并入该段。
                        if (PendingSplits.ContainsKey(userName) && !OpenRuns.ContainsKey(userName))
                        {
                            MaterializePendingSplitAt(userName, events, srcFile);
                        }
                        foreach (var ev in events)
                        {
                            // A restored run can be newer than the replayed part of the same log file.
                            // ScanEvents has already archived the raw line; only reject its attribution.
                            if (ev.TsMs > 0 && OpenRuns.TryGetValue(userName, out var run)
                                && run != null && ev.TsMs < run.StartAtMs) continue;
                            ev.Apply?.Invoke();
                        }
                    }
                }
                // t6 P)：有产出 = running（状态时段观测；不额外记段）
                if (!BackfillMode.Value && !batch.SourceUtcOffset.HasValue)
                    ObserveBgiState(userName, clockLastMs(userName), null, srcFile);

                // ★ t6 H/L 守恒自检：sum(route.picked)+run级 picked == run.picks（pick 口径）。
                //   三类之和守恒在验证工程对 pick_event 表断言（行数=日志行数）。
                //   差异写 run.detail/pick_unattributed，绝不静默吞掉。
                CheckPickConservation(userName);
            }
            catch { /* 解析失败不能影响日志主流程 */ }
        }

        /// <summary>位置有序事件（同 chunk 内按出现顺序应用到状态机）。</summary>
        private delegate void EvApply();
        private sealed class Ev
        {
            public int Pos;
            public EvApply? Apply;
            /// <summary>t6：事件时刻（惰性开窗取首事件 ts 用）。</summary>
            public long TsMs;
        }

        /// <summary>扫一个 chunk：逐行解析时间戳 + 错误块 + 全部锚点匹配。</summary>
        private static List<Ev> ScanEvents(string user, BgiLogBatch batch, string srcFile, long fileSize,
            long fileWriteTicks, IngestSource? source)
        {
            var events = new List<Ev>();
            var rawEvents = new List<RawEvent>();
            string rawFileKey = user + "\u001f" + BaseName(srcFile);
            long rawChunkOffset = 0;
            if (source == null)
            {
                lock (StateLock)
                {
                    // Standalone text feed has no physical file offset and retains the legacy sequence.
                    bool rawRescan = !Clocks.TryGetValue(user, out var previousClock) || previousClock.LastMs <= 0;
                    rawChunkOffset = rawRescan ? 0 : RawChunkSequences.TryGetValue(rawFileKey, out long seq) ? seq + 1 : 0;
                    RawChunkSequences[rawFileKey] = rawChunkOffset;
                }
            }

            DayClock clock;
            ErrAccum errors;
            lock (StateLock)
            {
                clock = GetClock(user);
                errors = GetErrAccum(user);
            }

            // ★★ t77 修复（实测：今天的日志里出现 11-24 的时间戳，导致数据串天）：
            //
            //   原逻辑：`if (clock.FileDayMs == 0 && !TryFileDay(...))` —— 只在**没设置过**时才设。
            //   而回填历史文件时 OnFileChanged 会把 clock.FileDayMs 改到历史那一天（如 11-24），
            //   回填完成后**没有恢复**。此后喂今天的日志，绝对时刻 = 11-24 + [10:12:27]，
            //   于是今天的数据被算成 11-24 —— 实测 route 表里 4 条今天写入的记录落在 11-24。
            //
            //   修法：**每次 Feed 都按 srcFile 校验**。文件名日期与 clock 不一致就重置天轴
            //   （LastRawMs 也归零，避免时钟倒退误判）。日志文件名自带日期是权威依据。
            long feedFileDay = batch.FileDay is DateTime fileDay ? FileDayMs(fileDay, batch.SourceUtcOffset) : 0;
            clock.SourceUtcOffset = batch.SourceUtcOffset;
            if (feedFileDay > 0)
            {
                if (clock.FileDayMs != feedFileDay)
                {
                    lock (StateLock)
                    {
                        clock.FileDayMs = feedFileDay;
                        clock.LastRawMs = long.MinValue;
                    }
                }
            }
            else if (clock.FileDayMs == 0)
            {
                // 无文件名日期：退化为当天（只影响时刻精度，不影响归因正确性）
                lock (StateLock) { clock.FileDayMs = ToMs(DateTime.Now.Date); }
            }

            long lastMs = clock.LastMs;
            if (!string.Equals(clock.VersionSourceFile, srcFile, StringComparison.OrdinalIgnoreCase))
            {
                clock.VersionSourceFile = srcFile;
                clock.TeaBagVersion = batch.TeaBagVersion;
            }
            clock.TeaBagVersion ??= batch.TeaBagVersion;
            var lines = batch.Lines;
            ReadOnlySpan<int> lineEnds = source == null ? default : source.LineEnds.Span;
            string sourceDay = batch.FileDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            long? firstLineMs = null;

            // Only LF-terminated lines are considered in the collector. Other consumers can use the last partial line.
            for (int i = 0; i < lines.Length - 1; i++)
            {
                ref var logLine = ref lines[i];
                string line = logLine.Text;
                int lineStart = logLine.Start;
                int relativeByte = source == null || i == 0 ? 0 : lineEnds[i - 1];
                long sourceOffset = source == null ? 0 : source.FirstByte + relativeByte;
                int sourceLength = source == null ? 0 : lineEnds[i] - relativeByte;
                long lineMs = lastMs;
                var stamp = logLine.Timestamp;
                string level = stamp.Success ? stamp.Groups["level"].Value : "";

                long ms = 0;
                bool resolved = stamp.Success && (batch.SourceUtcOffset.HasValue
                    ? TryResolveLanTimestamp(batch, stamp, clock, out ms)
                    : ResolveTs(clock, stamp.Groups["time"].ValueSpan, out ms));
                if (resolved)
                {
                    if (source == null && ms < lastMs - 12 * 3600_000)
                    {
                        rawChunkOffset = 0;
                        lock (StateLock) { RawChunkSequences[rawFileKey] = 0; RawByteOffsets[rawFileKey] = 0; }
                    }
                    lineMs = ms;
                    lastMs = ms;
                    firstLineMs ??= ms;
                }

                if (BgiLogParser.TryReadBgiVersion(line, out bool teaBag)) clock.TeaBagVersion = teaBag;
                if (logLine.IsInterruptionCleanup)
                {
                    if (stamp.Success && errors.InBlock) FlushErrBlock(user, errors, events);
                    errors.InBlock = errors.PendingException = false;
                    errors.Detail.Clear();
                }
                else
                {
                    ScanErrBlock(user, errors, line, lineMs, level, stamp.Success, srcFile, lineStart, events,
                        clock.TeaBagVersion == true);
                }

                int firstEvent = events.Count;
                var anchor = ScanAnchors(user, line, logLine.PickEvents, lineMs, lineStart, srcFile, events,
                    source?.PickScope ?? rawChunkOffset, source == null ? lineStart : sourceOffset,
                    errors.InBlock && errors.TeaBagError, logLine.GroupEvent, logLine.InterruptionDetail, logLine.IsInterruptionSignal);
                for (int j = firstEvent; j < events.Count; j++) events[j].TsMs = lineMs;

                // Keep the syntactic anchor even when the state machine rejects its captured values.
                if (lineMs > 0 && logLine.CoopRoster.HasValue && (resolved || !stamp.Success)) anchor = BgiLogParser.CoopRosterAnchor;
                else if (lineMs > 0 && logLine.CoopOutcome.HasValue && (resolved || !stamp.Success)) anchor = BgiLogParser.CoopOutcomeAnchor;
                else if (lineMs > 0 && logLine.GuestReady && (resolved || !stamp.Success)) anchor = BgiLogParser.GuestReadyAnchor;
                else if (lineMs > 0 && logLine.CoopProhibited && (resolved || !stamp.Success))
                {
                    anchor = BgiLogParser.CoopProhibitionAnchor;
                    string message = BgiLogParser.Body(line);
                    bool inBlock = errors.InBlock && errors.TsMs == lineMs && errors.CurrentFile == srcFile;
                    string detail = inBlock ? errors.Detail.ToString() : line;
                    string errorSource = inBlock ? errors.Source : "";
                    if (inBlock) errors.CoopProhibitionEmitted = true;
                    errors.LastErrDetail = null;
                    events.Add(new Ev
                    {
                        Pos = lineStart, TsMs = lineMs,
                        Apply = () => EmitError(user, lineMs, "", message, detail, errorSource, srcFile, teaBag: false)
                    });
                }
                else if (logLine.IsInterruptionSignal) anchor = "run_interrupt_request";
                else if (logLine.IsInterruptionCleanup && anchor.Length == 0) anchor = "run_interrupt_cleanup";
                else if (lineMs > 0 && anchor.Length == 0 && (resolved || !stamp.Success) &&
                    BgiLogParser.IsNativeCoopEvent(line)) anchor = BgiLogParser.NativeCoopAnchor;
                ArchiveRawLine(user, logLine.Raw, line, lineStart, lineMs, level, srcFile, rawEvents,
                    rawChunkOffset, anchor, stamp, rawFileKey, sourceDay, fileSize, fileWriteTicks,
                    source, sourceOffset, sourceLength);
            }

            lock (StateLock)
            {
                clock.LastMs = lastMs;
                // 次日续跑段从该文件的首个时间戳开始。
                if (firstLineMs.HasValue) FirstLineTs[user] = firstLineMs.Value;
            }
            // 单 chunk 批量入队：后台线程单事务写入；原始事实不经过状态机筛选。
            RunRecordStore.AddCollectedRawEvents(rawEvents, notifyCoopProhibition: source != null && !BackfillMode.Value);
            return events;
        }

        private static DayClock GetClock(string user)
        {
            if (!Clocks.TryGetValue(user, out var c))
            {
                c = new DayClock { FileDayMs = 0, LastMs = 0, LastRawMs = long.MinValue };
                Clocks[user] = c;
            }
            return c;
        }

        /// <summary>单行锚点匹配（除 ERR 块外全部边界事件）。</summary>
        private static string ScanAnchors(string user, string line, IReadOnlyList<BgiPickEvent> picks, long lineMs, int lineStart,
            string srcFile, List<Ev> events, long chunkOffset, long pickLine, bool teaBagError,
            BgiGroupEvent? groupEvent, string? interruptionDetail, bool interruptionSignal)
        {
            if (line.Length == 0) return "";
            List<string>? tags = null;

            void AddTag(string tag)
            {
                tags ??= new List<string>(4);
                if (!tags.Contains(tag)) tags.Add(tag);
            }

            Match Tag(Match match, string tag)
            {
                if (match.Success) AddTag(tag);
                return match;
            }

            if (BgiLogParser.TryCharacterEvent(line.AsSpan(), out var characterKind, out _))
                AddTag(BgiLogParser.CharacterEventAnchor(characterKind));

            if (BgiLogParser.IsRouteStuckFeedback(line)) RecordFeedbackMatch(BgiLogParser.RouteStuckFeedbackKind);
            if (BgiLogParser.IsCatMentionFeedback(line)) RecordFeedbackMatch(BgiLogParser.CatMentionFeedbackKind);
            if (BgiLogParser.IsSkipInteractionFeedback(line)) RecordFeedbackMatch(BgiLogParser.SkipInteractionFeedbackKind);

            void RecordFeedbackMatch(string kind)
            {
                AddTag(kind);
                if (BackfillMode.Value || lineMs <= 0 || teaBagError) return;
                var match = new RunRecordStore.FeedbackLogMatch(user, BaseName(srcFile), lineMs, line, kind);
                events.Add(new Ev { Pos = lineStart, Apply = () => RunRecordStore.NotifyFeedbackLogMatch(match) });
            }

            if (groupEvent is BgiGroupEvent group)
            {
                AddTag(group.Kind switch
                {
                    BgiGroupEventKind.Start => "run_start",
                    BgiGroupEventKind.Finish => "run_finish",
                    BgiGroupEventKind.Cancel => "run_cancel",
                    BgiGroupEventKind.Interrupt => "run_interrupt",
                    _ => "run_fail",
                });
                if (ValidGroup(group.Name))
                {
                    string state = group.Kind switch
                    {
                        BgiGroupEventKind.Finish => "Finished",
                        BgiGroupEventKind.Cancel => "Cancelled",
                        BgiGroupEventKind.Interrupt => "Interrupted",
                        _ => group.Result.Equals("Cancelled", StringComparison.OrdinalIgnoreCase) ? "Cancelled" : "Failed",
                    };
                    events.Add(new Ev
                    {
                        Pos = group.Position,
                        Apply = group.Kind == BgiGroupEventKind.Start
                            ? () => StartGroup(user, group.Name, group.ScriptCount, lineMs, srcFile)
                            : () => EndGroup(user, group.Name, state, group.Result, lineMs, srcFile),
                    });
                }
            }

            for (Match m = Tag(RxScriptStart.Match(line), "script_start"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => StartRoute(user, "script", name, null, lineMs, srcFile) });
            }

            // 脚本结束（带耗时）→ 关 script 窗口；不带耗时且名字 == 当前打开路线 → 关 route 窗口
            var meDur = Tag(RxScriptEndDur.Match(line), "script_end");
            if (meDur.Success)
            {
                string name = meDur.Groups["name"].Value.Trim();
                if (name.Length > 0)
                    events.Add(new Ev { Pos = lineStart + meDur.Index, Apply = () => EndRoute(user, name, "script", lineMs, srcFile, meDur.Groups["dur"].Value, interruption: interruptionDetail) });
            }
            else
            {
                for (Match m = Tag(BgiLogParser.ScriptEndPlain.Match(line), "script_end"); m.Success; m = m.NextMatch())
                {
                    string name = m.Groups["name"].Value.Trim();
                    if (name.Length == 0) continue;
                    events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => EndRoute(user, name, null, lineMs, srcFile, "", interruption: interruptionDetail) });
                }
            }

            for (Match m = Tag(BgiLogParser.RouteLoopEnter.Match(line), "route_start"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => StartRoute(user, "route", name, CurrentScriptId(user), lineMs, srcFile) });
            }

            // Match the named map start against the active execution when applying the event.
            for (Match m = Tag(BgiLogParser.MapTrackingStart.Match(line), "map_tracking"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => StartMapTracking(user, name, lineMs, srcFile, pickLine) });
            }

            // ── t6 A) 激活CD 线路层（kind="cd_line"；独立于 script/route 两层）──
            //   开始：挤掉前一线路（结构性边界）；成功：正常收尾 Finished。
            //   失败与可恢复的报错分开，原文仍由 err 表承载。
            for (Match m = Tag(RxCdLineStart.Match(line), "cd_line"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => StartRoute(user, "cd_line", name, CurrentScriptId(user), lineMs, srcFile) });
            }
            for (Match m = Tag(BgiLogParser.CdLineOk.Match(line), "cd_line"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => EndRoute(user, name, null, lineMs, srcFile, "", completed: true) });
            }

            // ── t6 锄地补充锚点 ─────────────────────────────────────────────
            //   名字型「开始第 x/y 条线路」：与「进入路线循环」同语义（route 开窗/挤掉），带序号供 Skipped 推断
            for (Match m = Tag(RxRouteIdxStart.Match(line), "route_index"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                int idx = int.TryParse(m.Groups["idx"].Value, out int i1) ? i1 : 0;
                int total = int.TryParse(m.Groups["total"].Value, out int i2) ? i2 : 0;
                events.Add(new Ev
                {
                    Pos = lineStart + m.Index,
                    Apply = () => StartRouteIdx(user, name, CurrentScriptId(user), lineMs, srcFile, idx, total),
                });
            }
            //   「完成第 x/y 条线路」是路线继续执行并完成的证据。
            for (Match m = Tag(BgiLogParser.RouteIndexDone.Match(line), "route_index"); m.Success; m = m.NextMatch())
            {
                string name = m.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => EndRoute(user, name, null, lineMs, srcFile, "", completed: true) });
            }
            if (line.Contains("战斗", StringComparison.Ordinal) || line.Contains("传送", StringComparison.Ordinal) ||
                line.Contains("联机", StringComparison.Ordinal) || line.Contains("[多世界]", StringComparison.Ordinal))
            {
                string body = BgiLogParser.Body(line);
                if (BgiLogParser.RouteActivity(body) is { } activity)
                {
                    AddTag(activity switch
                    {
                        BgiRouteEvidenceKind.CombatStart => "route_combat_start",
                        BgiRouteEvidenceKind.CombatEnd => "route_combat_end",
                        BgiRouteEvidenceKind.CombatStop => "route_combat_stop",
                        BgiRouteEvidenceKind.CombatIntent => "route_combat_intent",
                        BgiRouteEvidenceKind.TeleportStart => "teleport_started",
                        BgiRouteEvidenceKind.TeleportArrival => "teleport_completed",
                        BgiRouteEvidenceKind.TeleportRetry => "teleport_retry",
                        BgiRouteEvidenceKind.TeleportCancel => "teleport_cancelled",
                        _ => "teleport_failed"
                    });
                    events.Add(new Ev { Pos = lineStart, Apply = () => {
                        RecordRouteActivity(user, srcFile, lineMs, activity, pickLine);
                        if (activity == BgiRouteEvidenceKind.TeleportArrival) SetRouteOutcome(user, srcFile, "", "");
                    } });
                }
                if (BgiLogParser.IsExplicitCoopRun(body))
                {
                    AddTag("route_coop_context");
                    events.Add(new Ev { Pos = lineStart, Apply = () => MarkCoopRun(user, srcFile) });
                }
            }
            var abandoned = Tag(BgiLogParser.RouteAbandoned.Match(line), "route_abandoned");
            if (abandoned.Success)
            {
                string name = abandoned.Groups["name"].Value.Trim();
                events.Add(new Ev
                {
                    Pos = lineStart,
                    Apply = () => {
                        SetRouteOutcome(user, srcFile, name, line);
                        RecordRouteActivity(user, srcFile, lineMs, BgiRouteEvidenceKind.RouteStop, long.MaxValue, name);
                    }
                });
            }
            if (interruptionSignal)
                events.Add(new Ev { Pos = lineStart, Apply = () => RecordRouteActivity(user, srcFile, lineMs,
                    BgiRouteEvidenceKind.RouteStop, long.MaxValue) });
            //   数量型（共加载 N 条路线 / 上报路线列表 N 条）：落到 run.planned_routes（C）
            var plan = Tag(RxRoutePlanCount.Match(line), "route_plan");
            if (plan.Success)
            {
                int n = 0;
                if (plan.Groups["n1"].Success) n = int.TryParse(plan.Groups["n1"].Value, out int v1) ? v1 : 0;
                else if (plan.Groups["n3"].Success) n = int.TryParse(plan.Groups["n3"].Value, out int v3) ? v3 : 0;
                if (n > 0)
                    events.Add(new Ev { Pos = lineStart + plan.Index, Apply = () => SetPlannedRoutes(user, n, srcFile) });
            }
            // ── 狗粮收益锚点（2026-11-26）────────────────────────────────────
            //   纯按日志格式匹配、不认组名。同一次运行内出现多次时
            //   AccumDogfoodGain 用「后写覆盖」实现取最后一次（= 本轮真实收益）。
            for (Match m = RxDogfoodExp.Match(line); m.Success; m = m.NextMatch())
            {
                if (!long.TryParse(m.Groups["v"].Value, out long dfExp)) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => AccumDogfoodGain(user, dfExp, 0, srcFile) });
            }
            for (Match m = RxDogfoodMora.Match(line); m.Success; m = m.NextMatch())
            {
                if (!long.TryParse(m.Groups["v"].Value, out long dfMora)) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => AccumDogfoodGain(user, 0, dfMora, srcFile) });
            }

            // ── 轮次锚点（2026-11-26）────────────────────────────────────────
            //   两种写法各出现一次；同一轮重复触发是幂等的（只覆盖同样的 N/M/host）。
            for (Match m = RxRoundBracket.Match(line); m.Success; m = m.NextMatch())
            {
                if (!int.TryParse(m.Groups["idx"].Value, out int ri)) continue;
                int rt = int.TryParse(m.Groups["total"].Value, out int t) ? t : 0;
                string rh = m.Groups["host"].Value.Trim();
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => TouchRound(user, ri, rt, rh, srcFile, lineMs) });
            }
            for (Match m = RxRoundMultiWorld.Match(line); m.Success; m = m.NextMatch())
            {
                if (!int.TryParse(m.Groups["idx"].Value, out int ri)) continue;
                int rt = int.TryParse(m.Groups["total"].Value, out int t) ? t : 0;
                string rh = m.Groups["host"].Value.Trim();
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => TouchRound(user, ri, rt, rh, srcFile, lineMs) });
            }

            // 路径组头 / 开始遍历：仅记录上下文（不生成路线行）
            if (RxPathGroupHeader.IsMatch(line) || RxTraverseStart.IsMatch(line))
            {
                AddTag("route_context");
                events.Add(new Ev { Pos = lineStart, Apply = () => TouchRun(user, lineMs) });
            }

            foreach (var pick in picks)
            {
                AddTag(pick.Kind);
                events.Add(new Ev
                {
                    Pos = lineStart + pick.Position,
                    Apply = () => AccumPick(user, pick.Item, lineMs, pick.Kind, pickLine, pick.Position, srcFile, chunkOffset),
                });
            }
            for (Match m = Tag(BgiLogParser.Exp.Match(line), "exp"); m.Success; m = m.NextMatch())
            {
                long v = BgiLogParser.RewardValue(m);
                if (v <= 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => AccumReward(user, v, 0, lineMs, srcFile) });
            }
            for (Match m = Tag(BgiLogParser.Mora.Match(line), "mora"); m.Success; m = m.NextMatch())
            {
                long v = BgiLogParser.RewardValue(m);
                if (v <= 0) continue;
                events.Add(new Ev { Pos = lineStart + m.Index, Apply = () => AccumReward(user, 0, v, lineMs, srcFile) });
            }
            return tags == null ? "" : string.Join(",", tags);
        }

        private static string? CurrentScriptId(string user)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run?.Route == null) return null;
            return run.Route.Kind == "script" ? run.Route.RouteId : run.Route.ParentRouteId;
        }

        private static void StartMapTracking(string user, string name, long at, string path, long sourcePos)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || !MatchesEvidenceSource(run, path)) return;
            var route = run.Route;
            bool same = route is { Kind: "route" or "cd_line" } &&
                route.RoundStartedAtMs == run.RoundStartedAtMs &&
                string.Equals(route.Name, name, StringComparison.OrdinalIgnoreCase);
            if (!same)
            {
                string kind = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "route" : "script";
                StartRoute(user, kind, name, kind == "route" ? CurrentScriptId(user) : null, at, path);
                route = run.Route;
            }
            if (at <= 0 || route is not { Kind: "route" or "cd_line" } ||
                at < route.StartAtMs || !string.Equals(route.Name, name, StringComparison.OrdinalIgnoreCase)) return;
            run.LastEventMs = Math.Max(run.LastEventMs, at);
            if (route.TrackingObserved) return;
            route.TrackingObserved = true;
            if (run.RoundStartedAtMs > 0 && run.RoundStartedAtMs <= at)
                RunRecordStore.AddRouteEvidence(route.RouteId, run.RoundStartedAtMs, BgiRouteEvidenceKind.RoundStart, sourcePos);
            RunRecordStore.AddRouteEvidence(route.RouteId, at, run.ExplicitCoopRun
                ? BgiRouteEvidenceKind.CoopTracking : BgiRouteEvidenceKind.Tracking, sourcePos);
        }

        private static void MarkCoopRun(string user, string path)
        {
            if (OpenRuns.TryGetValue(user, out var run) && MatchesEvidenceSource(run, path)) run.ExplicitCoopRun = true;
        }

        private static bool MatchesEvidenceSource(OpenRun run, string path) => IsSameDayAsOpenRun(run, path) &&
            (run.LiveSourcePath.Length == 0 || string.Equals(run.LiveSourcePath, path, StringComparison.OrdinalIgnoreCase));

        private static void RecordRouteActivity(string user, string path, long at, BgiRouteEvidenceKind kind,
            long sourcePos, string name = "")
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run.Route is not { Kind: "route" or "cd_line" } route ||
                at <= 0 || at < route.StartAtMs || !MatchesEvidenceSource(run, path) ||
                (name.Length > 0 && !string.Equals(name, route.Name, StringComparison.OrdinalIgnoreCase))) return;
            RunRecordStore.AddRouteEvidence(route.RouteId, at, kind, sourcePos);
        }

        /// <summary>
        /// 配置组名校验（**采集层过滤**）。
        ///
        /// ★ 为什么必须在这里拦：BGI 在「取消执行配置组: "X"」里会把**框架异常消息**
        ///   当成组名塞进来。实测生产库（run.db，2026-11-20 ~ 11-25）里出现了
        ///   "The operation was canceled." ×11、"A task was canceled." ×1 ——
        ///   它们一旦进 run 表就成了「一个配置组」，数据中心只能显示成一堆假卡片。
        /// ★ 只拦**明确的**异常文本（整串相等）与异常类名/取消短语，
        ///   不做其它语义猜测 —— 正常组名（中文 / 英文 / 带数字符号）一律放行。
        /// ★ raw_event 里那一行原文照旧保留（raw 不做有效性筛选），只是不再生成 run 行。
        /// </summary>
        internal static bool ValidGroup(string name) => BgiLogParser.ValidGroupName(name);

        /// <summary>实测被误当成配置组名的框架异常消息（大小写不敏感整串匹配）。</summary>
        private static readonly string[] BogusGroupNames =
        {
            "The operation was canceled.",
            "The operation was cancelled.",
            "A task was canceled.",
            "A task was cancelled.",
            "OperationCanceledException",
            "TaskCanceledException",
        };

        /// <summary>
        /// [ERR] 多行块累积（契约 §1.5）：
        ///   头行（[ts] [ERR] … logger）开块；其后所有**无时间戳头**的行是消息体/栈，
        ///   直到出现下一个带时间戳头的行（任意级别）或块超过 512 行 / 64 KB 兜底。
        ///   块结束（换块/换文件/收尾）时一次性投递 ErrorRecord（含完整 detail）。
        /// </summary>
        private static void ScanErrBlock(string user, ErrAccum acc, string line, long lineMs, string level,
            bool hasTsHead, string srcFile, int lineStart, List<Ev> events, bool teaBag)
        {
            if (hasTsHead)
            {
                // 新头行：先结算旧块（如果有）
                if (acc.InBlock) FlushErrBlock(user, acc, events);
                if (level == "ERR")
                {
                    acc.InBlock = true;
                    acc.CoopProhibitionEmitted = false;
                    acc.TeaBagError = teaBag;
                    acc.TsMs = lineMs;
                    acc.HeaderLevel = "ERR";
                    acc.Detail.Clear();
                    acc.TrailingBlank = 0;
                    acc.CurrentFile = srcFile;
                    acc.Source = ExtractSource(line);
                    acc.LastErrTsMs = lineMs;
                    acc.LastErrSource = acc.Source;
                    acc.StartPos = lineStart;
                    AppendDetail(acc, line);
                }
                return;
            }

            if (!acc.InBlock)
            {
                // 未开块：检测「执行脚本时发生异常」/「XyzException: …」内容行 ——
                // 这是 ERR 头引用的完整异常文本（ClearScript 栈横跨十几行），必须并入最近 ERR 的 detail。
                if (LooksLikeExceptionBody(line))
                {
                    acc.InBlock = true;
                    acc.CoopProhibitionEmitted = false;
                    acc.TeaBagError = false;
                    acc.PendingException = true;
                    acc.TsMs = acc.LastErrTsMs > 0 ? acc.LastErrTsMs : lineMs;
                    acc.HeaderLevel = "ERR";
                    acc.Detail.Clear();
                    acc.TrailingBlank = 0;
                    acc.CurrentFile = srcFile;
                    acc.StartPos = lineStart;
                    if (acc.Source.Length == 0) acc.Source = acc.LastErrSource;
                    AppendDetail(acc, line);
                }
                return;
            }
            if (line.Length == 0)
            {
                acc.TrailingBlank++;
                return;   // 尾部空行不落 detail（日志为 [ts] 头 + 内容 + 空行 三段式）
            }
            while (acc.TrailingBlank > 0) { AppendDetail(acc, ""); acc.TrailingBlank--; }  // 块内空行保留
            AppendDetail(acc, line);
            if (acc.Detail.Length > 64 * 1024 || acc.TrailingBlank > 512) FlushErrBlock(user, acc, events);
        }

        private static ErrAccum GetErrAccum(string user)
        {
            if (!ErrBlocks.TryGetValue(user, out var a))
            {
                a = new ErrAccum();
                ErrBlocks[user] = a;
            }
            return a;
        }

        private static void AppendDetail(ErrAccum acc, string line)
        {
            if (acc.Detail.Length > 0) acc.Detail.Append('\n');
            acc.Detail.Append(line);
            if (acc.Detail.Length > 128 * 1024) acc.Detail.Length = 128 * 1024;   // 兜底防炸内存
        }

        /// <summary>头行尾部取 logger/category（最后一个空格后的标识符段）。</summary>
        /// <summary>异常正文特征：执行脚本时发生异常 / XxxException: … / at …（栈帧行由 InBlock 捕获）。</summary>
        private static bool LooksLikeExceptionBody(string line)
        {
            if (line.Length == 0) return false;
            if (line.StartsWith("执行脚本时发生异常", StringComparison.Ordinal)) return true;
            int at = line.IndexOf(' ');   // "Microsoft.ClearScript.ScriptEngineException: ..."
            string head = at > 0 ? line[..at] : line;
            return head.EndsWith("Exception", StringComparison.Ordinal)
                && line.Length > head.Length && line[head.Length] == ':';
        }

        private static string ExtractSource(string headerLine)
        {
            int idx = headerLine.LastIndexOf(']');
            if (idx < 0 || idx + 1 >= headerLine.Length) return "";
            return headerLine[(idx + 1)..].Trim();
        }

        /// <summary>结算当前累积块 → 投 ErrorRecord（含异常类型/消息提取）。</summary>
        private static void FlushErrBlock(string user, ErrAccum acc, List<Ev> events)
        {
            if (!acc.InBlock) return;
            acc.InBlock = false;
            if (acc.CoopProhibitionEmitted)
            {
                acc.CoopProhibitionEmitted = false;
                return;
            }
            string detail = acc.Detail.ToString();
            if (detail.Length == 0) return;

            string exceptionType = ExtractExceptionType(detail);
            string message = ExtractFirstMessage(detail);
            long ts = acc.TsMs;
            string source = acc.Source;
            string file = acc.CurrentFile;
            bool teaBag = acc.TeaBagError;

            if (acc.PendingException)
            {
                // 异常栈：追加进最近一条 ERR 的 detail（同一条报错的完整详情），不再单开一行
                acc.PendingException = false;
                if (acc.LastErrDetail != null)
                {
                    acc.LastErrDetail.Append('\n').Append(detail);
                    return;
                }
            }

            var builder = new StringBuilder(detail);
            acc.LastErrDetail = builder;

            // ★ Pos = 块起始行位置：Apply 顺序落在「组开始之后、组结束之前」——
            //   EmitError 在 Apply 时从 OpenRuns 查窗口（归因正确），在 EndRoute 前归类报错。
            int pos = acc.StartPos;
            events.Add(new Ev
            {
                Pos = pos,
                TsMs = ts,
                Apply = () => EmitError(user, ts, exceptionType, message, builder.ToString(), source, file, teaBag)
            });
        }

        private static string ExtractExceptionType(string detail)
        {
            var m = Regex.Match(detail, @"(?<type>[A-Za-z0-9_.]+Exception)");
            return m.Success ? m.Groups["type"].Value : "";
        }

        /// <summary>消息 = 头行之后第一条内容行（截断 500 字由 store 兜底）。</summary>
        private static string ExtractFirstMessage(string detail)
        {
            foreach (var raw in detail.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                // 消息通常在头行之后，禁止联机的单行 ERR 也保留正文。
                if (line[0] == '[' && BgiLogParser.LineTimestamp.Match(line) is { Success: true } stamp)
                {
                    string inline = line[stamp.Length..].Trim();
                    if (BgiLogParser.IsCoopProhibition(inline) || BgiLogParser.IsCoopProhibitionException(inline)) return inline;
                    continue;
                }
                int close = line.IndexOf(']');
                return close >= 0 && close + 1 < line.Length ? line[(close + 1)..].Trim() : line;
            }
            return "";
        }

        // ── 状态机动作（全部在 StateLock 内执行）────────────────────────

        /// <summary>
        /// Feed 侧惰性开窗：用首个事件的时刻建次日段（start=次日日志首个锚点行 ts，确定性）。
        /// 事件无时刻（不可能：每行都有 lineMs 兜底）→ 丢弃 pending 不建段。
        /// </summary>
        private static void MaterializePendingSplitAt(string user, List<Ev> events, string srcFile)
        {
            long start = 0;
            // 优先「chunk 首行时间戳」（O3：start=次日日志首行时刻——不要求首行是锚点行）
            if (FirstLineTs.TryGetValue(user, out long firstLine) && firstLine > 0) start = firstLine;
            // 锚点事件更早（首行无时间戳的极端）→ 用最早事件
            foreach (var ev in events)
                if (ev.TsMs > 0 && (start == 0 || ev.TsMs < start)) start = ev.TsMs;
            if (start <= 0) { PendingSplits.Remove(user); return; }
            MaterializePendingSplit(user, start, srcFile);
        }

        /// <summary>
        /// t6 惰性开窗实体化：PendingSplit 存在且事件未超 90s 兜底 → 用本事件时刻建次日段
        /// （AddRun start=atMs 确定性、组名继承、day_split=1、is_backfilled=0）。
        /// 超时 → 丢弃 pending（不建空段；迟到事件走陈旧 open 行兜底）。
        /// ★ 幂等：run_id 含 start_at_ms；重扫时同样首个事件重建同样时刻 → 同 id → INSERT OR IGNORE。
        /// </summary>
        private static void MaterializePendingSplit(string user, long atMs, string srcFile)
        {
            if (!PendingSplits.TryGetValue(user, out var p) || p == null) return;
            PendingSplits.Remove(user);
            if (atMs <= 0) return;
            // ★★ t56 修复（历史回填丢 run 的根因）：
            //   原来的 90s 兜底用「真实墙钟」（NowMs() > p.DeadlineMs）判断「事件是不是来晚了」。
            //   这个判据只对**实时采集**成立 —— 实时时事件确实在几秒内到达。
            //   但**历史回填**是几天的数据在几十秒内跑完：
            //     · p.DeadlineMs 是「切分那一刻的墙钟 + 90s」；
            //     · 回填一份 37MB 日志要 60~90s，处理到下一份时墙钟早过 deadline；
            //     · 于是后续每份文件的 PendingSplit 全被判「来晚了」→ **不建 run**。
            //   实测后果：11-21 及之后的 run 全部缺失，今天的「正在运行」也消失。
            //   修法：回填/重扫路径显式跳过墙钟检查（只看时间戳关系，不看真实时钟）。
            if (!BackfillMode.Value && NowMs() > p.DeadlineMs
                && atMs < p.OldSegEndMs + DaySegmentFirstEventTimeoutMs)
            {
                // 时间戳早于兜底线：可能是一次全量重扫的旧行，不据此建段（重扫幂等由自然键保证）
                return;
            }

            long startMs = atMs;
            string runId = RunRecordStore.MakeRunId(user, p.Group, startMs);
            var run = new OpenRun
            {
                Account = user,
                Group = p.Group,
                StartAtMs = startMs,
                RunId = runId,
                SrcFileStart = p.NewFile.Length > 0 ? p.NewFile : BaseName(srcFile),
                LiveSourcePath = srcFile,
                LastEventMs = startMs,
                LazyStart = false,
                DaySplitSeg = true,
            };
            OpenRuns[user] = run;

            RunRecordStore.AddRun(new RunRecord
            {
                RunId = runId,
                Account = user,
                GroupName = p.Group,
                StartAtMs = startMs,
                State = "Running",
                SrcFileStart = run.SrcFileStart,
                StartDay = DayOf(startMs),
                DaySplit = true,             // O5：两条都置 1
                IsCrossDay = true,           // O5：参与跨天分段
            });
        }

        private static void StartGroup(string user, string g, int n, long atMs, string srcFile)
        {
            // ★ t6 惰性开窗落地：换文件后的次日段在这里/首个事件处实体化。
            //   PendingSplit 存在 → 先尝试用「本事件时刻」建次日段（组名继承自 PendingSplit），
            //   再按普通 StartGroup 处理（若同组则并入该段，不重复开窗）。
            MaterializePendingSplit(user, atMs, srcFile);

            if (OpenRuns.TryGetValue(user, out var prev) && prev != null)
            {
                // ★★ t75 修复（实测证据：close-trace.log + PumpBackfill 调用栈）：
                //
                //   回填历史日志时，OpenRuns[user] 里混着**今天**正在跑的窗口，
                //   而 PumpBackfill 喂进来的是 11-23 等历史文件的事件。
                //   下面的逻辑会用历史事件去关闭今天的窗口 ——
                //   实测：「CD采集-全采集」start=18:07:26（11-23 的事）被用来关闭
                //   今天正在跑的那条，detail 写成「下一个配置组已开始」。
                //
                //   t73 我用「atMs < prev.StartAtMs」判断，**没能拦住** ——
                //   因为历史事件的时刻（18:07）比今天的 start（08:32）更大，条件不成立。
                //
                //   正确判据：**看事件所属的「文件日期」与 open run 的「开始日期」是否同一天**。
                //   不同天 = 跨文件串扰，必须忽略。
                //   （日志文件名自带日期，TryFileDay 解析，这是最权威的依据 ——
                //     用户原话「每份日志文件名自带日期」。）
                var sourceOffset = GetClock(user).SourceUtcOffset;
                if (TryFileDay(srcFile, out long eventDayMs, sourceOffset) && prev.StartAtMs > 0
                    && !IsInFileDay(prev.StartAtMs, eventDayMs, sourceOffset))
                {
                    // 跨文件串扰：历史文件的事件不得操作今天的窗口（反之亦然）
                    return;
                }
                // 兼容旧判据：同一文件内，事件早于窗口开始也不该关（乱序行）
                if (prev.StartAtMs > 0 && atMs > 0 && atMs < prev.StartAtMs) return;

                bool sameGroup = string.Equals(prev.Group, g, StringComparison.OrdinalIgnoreCase);
                if (sameGroup && atMs > 0 && atMs == prev.StartAtMs) return;
                RecordRouteActivity(user, srcFile, atMs, BgiRouteEvidenceKind.RouteStop, long.MaxValue);
                if (!sameGroup)
                {
                    // 上一窗口是别的组：Interrupted 收尾（不丢 start 事实）
                    // ★ t56：文案改准确 —— 这不是「用户中断」，而是日志里没有上一个组的结束锚点，
                    //   只能用下一个组的开始来推断边界。BGI 在「程序退出/断电/跨天轮转」时不会
                    //   写「执行结束」，所以这种情况无法避免，但至少要让用户看懂原因。
                    CloseRunLocked(prev, "Interrupted",
                        "日志无结束锚点（推断边界：下一个配置组已开始）",
                        atMs, srcFile, backfilled: false);
                }
                else
                {
                    // ★★ t67 修复「负时长 run」的根因（实测 11-23 的 CD采集-全采集）：
                    //
                    //   原逻辑：同组重跑未收尾时**不做任何事**，直接新建 run。
                    //   后果：旧的 open 行永久停在 Running，下次别的组的结束锚点到来时，
                    //   `FindOpenRunAsync(user, g)` 按「用户名+组名」查到它，
                    //   却用**当前事件的时间**当结束时刻 —— 如果当前时间早于该行的 start，
                    //   就得到负时长（实测：00:47:01 开始的 run 被 00:35:51 的结束锚点收尾）。
                    //
                    //   而且 BGI 日志里「未成功完成」不一定有对应的「加载完成」
                    //   （跨天分段时开始锚点在上一个文件里），所以这种配对错位很常见。
                    //
                    //   修法：同组重跑时**显式收尾旧窗口**，用 prev.LastEventMs 作结束时刻
                    //   （它一定是旧窗口内部的时间，绝不可能晚于新 start，从根上杜绝负时长）。
                    //   状态记 Interrupted 而非 Finished —— 因为我们确实没看到它的结束锚点。
                    long prevEnd = prev.LastEventMs > 0 ? prev.LastEventMs : prev.StartAtMs;
                    CloseRunLocked(prev, "Interrupted",
                        "同组重跑未收尾（日志无该次结束锚点，按最后一次事件时刻收尾）",
                        prevEnd, srcFile, backfilled: false);
                }
            }
            long startMs = atMs > 0 ? atMs : NowMs();
            string runId = RunRecordStore.MakeRunId(user, g, startMs);
            var run = new OpenRun
            {
                Account = user,
                Group = g,
                StartAtMs = startMs,
                RunId = runId,
                ScriptCount = n,
                SrcFileStart = BaseName(srcFile),
                LiveSourcePath = srcFile,
                LastEventMs = startMs,
            };
            OpenRuns[user] = run;

            RunRecordStore.AddRun(new RunRecord
            {
                RunId = runId,
                Account = user,
                GroupName = g,
                StartAtMs = startMs,
                State = "Running",
                ScriptCount = n,
                SrcFileStart = BaseName(srcFile),
                StartDay = DayOf(startMs),
            });
        }

        private static void EndGroup(string user, string g, string state, string detail, long atMs, string srcFile)
        {
            if (OpenRuns.TryGetValue(user, out var run) && run != null
                && string.Equals(run.Group, g, StringComparison.OrdinalIgnoreCase))
            {
                // ★★ t75：与 StartGroup 同理 —— 跨文件串扰必须拦住。
                //   回填历史文件（如 11-23）时扫到的结束锚点，绝不能关闭今天的窗口。
                //   判据：事件所属文件日期 vs open run 的开始日期，不同天就忽略。
                var sourceOffset = GetClock(user).SourceUtcOffset;
                if (TryFileDay(srcFile, out long evDay, sourceOffset) && run.StartAtMs > 0
                    && !IsInFileDay(run.StartAtMs, evDay, sourceOffset)) return;
                if (run.StartAtMs > 0 && atMs > 0 && atMs < run.StartAtMs) return;

                RecordRouteActivity(user, srcFile, atMs, BgiRouteEvidenceKind.RouteStop, long.MaxValue);
                CloseRunLocked(run, state, detail, atMs, srcFile, run.FromDb, run.DaySplitSeg);
                OpenRuns.Remove(user);
                return;
            }

            // 内存无窗口时，在同一写队列内查找已记录的开始事件并收尾。
            BackfillClose(user, g, state, detail, atMs, srcFile);
        }

        /// <summary>
        /// 补全已知开始的运行。仅有结束锚点时，原文已经归档，不构造一条运行记录。
        /// </summary>
        private static void BackfillClose(string user, string g, string state, string detail,
            long endMs, string srcFile)
        {
            if (endMs <= 0) return;
            long from = 0, until = 0;
            if (TryFileDay(srcFile, out long fileDay, GetClock(user).SourceUtcOffset))
            {
                from = fileDay;
                until = fileDay + 24L * 60 * 60 * 1000;
            }
            RunRecordStore.CloseMatchingOpenRun(user, g, from, until, new RunClose
            {
                EndAtMs = endMs,
                State = state,
                Detail = detail,
                SrcFileEnd = BaseName(srcFile),
                EndDay = DayOf(endMs),
                IsBackfilled = true,
            });
        }

        /// <summary>关 run：先 Interrupted 关掉仍开着的路线，再投 CloseRun。</summary>
        // Called for an exact, verified guest run on the store's writer. Reuse the normal close
        // path, including its counters. A recovered receipt must not replay live notifications.
        internal static RunRecordStore.IngestBatch? CaptureGuestCompletion(RunRecord row, long end,
            string detail, string checkpoint, bool recovered)
        {
            lock (StateLock)
            {
                LiveState.OpenRuns.TryGetValue(row.Account, out var run);
                if (run?.RunId != row.RunId)
                {
                    if (checkpoint.Length == 0) return null;
                    try { run = JsonSerializer.Deserialize<DurableIngestState>(checkpoint, IngestJson)?.Run; }
                    catch (JsonException) { return null; }
                }
                if (run == null || run.RunId != row.RunId || run.Account != row.Account ||
                    run.StartAtMs != row.StartAtMs || run.Group != row.GroupName) return null;
                using var history = recovered ? EnterBackfillMode() : null;
                var route = run.Route;
                try
                {
                    return RunRecordStore.CaptureIngest(() =>
                    {
                        if (route is { HasFailure: true })
                        {
                            CloseRouteLocked(run, route, "Failed", end, 0);
                            run.Route = null;
                        }
                        CloseRunLocked(run, "Finished", detail, end, run.SrcFileStart, recovered);
                    });
                }
                finally { run.Route = route; }
            }
        }

        internal static void ForgetGuestCompletion(string account, string runId)
        {
            lock (StateLock)
            {
                foreach (var state in new[] { LiveState, HistoryState })
                    if (state.OpenRuns.TryGetValue(account, out var current) && current.RunId == runId)
                        state.OpenRuns.Remove(account);
            }
        }

        private static void CloseRunLocked(OpenRun run, string state, string detail, long endMs,
            string srcFile, bool backfilled, bool daySplit = false)
        {
            // 记录每次关闭的调用来源，用于核对运行记录的结束状态。
            //   用户已多次反馈同一现象，之前靠推断改了 3 次都没改对，这次必须拿到证据。
            try
            {
                var st = new System.Diagnostics.StackTrace(1, false);
                var frames = new List<string>();
                for (int fi = 0; fi < Math.Min(5, st.FrameCount); fi++)
                {
                    var m = st.GetFrame(fi)?.GetMethod();
                    if (m != null) frames.Add(m.DeclaringType?.Name + "." + m.Name);
                }
                string line = "CLOSE  " + run.Group
                    + "  state=" + state
                    + "  start=" + DateTimeOffset.FromUnixTimeMilliseconds(run.StartAtMs).ToLocalTime().ToString("HH:mm:ss")
                    + "  end=" + (endMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(endMs).ToLocalTime().ToString("HH:mm:ss") : "0")
                    + "  by=" + string.Join(" <- ", frames)
                    + "  detail=" + detail;
                ApplicationLog.Write("run-record-close", line);
            }
            catch { }
            long end = endMs > 0 ? endMs : NowMs();
            // ★ t44 兜底：结束时刻早于开始（乱序行残余）→ 夹到开始，明细注明（不产负时长/假跨日）
            if (end < run.StartAtMs)
            {
                end = run.StartAtMs;
                detail = (detail.Length > 0 ? detail + "；" : "") + "结束时刻早于开始（乱序行），已夹齐";
            }
            if (run.Route != null)
            {
                string boundary = state switch
                {
                    "Cancelled" => "配置组已取消，路线缺少结束日志",
                    "Failed" => "配置组执行失败，路线缺少结束日志",
                    "Finished" => "配置组已结束，路线缺少结束日志",
                    _ => detail.Length > 0 ? detail : "配置组中断，路线缺少结束日志",
                };
                string routeState = run.Route.HasFailure && BgiLogParser.IsRequestedInterruption(detail)
                    ? "Failed" : "Interrupted";
                CloseRouteLocked(run, run.Route, routeState, end, 0, routeState == "Interrupted" ? boundary : "");
                run.Route = null;
            }
            RunRecordStore.CloseRun(new RunClose
            {
                RunId = run.RunId,
                EndAtMs = end,
                State = state,
                Detail = detail,
                SrcFileEnd = BaseName(srcFile),
                DaySplit = daySplit,
                PlannedRoutes = run.PlannedRoutes,
                PickUnattributed = run.PickUnattributed,
                RoundIndex = run.RoundIndex,
                RoundTotal = run.RoundTotal,
                RoundHost = run.RoundHost,
                RoundCount = run.RoundSeen,
                DogfoodExp = run.DogfoodExp,
                DogfoodMora = run.DogfoodMora,
                LiveAccount = BackfillMode.Value ? "" : run.Account,
                GroupName = run.Group,
                EndDay = DayOf(end),
                // O5：跨天分段两段都置 1（「参与跨天分段」语义，非纯日历判断）
                IsCrossDay = daySplit || DayOf(run.StartAtMs) != DayOf(end),
                IsBackfilled = backfilled,
                Exp = run.Exp,
                Mora = run.Mora,
                Picks = run.Picks,
            });
        }

        /// <summary>
        /// 锄地「开始第 x/y 条线路」入口：带序号。若上一条 idx < 本条 idx-1，中间序号被跳过 →
        /// B) 未被观察到的路线补 Skipped 行（已失败的窗口保持 Failed 优先）。
        /// </summary>
        private static void StartRouteIdx(string user, string name, string? parentRouteId,
            long atMs, string srcFile, int idx, int total)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;

            // ★★ t76 补漏：StartRouteIdx 的「同名去重 / 跳过推断」两段都在调用
            //   StartRoute（其内部有 IsSameDayAsOpenRun 防护）**之前**执行，且跳过推断
            //   会直接 AddRoute 写库。回填历史文件（如 11-23）时，OpenRuns[user] 里是
            //   今天正在跑的窗口，扫到历史的「开始第 x/y 条线路」锚点会在这里用今天的 run
            //   + 历史 srcFile 生成 #skipped-N 坏行（实测 30 条：ts=今天、src_file=11-23）。
            //   与 AccumPick / StartRoute / AccumReward 同一根因：文件日期是唯一权威。
            if (!IsSameDayAsOpenRun(run, srcFile)) return;

            // ★ 同名去重：「进入路线循环」与「开始第 x/y 条线路」是同一事实的两个锚点（实测成对出现，
            //   相隔约 3 行）。若当前窗口已是同名路线 → 只补 idx，绝不开新窗（否则会自我挤掉、dur=0）。
            if (run.Route != null && string.Equals(run.Route.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                run.Route.Idx = idx;
                run.Route.Total = total;
                run.LastEventMs = Math.Max(run.LastEventMs, atMs);
                return;
            }

            // 跳过推断：上一条有序号且本条 idx 跳过了中间序号 → 中间路线整段无锚点 → Skipped
            if (run.Route != null && run.Route.Idx > 0 && idx > run.Route.Idx + 1
                && run.Route.Total == total)
            {
                long skipStart = run.Route.StartAtMs;
                for (int skipped = run.Route.Idx + 1; skipped < idx; skipped++)
                {
                    string skipId = RunRecordStore.MakeRouteId(run.RunId, "route",
                        "#skipped-" + skipped, skipStart);
                    RunRecordStore.AddRoute(new RouteRecord
                    {
                        RouteId = skipId, RunId = run.RunId, Kind = "route",
                        Name = "(跳过 第" + skipped + "/" + total + "条)",
                        ParentRouteId = parentRouteId,
                        StartAtMs = skipStart, EndAtMs = skipStart, DurMs = 0,
                        State = "Skipped", SrcFile = BaseName(srcFile),
                    });
                }
            }
            StartRoute(user, "route", name, parentRouteId, atMs, srcFile);
            if (OpenRuns.TryGetValue(user, out var run2) && run2?.Route != null)
            {
                run2.Route.Idx = idx;
                run2.Route.Total = total;
            }
        }

        private static void StartRoute(string user, string kind, string name, string? parentRouteId,
            long atMs, string srcFile)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;

            // ★★ t76：跨文件串扰保护 —— 历史文件的路线不能挂到今天的 run 上。
            if (!IsSameDayAsOpenRun(run, srcFile)) return;

            // ★★ t51 问题2 修复：同一次执行的「两种锚点」合并 ★★
            //
            //   实测 A4 日志 10/10 配对（见 docs 报告）：
            //     L2437  [DEBUG] 进入路线循环 count=1 route="07【额外】….json"    ← route 锚点
            //     L2449  → 开始执行地图追踪任务: "07【额外】….json"              ← map 锚点（12 行后）
            //   两者指向**同一个文件、同一次执行**，但 kind 不同 → 原来落库两条，
            //   界面上同一个 .json 出现两行（一行"路线"一行"脚本"）。
            //
            //   为什么原来没合并：ScanEvents 里那段 sameAsOpenRoute 判断是在**扫描期**做的，
            //   而那时 OpenRuns 还停在这批事件之前的状态（route 事件尚未 Apply）→ 永远 false。
            //
            //   现在改在 Apply 期判断：**当前打开的 route 同名且不是纯脚本**
            //   → 视为同一次执行，只做 Touch（刷新 LastEventMs），不新建 record。
            if (run.Route != null
                && string.Equals(run.Route.Name, name, StringComparison.OrdinalIgnoreCase)
                && run.Route.Kind != "script"
                && run.Route.RoundStartedAtMs == run.RoundStartedAtMs
                && kind != "route")          // route 锚点自身仍然开新窗（它是真正的边界）
            {
                run.LastEventMs = Math.Max(run.LastEventMs, atMs);
                return;
            }

            // ★★ 2026-11-26 修复「同一路线入库两条（route_id 只差 1ms）」：
            //   实测 `[DEBUG] 进入路线循环 route="X"` 与紧随其后的 `→ 开始执行地图追踪任务 "X"`
            //   在两个相邻文本块里被解析，lineMs 只差 1ms → 两条都走 route 开窗，
            //   生成两个 route_id（实测 08:33:15.609 / 08:33:15.610），界面同一路线出现两行。
            //   判据：同名 route + 距上次开窗 < 2 秒 = 同一次执行的重复锚点 → 合并（不新建）。
            //   2 秒远小于真实路线的耗时（实测最短也有数十秒），不会误合并真正连跑两次的路线。
            if (run.Route != null
                && string.Equals(run.Route.Kind, kind, StringComparison.OrdinalIgnoreCase)
                && string.Equals(run.Route.Name, name, StringComparison.OrdinalIgnoreCase)
                && run.Route.RoundStartedAtMs == run.RoundStartedAtMs
                && atMs > 0 && run.Route.StartAtMs > 0
                && Math.Abs(atMs - run.Route.StartAtMs) < 2000)
            {
                run.LastEventMs = Math.Max(run.LastEventMs, atMs);
                return;
            }

            // ★ t6 B) 结构性边界挤掉：下一路线/脚本/线路开始而本条未完成 →
            //   影响执行结果的错误 → Failed；否则 Interrupted。end=本条开始后的最近事件时刻
            //   （atMs 之前的 run.LastEventMs，即「上一事件」——推断边界）。
            //   G) 永不因 ERR/拾取/杂项关窗：只有结构性开始锚点走到这里。
            if (run.Route != null)
            {
                string evictState = run.Route.HasFailure ? "Failed" : "Interrupted";
                if (run.Route.Kind is "route" or "cd_line" && atMs >= run.Route.StartAtMs)
                    RunRecordStore.AddRouteEvidence(run.Route.RouteId, atMs, BgiRouteEvidenceKind.RouteStop);

                // ★★ t69 修复（route 层负时长，实测 -1651s / -28047s）：
                //
                //   原算法：evictEnd = min(run.LastEventMs, atMs)
                //   意图是对的（不能晚于新路线的开始），但**漏了下界**。
                //   回填历史日志时 run.LastEventMs 可能远早于 run.Route.StartAtMs
                //   （跨天分段、日志乱序），于是 evictEnd < StartAtMs → 负时长。
                //   实测：start=09:11:06 / end=08:43:35（diff -1651s）；
                //        最严重一条 diff -28047s（7.8 小时）。
                //   虽然有「夹到 0」的防线不至于脏库，但每秒一条 ERROR 日志刷屏，
                //   而且真实时长信息本来就丢了（本该 >0 的被记成 0）。
                //
                //   修法：**下界钳到 StartAtMs**。语义上「这条路线至少持续了 0 秒」，
                //   永远不会算出负数；同时保留 min(LastEventMs, atMs) 的上界语义。
                long evictEnd = atMs;
                if (run.Route.StartAtMs > 0 && run.LastEventMs > 0)
                    evictEnd = Math.Min(run.LastEventMs, atMs);
                if (run.Route.StartAtMs > 0 && evictEnd < run.Route.StartAtMs)
                    evictEnd = run.Route.StartAtMs;   // ★ 下界：绝不早于开始

                CloseRouteLocked(run, run.Route, evictState, evictEnd, 0,
                    evictState == "Interrupted" ? $"路线缺少结束日志，随后开始「{name}」" : "");
                run.Route = null;
            }

            long startMs = atMs > 0 ? atMs : NowMs();
            string routeId = RunRecordStore.MakeRouteId(run.RunId, kind, name, startMs);
            var route = new OpenRoute
            {
                RouteId = routeId,
                RunId = run.RunId,
                Kind = kind,
                Name = name,
                ParentRouteId = parentRouteId,
                StartAtMs = startMs,
                SrcFile = BaseName(srcFile),
                RoundStartedAtMs = run.RoundStartedAtMs,
            };
            run.Route = route;
            run.LastEventMs = Math.Max(run.LastEventMs, startMs);

            RunRecordStore.AddRoute(new RouteRecord
            {
                RouteId = routeId,
                RunId = run.RunId,
                Kind = kind,
                Name = name,
                ParentRouteId = parentRouteId,
                StartAtMs = startMs,
                State = "Running",
                PickCount = 0,
                PickDetail = "{}",
                SrcFile = BaseName(srcFile),
            });
        }

        /// <summary>
        /// 路线/脚本结束。kindHint="script"（带耗时）只关 script 窗口；
        /// kindHint=null 时：name 匹配当前 route 窗口 → 关 route；匹配 script → 关 script。
        /// </summary>
        private static void EndRoute(string user, string name, string? kindHint, long atMs, string srcFile, string durText,
            bool completed = false, string? interruption = null)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run?.Route == null) return;
            var route = run.Route;
            if (!string.Equals(route.Name, name, StringComparison.OrdinalIgnoreCase)) return;

            long end = atMs > 0 ? atMs : NowMs();
            bool unconfirmedRetry = route.TeleportRetryPending && !completed;
            bool requestedInterruption = !string.IsNullOrEmpty(interruption);
            string state = route.HasFailure ? "Failed" : requestedInterruption || unconfirmedRetry ? "Interrupted" : "Finished";
            long dur = ParseDur(durText, route.StartAtMs, end);

            string outcomeDetail = state switch
            {
                "Interrupted" => requestedInterruption ? interruption! : BgiLogParser.UnconfirmedTeleportRetry,
                "Finished" when route.TeleportRetried => route.TeleportRetryPending
                    ? "传送报错后路线已完成" : "传送重试成功，路线已完成",
                _ => "",
            };
            if (route.Kind is "route" or "cd_line" && atMs >= route.StartAtMs && MatchesEvidenceSource(run, srcFile))
                RunRecordStore.AddRouteEvidence(route.RouteId, atMs, state != "Finished" ? BgiRouteEvidenceKind.RouteStop :
                    completed ? BgiRouteEvidenceKind.RouteCompleted : BgiRouteEvidenceKind.TrackingTaskEnded);
            CloseRouteLocked(run, route, state, end, dur, outcomeDetail);
            run.Route = null;
        }


        /// <summary>
        /// ★ t56：历史回填专用 —— 一份历史日志处理完时，强制收尾它的 open run。
        ///
        /// 为什么需要：回填是「按文件推进」的，跨文件时上一个文件里最后一个没有「执行结束」锚点的
        /// 组会永远停在 Running（实测残留 4 条 end=NULL）。实时采集不会遇到这个问题，
        /// 因为 BGI 的下一个锚点会自然关闭它。
        ///
        /// 收尾语义：
        ///   · state = Finished（该文件已经结束，组内没报错就是正常跑完）；
        ///   · end = 该 run 的 LastEventMs（最后一个事件时刻），不伪造更晚的时间；
        ///   · detail 标注「历史回填收尾（日志文件结束，未见结束锚点）」—— 让用户知道这不是真的中断。
        /// </summary>
        public static void CloseOpenForBackfill(string userName, string srcFile, bool isLastFile = false)
        {
            if (string.IsNullOrWhiteSpace(userName)) return;
            lock (StateLock)
            {
                // ★★ t56 修复：**必须同时清掉 PendingSplits**。
                //   跨天拆分会把 run 拆成「前一段(已 close) + 后一段(PendingSplit 待建)」。
                //   回填处理到下一个文件时，后一段的 PendingSplit 如果没被消费，
                //   就会永远挂在那里 —— 表现为「今天的组正在跑，但库里没有 Running 记录」
                //   （实测 11-26 CD采集-全采集 只有 Interrupted 的前半段，后半段凭空消失）。
                //
                //   回填语义：历史文件处理完，如果**后面还有文件**，它的 PendingSplit 不该延到未来
                //   （下一个文件会有自己的 OnFileChanged）。清掉即可（不丢已 close 的前段）。
                //   ★ 但**最后一份**（今天那份）不能清 —— 那正是「正在运行」的组，要留给实时 Pump 消费。
                if (!isLastFile) PendingSplits.Remove(userName);

                if (!OpenRuns.TryGetValue(userName, out var run) || run == null) return;

                // ★★ t75：回填收尾同样要跨文件判定 ——
                //   处理 11-23 的文件时绝不能把今天正在跑的窗口收尾。
                long bfDay = TryFileDay(srcFile, out long bfd) ? bfd : 0;
                long runDay = run.StartAtMs > 0
                    ? new DateTimeOffset(DateTime.SpecifyKind(
                        DateTimeOffset.FromUnixTimeMilliseconds(run.StartAtMs).LocalDateTime.Date,
                        DateTimeKind.Local)).ToUnixTimeMilliseconds()
                    : 0;
                if (bfDay > 0 && runDay > 0 && bfDay != runDay) return;

                long end = run.LastEventMs > 0 ? run.LastEventMs : NowMs();
                // 先关 route（如有），再关 run
                if (run.Route != null)
                {
                    long rEnd = Math.Max(end, run.Route.StartAtMs);
                    CloseRouteLocked(run, run.Route, "Finished", rEnd, 0);
                    run.Route = null;
                }
                CloseRunLocked(run, "Finished", "历史回填收尾（日志文件结束，未见结束锚点）",
                    end, srcFile, backfilled: false);
                OpenRuns.Remove(userName);
            }
        }

        private static void CloseRouteLocked(OpenRun run, OpenRoute route, string state, long endMs, long durMs,
            string outcomeDetail = "")
        {
            // ★★ t69 兜底：**所有**关路线的路径都在这里收口，
            //   所以在这里做最后一道下界钳制 —— 哪怕上游算错了，也绝不写负时长。
            //   （上游 StartRoute 的挤掉逻辑已单独修，这里是防御性的第二层。）
            if (route.StartAtMs > 0 && endMs < route.StartAtMs) endMs = route.StartAtMs;
            if (route.AbandonReason.Length > 0)
            {
                state = "Failed";
                outcomeDetail = route.AbandonReason;
            }
            RunRecordStore.CloseRoute(new RouteClose
            {
                RouteId = route.RouteId,
                EndAtMs = endMs,
                DurMs = durMs > 0 ? durMs : Math.Max(0, endMs - route.StartAtMs),
                State = state,
                OutcomeDetail = outcomeDetail,
                PickCount = route.PickCount,
                PickDetail = SerializePicks(route.PickDetail),
                Picked = route.Picked,
                Skipped = route.Skipped,
                NoTarget = route.NoTarget,
            });
        }

        /// <summary>「18分20.948秒」/「0分1.431秒」→ 毫秒；解析失败用 end-start。</summary>
        private static long ParseDur(string durText, long startMs, long endMs)
        {
            if (!string.IsNullOrEmpty(durText))
            {
                var m = Regex.Match(durText, @"(?:(?<h>\d+)时)?(?:(?<m>\d+)分)?(?<s>[\d.]+)秒");
                if (m.Success)
                {
                    int h = ParseGroup(m, "h"), mi = ParseGroup(m, "m");
                    if (double.TryParse(m.Groups["s"].Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double s))
                    {
                        return (long)((h * 3600 + mi * 60 + s) * 1000);
                    }
                }
            }
            return Math.Max(0, endMs - startMs);
        }

        private static int ParseGroup(Match m, string name)
            => m.Groups[name].Success && int.TryParse(m.Groups[name].Value, out int v) ? v : 0;


        /// <summary>
        /// ★★ t76：判断「事件所属文件」与「当前 open run 的开始日期」是否同一天。
        ///
        /// 为什么需要：回填历史日志时，OpenRuns[user] 里是**今天**正在跑的窗口，
        /// 而 PumpBackfill 喂进来的是 11-22/11-23/11-24 等历史文件的事件。
        /// 如果不加隔离，历史文件的 route / pick / 收益会全部记到今天的 run 上 ——
        /// 实测「联机锄地-混合精英」一条 run 被塞进 4 天的数据：
        ///   route 3421 条（11-22:1004 + 11-23:1140 + 11-24:1213 + 11-26:64）
        ///   pick_event 42648 条（11-22:24906 + 11-23:8251 + 11-24:9206 + 11-26:287）
        ///   picks 12008（实际今天只有 1）
        ///
        /// 用户原则：「数据中心应该记录最真实最可靠的结果」。
        /// 串台比缺失更糟 —— 缺失能看出来，串台看不出来。
        ///
        /// ★ 判据用**日志文件名自带的日期**（TryFileDay），这是最权威的依据。
        /// </summary>
        private static bool IsSameDayAsOpenRun(OpenRun run, string srcFile)
        {
            try
            {
                if (run == null || run.StartAtMs <= 0) return true;   // 无基线时不拦（保持旧行为）
                var sourceOffset = GetClock(run.Account).SourceUtcOffset;
                if (!TryFileDay(srcFile, out long fileDay, sourceOffset)) return true;  // 解析不出日期时不拦
                return IsInFileDay(run.StartAtMs, fileDay, sourceOffset);
            }
            catch { return true; }
        }

        /// <summary>
        /// t6 三类拾取：kind=picked/no_target/skipped。
        /// picked 计 run.Picks 与 route.PickCount（语义不变）；no_target/skipped 只进三分类计数与
        /// pick_event 投影（不进 Picks——「拾取次数」语义保持命中口径）。F) 不按路线类型筛选，
        /// 有 route 打开就计入（含激活CD 线路），不论 kind。M) 行序号+偏移入自然键。
        /// </summary>
        private static void AccumPick(string user, string item, long atMs, string kind,
            long lineStart, int matchOffset, string srcFile, long chunkOffset)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null)
            {
                // H)：无 run 窗口（组外拾取，如自动拾取循环期间）→ 孤儿计数，不静默吞掉
                lock (StateLock)
                {
                    if (!OrphanPicks.TryGetValue(user, out var c)) { c = new int[3]; OrphanPicks[user] = c; }
                    c[kind == "picked" ? 0 : kind == "skipped" ? 1 : 2]++;
                }
                return;
            }

            // ★★ t76：**跨文件串扰保护** —— 历史文件（11-22 等）的拾取绝不能记到今天的 run 上。
            //   实测：这条保护缺失导致「联机锄地-混合精英」一天就记了 12008 次拾取
            //   （实际只有 1 次），route 3421 条横跨 4 天。
            //   不记入 OrphanPicks 也不算丢弃 —— 历史那天的 run 会在回填自己那天时重建。
            if (!IsSameDayAsOpenRun(run, srcFile)) return;

            run.LastEventMs = Math.Max(run.LastEventMs, atMs);

            string? routeId = null;
            if (run.Route != null)
            {
                routeId = run.Route.RouteId;
                switch (kind)
                {
                    case "picked":
                        run.Route.Picked++;
                        run.Route.PickCount++;                     // K) pick_count=picked 语义不变
                        run.Route.PickDetail.TryGetValue(item, out int c);
                        run.Route.PickDetail[item] = c + 1;
                        break;
                    case "skipped": run.Route.Skipped++; break;
                    case "no_target": run.Route.NoTarget++; break;
                }
                run.DirtyRoute = true;
            }
            switch (kind)
            {
                case "picked":
                    run.Picked++;
                    run.Picks++;                                    // H) run.picks=picked 口径
                    run.DirtyRun = true;
                    break;
                case "skipped": run.Skipped++; break;
                case "no_target": run.NoTarget++; break;
            }

            // N) pick_event 结构化投影（幂等：run+ts+line+off+kind 唯一索引）
            RunRecordStore.AddPickEvent(new PickEvent
            {
                RunId = run.RunId,
                RouteId = routeId,
                Kind = kind,
                Item = item,          // J) 原话照抄（no_target 空串）
                TsMs = atMs,
                LineNo = lineStart,   // M) 行序号（chunk 内偏移）
                LineOffset = matchOffset,
                SrcFile = BaseName(srcFile),
                ChunkOffset = chunkOffset,   // t35：跨 chunk 去重维度（与 raw_event 同语义）
            });
        }

        private static void AccumReward(string user, long exp, long mora, long atMs, string srcFile = "")
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            // ★★ t76：跨文件串扰保护 —— 历史文件的收益不能记到今天的 run 上。
            if (srcFile.Length > 0 && !IsSameDayAsOpenRun(run, srcFile)) return;
            run.Exp += exp;
            run.Mora += mora;
            run.LastEventMs = Math.Max(run.LastEventMs, atMs);
            run.DirtyRun = true;
        }

        /// <summary>路径组头/开始遍历：刷新续跑时间基线（跨天连续性判定用）。</summary>
        private static void TouchRun(string user, long atMs)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            run.LastEventMs = Math.Max(run.LastEventMs, atMs);
        }

        /// <summary>
        /// ★ 轮次（2026-11-26）：`[第 N/M 轮 房主名]` / `[多世界] 第 N/M 轮，房主: "X"`。
        /// 用户要求：有轮次记轮次，无轮次只记配置组启动次数；一次启动内多轮仍算「1 次运行」。
        /// 同一 run 内 N 会递增（1,2,3,4），取最新值写入 round_index，RoundSeen 记最大轮号。
        /// </summary>
        private static void TouchRound(string user, int idx, int total, string host, string srcFile, long atMs)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            // 跨文件串扰保护：历史文件的轮次不能改写今天 run 的轮次。
            if (!MatchesEvidenceSource(run, srcFile)) return;
            if (idx <= 0) return;
            if (atMs > 0 && (run.RoundIndex != idx || run.RoundStartedAtMs == 0))
            {
                if (run.RoundIndex > 0 && run.RoundIndex != idx)
                    RecordRouteActivity(user, srcFile, atMs, BgiRouteEvidenceKind.RouteStop, long.MaxValue);
                else if (run.Route is { Kind: "route" or "cd_line" } route)
                {
                    route.RoundStartedAtMs = atMs;
                    if (route.TrackingObserved) RunRecordStore.AddRouteEvidence(route.RouteId, atMs, BgiRouteEvidenceKind.RoundStart);
                }
                run.RoundStartedAtMs = atMs;
            }
            run.RoundIndex = idx;
            if (total > 0) run.RoundTotal = total;
            if (host.Length > 0) run.RoundHost = host;
            if (idx > run.RoundSeen) run.RoundSeen = idx;
            run.DirtyRun = true;
        }

        /// <summary>
        /// ★ 狗粮收益（2026-11-26）：`分解可获得经验: N` / `X收益：经验 …，摩拉 N`。
        /// ★ 用户明确：只记**第二次**（=最后一次）的收益 —— 第一次是开跑前清空背包，
        ///   分解出来的是背包容量不是本轮收益（实测 35 万 vs 6 万）。
        ///   实现上就是「后写覆盖前写」，天然取最后一次，不需要判断次数。
        /// ★ 不写死组名：哪个组在跑就记到哪个组（用户：别人组名可能不一样）。
        /// </summary>
        private static void AccumDogfoodGain(string user, long exp, long mora, string srcFile)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            // 跨文件串扰保护：历史文件的收益不能记到今天的 run 上。
            if (!IsSameDayAsOpenRun(run, srcFile)) return;
            if (exp > 0) run.DogfoodExp = exp;      // 覆盖 = 取最后一次
            if (mora > 0) run.DogfoodMora = mora;   // 覆盖 = 取最后一次
            run.DirtyRun = true;
        }

        /// <summary>C) 计划对账：数量型锚点（共加载 N 条路线等）落到 run.planned_routes（取最大值）。</summary>
        private static void SetPlannedRoutes(string user, int n, string srcFile = "")
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            // ★★ t76 补漏：历史文件的「共加载 N 条路线」不能改写今天 run 的计划数。
            if (srcFile.Length > 0 && !IsSameDayAsOpenRun(run, srcFile)) return;
            if (n > run.PlannedRoutes) run.PlannedRoutes = n;
        }

        private static void SetRouteOutcome(string user, string srcFile, string name, string abandonReason)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run.Route is not { } route
                || !IsSameDayAsOpenRun(run, srcFile)
                || (name.Length > 0 && !string.Equals(name, route.Name, StringComparison.OrdinalIgnoreCase))) return;
            if (abandonReason.Length > 0) route.AbandonReason = abandonReason;
            else route.TeleportRetryPending = false;
        }

        /// <summary>[ERR] 块结算 → ErrorRecord（归到当前路线/脚本，无则 route_id=NULL）。</summary>
        private static void EmitError(string user, long ts, string exceptionType, string message,
            string detail, string source, string srcFile, bool teaBag)
        {
            string runId = "";
            string? routeId = null;
            bool report = !BackfillMode.Value;
            string? strategy = BgiLogParser.CombatStrategyCause(message, detail, out bool direct);
            lock (StateLock)
            {
                if (OpenRuns.TryGetValue(user, out var run) && run != null)
                {
                    // ★★ t76 补漏：ERR 块结算同样要跨文件隔离 —— 历史文件的错误不能挂到
                    //   今天的 run 上（反之亦然）。实测 err 表 18 条坏行：回填历史文件时
                    //   用今天的 run 记了历史的错误。与 AccumPick / StartRoute / AccumReward
                    //   同一根因：文件日期是唯一权威。
                    if (!IsSameDayAsOpenRun(run, srcFile)) return;
                    runId = run.RunId;
                    var errors = GetErrAccum(user);
                    if (BgiLogParser.IsCoopProhibition(message)) errors.LastCoopProhibition = (runId, srcFile, ts);
                    else if (BgiLogParser.IsCoopProhibitionException(message) && errors.LastCoopProhibition is { } prohibition &&
                        prohibition.RunId == runId && string.Equals(prohibition.File, srcFile, StringComparison.OrdinalIgnoreCase) &&
                        ts >= prohibition.Time && ts - prohibition.Time <= 2_000) return;
                    run.LastEventMs = Math.Max(run.LastEventMs, ts);
                    if (run.Route != null)
                    {
                        if (BgiLogParser.IsTeleportRetry(message))
                        {
                            run.Route.TeleportRetried = true;
                            run.Route.TeleportRetryPending = true;
                        }
                        else if (!BgiLogParser.IsMissingRequiredRole(message)) run.Route.HasFailure = true;
                        routeId = run.Route.RouteId;
                    }
                }
                var recent = CurrentState.RecentCombatStrategyErrors;
                if (report && recent.TryGetValue(user, out var previous)
                    && previous.RunId == runId && (previous.RouteId == routeId || routeId == null)
                    && string.Equals(previous.File, srcFile, StringComparison.OrdinalIgnoreCase)
                    && ts >= previous.Ts && ts - previous.Ts <= 2_000)
                {
                    if (strategy != null && previous.Direct != direct
                        && (strategy.Length == 0 || previous.Cause.Length == 0 || strategy == previous.Cause))
                        report = false;
                    else if (message.StartsWith("路线未正常完成", StringComparison.Ordinal)
                             && message.Contains("不记录运行数据", StringComparison.Ordinal))
                        report = false;
                }
                if (report && strategy != null) recent[user] = (runId, routeId, srcFile, ts, strategy, direct);
            }
            if (runId.Length == 0)
            {
                // 无运行区间时，原文仍存于 raw_event。
                if (report && (teaBag || strategy != null))
                    RunRecordStore.NotifyUnscopedFeedbackError(user, BaseName(srcFile), ts, message, detail,
                        teaBag ? BgiLogParser.TeaBagErrorFeedbackKind : BgiLogParser.CombatStrategyErrorKind);
                return;
            }

            // 异常类型在 Apply 时从完整 detail（含合并栈）提取，闭包参数只是初值
            string finalType = ExtractExceptionType(detail);
            if (finalType.Length == 0) finalType = exceptionType;

            RunRecordStore.AddError(new ErrorRecord
            {
                Account = user,
                RunId = runId,
                RouteId = routeId,
                TsMs = ts,
                Level = "ERR",
                ExceptionType = finalType,
                Message = message,
                AutomaticFeedbackKind = teaBag ? BgiLogParser.TeaBagErrorFeedbackKind : "",
                Detail = detail,
                Source = source,
                SrcFile = BaseName(srcFile),
            }, live: report);
        }

        private static string SerializePicks(Dictionary<string, int> picks)
        {
            if (picks.Count == 0) return "{}";
            var sb = new StringBuilder(64 * picks.Count + 2).Append('{');
            bool first = true;
            foreach (var kv in picks)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key.Replace("\\", "\\\\").Replace("\"", "\\\""))
                  .Append("\":").Append(kv.Value.ToString(CultureInfo.InvariantCulture));
            }
            return sb.Append('}').ToString();
        }

        private static string BaseName(string path)
            => string.IsNullOrWhiteSpace(path) ? "" : System.IO.Path.GetFileName(path);

        private static long NowMs() => (long)DateTime.UtcNow.Subtract(UnixEpoch).TotalMilliseconds;

        private static long clockLastMs(string user)
        {
            return Clocks.TryGetValue(user, out var c) ? c.LastMs : 0;
        }

        /// <summary>
        /// H) 拾取守恒：sum(已收路线.picked) + 当前路线.picked + run级(无路线时) == run.Picks。
        /// 由于路线行是流式 upsert（CloseRoute 时带最终计数），这里对**当前 open run** 做逐次校验：
        /// run.Picked（累计含路线期+无路线期）与 run.Picks 应相等（两者都只由 picked 事件驱动）。
        /// 不等 → PickUnattributed 记差异（防未来改动破坏守恒），写入 detail 由 CloseRun 落库。
        /// </summary>
        private static void CheckPickConservation(string user)
        {
            if (!OpenRuns.TryGetValue(user, out var run) || run == null) return;
            int expected = run.Picks;
            int actual = run.Picked;
            if (expected != actual)
            {
                run.PickUnattributed = Math.Abs(expected - actual);
            }
        }

        /// <summary>测试/诊断用：清空内存窗口（不碰 DB）。</summary>
        internal static void ResetForTest()
        {
            lock (StateLock)
            {
                LiveState.Clear();
                HistoryState.Clear();
                RawChunkSequences.Clear();
                RawByteOffsets.Clear();
                SpanStates.Clear();
            }
        }

        internal static void ResetAccountSource(string account)
        {
            if (account.Length == 0) return;
            lock (StateLock)
            {
                foreach (var state in new[] { LiveState, HistoryState })
                {
                    state.PendingSplits.Remove(account);
                    state.OpenRuns.Remove(account);
                    state.FirstLineTs.Remove(account);
                    state.OrphanPicks.Remove(account);
                    state.Clocks.Remove(account);
                    state.ErrBlocks.Remove(account);
                    state.RestoredIngestAccounts.Remove(account);
                    state.RecentCombatStrategyErrors.Remove(account);
                }
                if (SpanStates.Remove(account)) CloseSpanOpen(account, NowMs());
            }
        }

        // ── t6 硬要求四：BGI 状态时段（三态，只在切换时开/闭段）────────────
        //
        //  P) running=有产出（不额外记段）；idle=无产出但进程活；not_running=无产出且进程不在。
        //     静默 ≥60s 判 idle（IdleSilenceMs 常量+注释）。
        //  Q) 判活由调用方注入（复用 BgiLogCenter.Entry.BgiPid + Process.GetProcessById 的既有低成本
        //     判活，同账号 ≥30s 节流在调用方 LastAliveCheck 完成——本类不枚举进程，绝不 Process.GetProcesses）。
        //  R) 只在状态切换时开/闭段（open 行模型）；跨天 23:00→次日01:00 的 idle 只落 1 条。
        //  S) 未绑定不产段（无 Feed 事件 → 本方法不会被调）；程序退出由 ShutdownSpans() 收段。
        //  T) dur 由写线程算（CloseStateSpan MAX(0,end-start)）；进行中段 EndAtMs=NULL 可现算。

        /// <summary>
        /// 状态观测入口（Feed 每次调用，另可由宿主在判活时调用）。
        /// tsMs=本次事件时刻（≤0 表示仅判活不推进时钟）；alive=null 表示本次不判活只推进时钟。
        /// </summary>
        internal static void ObserveBgiState(string user, long tsMs, bool? alive, string srcFile)
        {
            if (string.IsNullOrWhiteSpace(user)) return;
            lock (StateLock)
            {
                var st = GetSpanState(user);
                long nowMs = NowMs();
                if (tsMs > 0)
                {
                    // ★ 只有真实事件才推进「最近 Feed 墙钟」（判静默基准）——
                    //   判活专用调用（tsMs=0）不刷新它，否则永不静默。
                    st.LastFeedWallMs = Math.Max(st.LastFeedWallMs, nowMs);
                    st.LastEventMs = Math.Max(st.LastEventMs, tsMs);
                    // 有产出 = running：若当前不是 running → 切换（先闭旧段再开新段）
                    if (st.Current != "running")
                    {
                        CloseSpanOpen(user, tsMs);
                        st.Current = "running";
                        RunRecordStore.AddStateSpan(new StateSpan
                        {
                            Account = user, State = "running", StartAtMs = tsMs, SrcFile = BaseName(srcFile),
                        });
                    }
                }
                if (alive.HasValue) st.Alive = alive.Value;

                // 静默 ≥60s → idle/not_running。★ 用墙钟（LastFeedWallMs）而非日志时钟：
                //   回放/重扫时日志时钟可能是昨天，直接比会把刚 running 的段立刻判静默。
                bool silent = st.LastFeedWallMs > 0 && nowMs - st.LastFeedWallMs >= IdleSilenceMs;
                if (silent && st.Current == "running")
                {
                    string next = st.Alive ? "idle" : "not_running";
                    CloseSpanOpen(user, nowMs);
                    st.Current = next;
                    RunRecordStore.AddStateSpan(new StateSpan
                    {
                        Account = user, State = next, StartAtMs = nowMs, SrcFile = BaseName(srcFile),
                    });
                }
                else if (!st.Alive && st.Current == "idle")
                {
                    // idle 期间进程消失 → 切 not_running
                    CloseSpanOpen(user, nowMs);
                    st.Current = "not_running";
                    RunRecordStore.AddStateSpan(new StateSpan
                    {
                        Account = user, State = "not_running", StartAtMs = nowMs, SrcFile = BaseName(srcFile),
                    });
                }
            }
        }

        /// <summary>
        /// t10 重启语义：从 DB 读回该账号最后一条 end 为 NULL 的段继续沿用
        /// （不凭空开新段；若无则按「无进行中段」初始化——首次事件/判活会开新段）。
        /// </summary>
        internal static async Task EnsureSpanBootAsync(CancellationToken ct = default)
        {
            try
            {
                var accounts = await RunRecordStore.LoadOpenSpanAccountsAsync(ct).ConfigureAwait(false);
                lock (StateLock)
                {
                    foreach (var (account, state) in accounts)
                    {
                        var st = GetSpanState(account);
                        // 沿用：Current=旧段状态，墙钟基线=0（首个事件重建）
                        st.Current = state;
                        st.LastFeedWallMs = 0;
                    }
                }
            }
            catch { /* 启动补全失败不阻塞；首次事件会重开段 */ }
        }

        /// <summary>程序退出：关闭所有进行中的段（S）。</summary>
        internal static void ShutdownSpans()
        {
            lock (StateLock)
            {
                long now = NowMs();
                foreach (var user in SpanStates.Keys) CloseSpanOpen(user, now);
            }
        }

        private static SpanState GetSpanState(string user)
        {
            if (!SpanStates.TryGetValue(user, out var st))
            {
                st = new SpanState();
                SpanStates[user] = st;
            }
            return st;
        }

        private static void CloseSpanOpen(string user, long endMs)
            => RunRecordStore.CloseStateSpan(user, endMs);
    }
}
