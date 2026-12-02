using System;
using System.Collections.Generic;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>
    /// 在设定窗口内匹配新日志。同一扫描的日志合并为一次触发，已扫描部分不再重复使用。
    /// </summary>
    public static class LogLatch
    {
        /// <summary>
        /// 扫描该账号从游标开始的**新增**日志行，把匹配的记入待处理事件表。
        /// 返回当前触点是否「有条件满足待执行」。
        ///
        /// ★ 只读预览：caller 传入 <paramref name="mutable"/> = false 时，不推进游标、不写事件，
        ///   只根据「已锁存事件 + 尾窗新行命中」返回实时电平。
        /// </summary>
        public static bool Scan(AutomationFlow flow, FlowNode contact,
            IReadOnlyList<LogLineRef> tail, long tailSeq, DateTime now, bool mutable)
            => Scan(flow, contact, tail, tailSeq, now, mutable, source: null);

        internal static bool Scan(AutomationFlow flow, FlowNode contact, IReadOnlyList<LogLineRef> tail,
            long tailSeq, DateTime now, bool mutable, FlowLogSource? source)
        {
            if (flow == null || contact == null) return false;
            tail ??= Array.Empty<LogLineRef>();

            var cutoff = now.AddSeconds(-Math.Max(1, contact.GetInt("withinSeconds", 10)));
            bool Fresh(DateTime at) => at >= cutoff && at <= now;
            flow.LogTriggers.TryGetValue(contact.Id, out var state);
            if (mutable && (state == null || state.Source != source || tailSeq < state.Cursor))
            {
                // 开始监听或数据中心更换日志流时，从当前末尾开始，避免重放旧事件。
                flow.LogTriggers[contact.Id] = new LogTriggerState { Cursor = tailSeq, Source = source };
                return false;
            }

            long cursor = state?.Cursor ?? 0;
            long inspected = tailSeq;
            LogLineRef? hit = null;
            if (cursor != tailSeq)
            {
                string pattern = contact.Get("pattern"), level = contact.Get("level");
                bool isRegex = contact.GetBool("isRegex", false);
                foreach (var line in tail)
                {
                    if (line.Seq <= cursor) continue;
                    if (line.At > now) { inspected = line.Seq - 1; break; }
                    if (!Fresh(line.At) || !PlcLogMatcher.MatchText(line.Text, pattern, isRegex, level)) continue;
                    if (!hit.HasValue || line.At >= hit.Value.At) hit = line;
                }
            }

            if (state == null) return hit.HasValue;
            if (!mutable) return hit.HasValue || state.Events.Exists(e => Fresh(e.At));
            state.Cursor = inspected;
            state.Events.RemoveAll(e => !Fresh(e.At));
            if (hit is { } matched && (state.Events.Count == 0 || matched.At >= state.Events[0].At))
            {
                state.Events.Clear();
                state.Events.Add(new LogLatchEvent
                {
                    Line = matched.Text, Seq = matched.Seq, At = matched.At, Original = matched.Original, Source = source,
                });
            }
            return state.Events.Count > 0;
        }

        /// <summary>
        /// 触点锁存时消耗待处理日志并保留游标。
        /// </summary>
        public static LogLatchEvent? Consume(AutomationFlow flow, string contactId)
        {
            if (flow == null || !flow.LogTriggers.TryGetValue(contactId, out var state) || state.Events.Count == 0) return null;
            var match = state.Events[0];
            state.Events.Clear();
            return match;
        }

        internal static LogLatchEvent? Peek(AutomationFlow flow, string contactId)
            => flow.LogTriggers.TryGetValue(contactId, out var state) && state.Events.Count > 0 ? state.Events[0] : null;

    }
}
