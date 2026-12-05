using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Services
{
    /// <summary>
    /// 连接后延迟回收工作集（T12，降常驻内存）。
    ///
    /// ★ 背景（HANDOFF 4.2）：Broker 服务 61 MB + agent 47 MB × 2 常驻；
    ///   全仓此前 0 处 EmptyWorkingSet。内存大头是投送/连接路径刚写热的页，
    ///   静置后大多数已可换出。
    ///
    /// ★ 机制（借鉴 WorkingSetTrimScheduler 的思想）：
    ///   1) **延迟 10 秒**：RequestTrim() 只把「最后请求时间」前移；TickHub 节拍到点
    ///      检查 now - last ≥ 10s 才真正回收。连接瞬间回收会把刚写热的页立刻赶走，
    ///      下一次操作重新缺页、卡顿——所以必须等静置。
    ///   2) **任务执行中跳过，但仍更新时间戳**：自动化任务运行期间（BeginTask 计数 > 0）
    ///      不回收，只把静置计时重新推满（任务结束后的 10 秒才是真静置）。
    ///      否则空闲巡检每轮都会重试回收、日志刷满。
    ///   3) **走 TickHub.RegisterBackground，零新建 DispatcherTimer**（AGENTS.md 性能
    ///      约束 1）。1 秒节拍上的回调只做一次 volatile long 比较（纳秒级），
    ///      无挂起请求时直接 return——不是往 UI 线程插队的轮询。
    ///   4) **幂等**：重复 RequestTrim 只前移时间戳，不叠加订阅、不重复回收；
    ///      回收完成后清 _pending，直到下一次请求才可能再回收。
    ///
    /// 回收目标为桌面宿主；已连接代理与 Broker 保持工作集待命。
    ///
    /// ★ 开关（出问题能立刻停）：
    ///   · 配置 Settings.WorkingSetTrimEnabled（默认 true）；
    ///   · 环境变量 SOULLINK_TRIM_DISABLED=1 硬关（不落盘即可停，优先级最高）。
    /// </summary>
    public static class WorkingSetTrim
    {
        // ── P/Invoke ────────────────────────────────────────────────────
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();


        // ★ EmptyWorkingSet 的导出在 psapi.dll（kernel32 只有 K32 前缀版）。
        //   实测（2026-11-24 probe）：kernel32 导入会抛 EntryPointNotFoundException
        //   被吞掉 → 回收从未真正执行。psapi.dll 的经典导出在所有受支持系统上存在。
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);


        // ── 参数 ────────────────────────────────────────────────────────
        /// <summary>静置时长（秒）：最后一次连接动作后等这么久才回收。</summary>
        public const int IdleDelaySeconds = 10;

        /// <summary>TickHub 节拍粒度（秒）。回调只做时间戳比较，纳秒级。</summary>
        private const int TickSeconds = 1;

        // ── 状态（全部无锁：Interlocked / volatile）─────────────────────
        /// <summary>是否有挂起的回收请求（0=无 1=有）。</summary>
        private static int _pending;

        /// <summary>最后请求时间（UTC Ticks）。RequestTrim 前移；任务执行中也前移。</summary>
        private static long _lastRequestUtcTicks;

        /// <summary>正在执行的自动化任务计数（>0 = 忙，跳过回收但推进时间戳）。</summary>
        private static int _tasksRunning;

        /// <summary>TickHub 订阅句柄（只挂一次）。</summary>
        private static IDisposable? _tickSub;

        /// <summary>上次实际回收时间（防重复回收 + 诊断）。</summary>
        private static long _lastTrimUtcTicks;
        private static long _deferredUntil;

        /// <summary>硬开关：环境变量 SOULLINK_TRIM_DISABLED=1 时全程不动作。</summary>
        private static bool EnvDisabled =>
            string.Equals(Environment.GetEnvironmentVariable("SOULLINK_TRIM_DISABLED"), "1", StringComparison.OrdinalIgnoreCase);

        /// <summary>总开关：环境变量硬关 > 配置开关。读配置失败按「关」处理（保守）。</summary>
        private static bool Enabled
        {
            get
            {
                if (EnvDisabled) return false;
                try { return App.Config?.Settings?.WorkingSetTrimEnabled == true; }
                catch { return false; }
            }
        }

        // ── 公开 API ────────────────────────────────────────────────────

        /// <summary>
        /// 请求一次延迟回收（幂等）：连接成功 / 自动化任务启动时调用。
        /// 只前移静置计时起点，不立即回收；10 秒静置后由 TickHub 节拍执行。
        /// 重复调用不叠加订阅、不重复回收（_pending 只置一次，时间戳前移即可）。
        /// </summary>
        public static void RequestTrim(string reason)
        {
            if (!Enabled) return;
            Interlocked.Exchange(ref _lastRequestUtcTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref _pending, 1, 0) == 0)
                EnsureTickSubscribed();
        }

        internal static void DeferFor(TimeSpan duration)
        {
            long until = Environment.TickCount64 + (long)duration.TotalMilliseconds;
            long previous = Interlocked.Read(ref _deferredUntil);
            while (until > previous)
            {
                long observed = Interlocked.CompareExchange(ref _deferredUntil, until, previous);
                if (observed == previous) return;
                previous = observed;
            }
        }

        /// <summary>自动化任务开始：忙计数 +1，并把静置计时推满（任务中不回收）。</summary>
        public static void BeginTask()
        {
            Interlocked.Increment(ref _tasksRunning);
            Interlocked.Exchange(ref _lastRequestUtcTicks, DateTime.UtcNow.Ticks);
        }

        /// <summary>自动化任务结束：忙计数 -1（归零后从当前时刻重新计 10 秒静置）。</summary>
        public static void EndTask()
        {
            Interlocked.Decrement(ref _tasksRunning);
        }

        // ── 内部 ────────────────────────────────────────────────────────

        private static void EnsureTickSubscribed()
        {
            if (_tickSub != null) return;
            lock (typeof(WorkingSetTrim))
            {
                if (_tickSub != null) return;
                try
                {
                    _tickSub = TickHub.RegisterBackground("WorkingSetTrim", TickSeconds, OnTick);
                }
                catch (Exception ex)
                {
                    // 订阅失败：清 pending，宁可不做也不抛。
                    Interlocked.Exchange(ref _pending, 0);
                    try { LogBus.Warn("工作集回收订阅失败", ex.Message); } catch { }
                }
            }
        }

        /// <summary>
        /// TickHub 后台节拍：无挂起请求时纳秒级返回；有请求但未静置够 10 秒也直接返回。
        /// 忙碌时**更新时间戳**（保证任务结束后重新计满 10 秒），不回收。
        /// </summary>
        private static void OnTick()
        {
            try
            {
                if (Interlocked.CompareExchange(ref _pending, 0, 0) == 0) return;   // 无请求
                if (Environment.TickCount64 < Interlocked.Read(ref _deferredUntil)) return;

                long last = Interlocked.Read(ref _lastRequestUtcTicks);
                DateTime lastAt = new DateTime(last, DateTimeKind.Utc);
                double idle = (DateTime.UtcNow - lastAt).TotalSeconds;
                if (idle < IdleDelaySeconds) return;   // 还没静置够

                // ★ 任务执行中：跳过回收，但把时间戳推到现在——
                //   否则任务期间的每一拍都会重试（到点又判失败），日志/行为每轮刷一遍。
                if (Interlocked.CompareExchange(ref _tasksRunning, 0, 0) > 0)
                {
                    Interlocked.Exchange(ref _lastRequestUtcTicks, DateTime.UtcNow.Ticks);
                    return;
                }

                // 到点：执行回收（挂起标志先清，成功与否都算本轮完成——幂等）。
                Interlocked.Exchange(ref _pending, 0);
                Interlocked.Exchange(ref _lastTrimUtcTicks, DateTime.UtcNow.Ticks);
                TrimCore();
            }
            catch { /* 回收失败不影响下一轮 */ }
        }

        /// <summary>仅整理当前桌面宿主的工作集。会话代理和服务持续待命。</summary>
        private static void TrimCore()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                long before = process.WorkingSet64;
                if (!EmptyWorkingSet(GetCurrentProcess())) return;
                process.Refresh();
                long after = process.WorkingSet64;
                if (after < before)
                    LogBus.Info("工作集回收完成", $"本进程 {before / 1048576} MB → {after / 1048576} MB · 静置 {IdleDelaySeconds}s 后执行");
            }
            catch { }
        }

        /// <summary>诊断：距下一次回收还差多少秒（测试用；无请求返回 -1）。</summary>
        public static int SecondsUntilTrim()
        {
            if (Interlocked.CompareExchange(ref _pending, 0, 0) == 0) return -1;
            long last = Interlocked.Read(ref _lastRequestUtcTicks);
            double idle = (DateTime.UtcNow - new DateTime(last, DateTimeKind.Utc)).TotalSeconds;
            int remain = IdleDelaySeconds - (int)idle;
            if (Interlocked.CompareExchange(ref _tasksRunning, 0, 0) > 0) return IdleDelaySeconds;
            return remain;
        }

        /// <summary>诊断：上次实际回收的 UTC 时间（从未回收返回 MinValue）。</summary>
        public static DateTime LastTrimUtc =>
            _lastTrimUtcTicks == 0 ? DateTime.MinValue : new DateTime(_lastTrimUtcTicks, DateTimeKind.Utc);
    }
}
