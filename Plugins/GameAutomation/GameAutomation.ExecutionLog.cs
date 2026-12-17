using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.GameAutomation;

public sealed partial class GameAutomation
{
    private sealed partial class ExecutionRecords
    {
        private int sequence;
        private string? lastPhase;
        private string Group => job.FileRoute != null ? "轻量执行器 · BGI 文件路线" :
            job.Seat != 0 ? "联机狗粮 · 轻量化正式占位" :
            job.TestGuest ? "联机狗粮 · 占位调试" :
            job.Solo ? "联机盗罐 · 单人调试" : "联机盗罐 · 正式";

        // The local data center reads a logical daily source. Never open or
        // append to a BetterGI file. Physical logs belong to the module.
        private static string Source(long at) => "better-genshin-impact" +
            DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";

        internal void Begin()
        {
            int count = job.Seat != 0 ? 1 : job.Routes.Length;
            Line(startedAt, "INF", $"配置组 \"{Group}\" 加载完成，共 {count} 个脚本，开始执行");
        }

        internal void Phase(string code, string description)
        {
            if (code == "guest-positioned" && route == null && confirmedGuestLegs > 0)
                guestPositioned = true;
            if (lastPhase == code && !code.StartsWith("node-", StringComparison.Ordinal) &&
                !code.StartsWith("resume-", StringComparison.Ordinal)) return;
            lastPhase = code;
            Line(Now, code is "route-recover" or "seat-position-retry" or "seat-heading-retry" or
                "map-miss" or "hud-miss" or "arrow-miss" or "heading-brake" or "navigation-no-frame" ||
                code.StartsWith("map-reject-", StringComparison.Ordinal) ? "WRN" : "INF", description);
        }

        private void End(long at, string status, string detail)
        {
            if (status == Finished) Line(at, "INF", $"配置组 \"{Group}\" 执行结束");
            else if (status == "Stopped") Line(at, "WRN", $"取消执行配置组: \"{Group}\"");
            else
            {
                if (script == null && route == null) Line(at, "ERR", detail);
                Line(at, "ERR", $"配置组 \"{Group}\" 未成功完成，结果: {status}");
            }
        }

        // Only trusted event descriptions and verified route IDs reach here.
        // Never record the worker's arbitrary UI messages, account UID or script.
        private void Line(long at, string level, string body)
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime;
            string line = FormattableString.Invariant($"[{local:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {body}");
            int ordinal = ++sequence;
            ApplicationLog.Write("bgi-game-automation", line, session);
            try
            {
                RunRecordStore.AddRawEvents([new RawEvent
                {
                    RawId = runId + "/" + ordinal.ToString(CultureInfo.InvariantCulture),
                    Account = account, SrcFile = Source(at), LineNo = ordinal, LineOffset = ordinal,
                    ChunkOffset = startedAt, TsMs = at, Level = level, Logger = "game-automation",
                    RawText = line, RawChars = line.Length, CollectedAtMs = at,
                    ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line))),
                    SourceDay = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                }]);
            }
            catch (Exception error)
            {
                ApplicationLog.Write("app", $"module=game-automation event=log-index-error reason={error.GetType().Name}", session);
            }
        }
    }
}
