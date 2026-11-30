using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace SoulLink.Services
{
    [Flags]
    internal enum BgiLogIssues
    {
        None = 0,
        Error = 1,
        Warning = 2,
        Failure = 4
    }

    internal enum BgiGroupEventKind
    {
        Start,
        Finish,
        Fail,
        Cancel
    }

    internal readonly record struct BgiGroupEvent(int Position, BgiGroupEventKind Kind,
        string Name, int ScriptCount, string Result);

    internal enum BgiCharacterEventKind { Death, Revival }

    internal readonly record struct BgiCharacterEvent(long TsMs, string SrcFile, BgiCharacterEventKind Kind,
        string Character, string Message);

    internal static class BgiLogParser
    {
        internal const string Investigation = "调查";
        internal const string UnconfirmedTeleportRetry = "路线日志未确认传送重试结果";

        internal static readonly Regex GroupStart = new(
            @"配置组\s*""(?<g>[^""]+)""\s*加载完成[，,]\s*共\s*(?<n>\d+)\s*个脚本[，,]\s*开始执行", RegexOptions.Compiled);
        internal static readonly Regex GroupFinish = new(
            @"配置组\s*""(?<g>[^""]+)""\s*执行结束", RegexOptions.Compiled);
        internal static readonly Regex GroupFail = new(
            @"配置组\s*""(?<g>[^""]+)""\s*未成功完成[，,]?\s*结果\s*[:：]\s*(?<r>\S*)", RegexOptions.Compiled);
        internal static readonly Regex GroupCancel = new(
            @"取消执行配置组\s*[:：]\s*""(?<g>[^""]+)""", RegexOptions.Compiled);

        internal static readonly Regex Pick = new(
            @"交互或拾取\s*[:：]\s*""(?<item>[^""]+)""", RegexOptions.Compiled);
        internal static readonly Regex Exp = new(
            @"(?<!JS 通知关闭，消息被拦截:\s*)(?:狗粮路线获取狗粮经验\s*[:：]\s*(?<v1>\d+)|[\u4e00-\u9fa5]{1,6}可获得(?<v2>\d+)经验)",
            RegexOptions.Compiled);
        internal static readonly Regex Mora = new(
            @"(?<!JS 通知关闭，消息被拦截:\s*)(?:狗粮路线获取摩拉\s*[:：]\s*(?<v1>\d+)|[\u4e00-\u9fa5]{1,6}获得(?<v2>\d+)摩拉(?!鼬))",
            RegexOptions.Compiled);

        internal static readonly Regex RouteLoopEnter = new(
            @"进入路线循环\s*[,，]?\s*count\s*=\s*(?<c>\d+)\s*[,，]?\s*route\s*=\s*""(?<name>[^""]+)""",
            RegexOptions.Compiled);
        internal static readonly Regex MapTrackingStart = new(
            @"→\s*开始执行地图追踪任务\s*[:：]\s*""(?<name>[^""]+)""", RegexOptions.Compiled);
        internal static readonly Regex ScriptEndPlain = new(
            @"→\s*脚本执行结束\s*[:：]\s*""(?<name>[^""]+)""", RegexOptions.Compiled);
        internal static readonly Regex RouteIndexDone = new(
            @"完成第\s*(?<idx>\d+)/(?<total>\d+)\s*条线路[:：]\s*""(?<name>[^""]+)""", RegexOptions.Compiled);
        internal static readonly Regex CdLineOk = new(
            @"线路\s*(?<name>[^\s，,；;]+?\.json)\s*成功[，,]\s*结束时间", RegexOptions.Compiled);
        internal static readonly Regex RouteAbandoned = new(
            @"^(?:(?:\[联机\]\s*)?(?:路线|线路)\s*""(?<name>[^""]+)""\s*(?:已放弃|执行失败)|(?:传送失败[，,]\s*)?已?放弃(?:当前|本次|本条|此)?(?:路线|线路))(?=$|[\s，,。！!：:（(])",
            RegexOptions.Compiled);
        private static readonly Regex TeleportRetry = new(
            @"^传送失败[，,]\s*重试\s*\d+\s*次", RegexOptions.Compiled);

        internal static bool IsMissingRequiredRole(string message)
            => message.StartsWith("简易策略脚本要求的角色不存在", StringComparison.Ordinal);

        private static readonly Regex MissingRoleNames = new(
            @"队伍中需要存在下面角色中的一个或多个\s*[:：]\s*(?<names>[^\r\n]+)", RegexOptions.Compiled);

        internal static string[] RequiredRoleNames(string message)
        {
            if (!IsMissingRequiredRole(message)) return Array.Empty<string>();
            var names = MissingRoleNames.Match(message);
            return names.Success
                ? names.Groups["names"].Value.Trim().Trim('"', '“', '”')
                    .Split(new[] { ',', '，', '、' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();
        }

        internal static bool IsTeleportRetry(string message) => TeleportRetry.IsMatch(message);

        internal const string CombatStrategyErrorKind = "combat_strategy";
        internal const string CombatStrategyUnknownMethod = "战斗策略脚本中出现未知的方法";
        internal const string RouteStuckFeedbackKind = "route_stuck";
        internal const string RouteStuckRetryText = "此路线出现3次卡死，重试一次路线或放弃此路线！";
        internal const string RouteStuckEscapeText = "脱离卡死";
        internal const string CatMentionFeedbackKind = "cat_mention";
        internal const string CatMentionText = "喵";
        internal const string SkipInteractionFeedbackKind = "skip_interaction";
        internal const string SkipInteractionText = "无有效结果";
        internal const string TeaBagErrorFeedbackKind = "teabag_error";
        internal const string TeaBagVersionMarker = "lcb";

        internal static bool IsTeaBagVersion(string? version) =>
            version?.Contains(TeaBagVersionMarker, StringComparison.OrdinalIgnoreCase) == true;

        internal static bool TryReadBgiVersion(string line, out bool teaBag)
        {
            const string prefix = "更好的原神";
            teaBag = false;
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var version = line.AsSpan(prefix.Length).Trim();
            if (version.Length < 2 || version[0] is not ('"' or '“') || !char.IsAsciiDigit(version[1]))
                return false;
            int end = version[1..].IndexOfAny('"', '”');
            if (end < 0) return false;
            teaBag = IsTeaBagVersion(version.Slice(1, end).ToString());
            return true;
        }

        internal static bool IsRouteStuckFeedback(string line) =>
            line.Contains(RouteStuckRetryText, StringComparison.Ordinal)
            || line.Contains(RouteStuckEscapeText, StringComparison.Ordinal);

        internal static bool IsCatMentionFeedback(string line) =>
            line.Contains(CatMentionText, StringComparison.Ordinal);

        internal static bool IsSkipInteractionFeedback(string line) =>
            line.Contains(SkipInteractionText, StringComparison.Ordinal);
        internal static string? CombatStrategyCause(string message, string detail, out bool direct)
        {
            int start = message.IndexOf(CombatStrategyUnknownMethod, StringComparison.Ordinal);
            direct = start == 0;
            if (start < 0)
            {
                message = detail;
                start = message.IndexOf(CombatStrategyUnknownMethod, StringComparison.Ordinal);
            }
            if (start < 0) return null;

            var text = message.AsSpan(start + CombatStrategyUnknownMethod.Length);
            int lineEnd = text.IndexOfAny('\r', '\n');
            if (lineEnd >= 0) text = text[..lineEnd];
            return text.ToString().Trim().Trim(':', '：', ' ', '"', '“', '”');
        }

        internal const string PositionLostKind = "position_lost";
        internal const string RouteObstacleKind = "route_obstacle";

        // Configuration-group diagnostics include non-ERR events.
        internal static readonly (string Id, string Label, string Marker)[] RouteDiagnostics =
        [
            ("unexpected_task_missed", "未识别到突发任务", "未识别到突发任务"),
            ("ocr_failed", "OCR 识别失败", "OCR 识别失败"),
            ("route_stuck", "路线卡死", RouteStuckRetryText),
            ("revival_screen", "检测到复苏界面", "检测到复苏界面，存在角色被击败"),
            ("path_error", "路径执行出错", "执行路径时出错"),
            ("waypoint_unavailable", "传送点未激活或不存在", "传送点未激活或不存在"),
            ("stuck_escape", "疑似卡死并尝试脱离", "疑似卡死，尝试脱离..."),
            ("tracking_incomplete", "追踪脚本未走完", "此追踪脚本未正常走完！"),
            ("tracking_timeout", "追踪超时", "执行超时，放弃此次追踪"),
            ("path_timeout", "路径点执行超时", "路径点执行超时，放弃整条路径"),
            ("combat_timeout", "战斗超时", "战斗超时结束"),
            ("gadget_used", "使用小道具", "使用小道具"),
            (PositionLostKind, "坐标丢失", "小地图位置定位失败"),
            (PositionLostKind, "坐标丢失", "异常处理后重试获取坐标仍然失败"),
            (PositionLostKind, "坐标丢失", "坐标识别失败"),
            (RouteObstacleKind, "路线障碍", "尝试朝向上一个节点")
        ];

        internal static string ErrorKind(string message, string detail = "") =>
            CombatStrategyCause(message, detail, out _) != null ? CombatStrategyErrorKind
            : IsMissingRequiredRole(message) ? "missing_required_role"
            : IsTeleportRetry(message) ? "teleport_retry" : NavigationErrorKind(message);

        private static string NavigationErrorKind(string message)
        {
            foreach (var diagnostic in RouteDiagnostics)
                if (diagnostic.Id is PositionLostKind or RouteObstacleKind
                    && message.Contains(diagnostic.Marker, StringComparison.Ordinal)) return diagnostic.Id;
            return "";
        }

        private static readonly Regex NamedCharacterEvent = new(
            @"^(?:角色\s*)?[""“「](?<name>[^""“”「」\r\n]{1,40})[""”」]\s*(?:已\s*)?(?<state>死亡|阵亡|倒下|复苏成功|复活成功)(?=$|[\s，,。！!])",
            RegexOptions.Compiled);

        internal static bool TryCharacterEvent(ReadOnlySpan<char> line, out BgiCharacterEventKind kind,
            out string character)
        {
            character = "";
            kind = BgiCharacterEventKind.Death;
            if (line.StartsWith("自动吃药：\"发现角色死亡\"", StringComparison.Ordinal)
                || line.StartsWith("识别到联机已倒下界面", StringComparison.Ordinal)
                || line.StartsWith("检测到复苏界面，", StringComparison.Ordinal))
                return true;

            kind = BgiCharacterEventKind.Revival;
            if (line.Equals("复苏完成", StringComparison.Ordinal)
                || line.StartsWith("复苏完成-", StringComparison.Ordinal)
                || IsRevivalControllableConfirmation(line))
                return true;

            if (line.IsEmpty || (line[0] is not ('角' or '"' or '“' or '「'))
                || !(line.Contains("死亡", StringComparison.Ordinal) || line.Contains("阵亡", StringComparison.Ordinal)
                    || line.Contains("倒下", StringComparison.Ordinal) || line.Contains("复苏成功", StringComparison.Ordinal)
                    || line.Contains("复活成功", StringComparison.Ordinal)))
                return false;
            var named = NamedCharacterEvent.Match(line.ToString());
            if (!named.Success) return false;
            kind = named.Groups["state"].Value is "死亡" or "阵亡" or "倒下"
                ? BgiCharacterEventKind.Death : BgiCharacterEventKind.Revival;
            character = named.Groups["name"].Value;
            return true;
        }

        internal static string CharacterEventAnchor(BgiCharacterEventKind kind)
            => kind == BgiCharacterEventKind.Death ? "character_death" : "character_revival";

        internal static bool IsRevivalControllableConfirmation(ReadOnlySpan<char> line)
            => line.StartsWith("[联机][重试模式] 强制复活结束、角色已可控", StringComparison.Ordinal);

        internal static bool IsTeleportCompleted(string line)
            => line is "传送完成，返回主界面" or "传送完成,返回主界面";

        internal static bool IsRouteCombatStarted(string line)
            => line.StartsWith("开始战斗", StringComparison.Ordinal);

        internal static bool IsNamedOutcome(Match match, string name)
            => match.Success && string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase);

        private const string Timestamp = @"\[(?<date>\d{4}-\d{2}-\d{2}[ T])?(?<time>\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)\]";
        internal static readonly Regex LineTimestamp = new(
            "^" + Timestamp + @"\s*(?:\[(?<level>[A-Za-z]{3,5})\])?", RegexOptions.Compiled);

        internal static bool TryFileDate(string sourceFile, out DateTime day)
        {
            day = default;
            if (string.IsNullOrWhiteSpace(sourceFile)) return false;
            var name = Path.GetFileNameWithoutExtension(sourceFile.AsSpan());
            int prefix = name.LastIndexOf("impact", StringComparison.OrdinalIgnoreCase);
            if (prefix < 0) return false;
            var date = name[(prefix + "impact".Length)..];
            if (date.Length < 8 || (date.Length > 8 && char.IsDigit(date[8]))) return false;
            return DateTime.TryParseExact(date[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out day) && day.Year is >= 2000 and <= 2999;
        }

        internal static bool TryWallTime(Match stamp, DateTime now, DateTime? fileDay, out DateTime at)
        {
            at = default;
            if (!stamp.Success) return false;
            var date = stamp.Groups["date"];
            var time = stamp.Groups["time"].ValueSpan;
            if (!date.Success)
            {
                if (!TimeSpan.TryParse(time, CultureInfo.InvariantCulture, out var elapsed)
                    || elapsed >= TimeSpan.FromDays(1)) return false;
                at = (fileDay ?? now).Date.Add(elapsed);
                if (!fileDay.HasValue && at > now.AddSeconds(2)) at = at.AddDays(-1);
                return true;
            }

            return DateTime.TryParse(
                string.Concat(date.ValueSpan[..^1], " ", time), CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out at);
        }

        internal static bool ValidGroupName(string name)
            => !string.IsNullOrWhiteSpace(name)
                && !name.Equals("The operation was canceled.", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("OperationCanceledException", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Exception", StringComparison.OrdinalIgnoreCase);

        internal static long RewardValue(Match m)
        {
            if (long.TryParse(m.Groups["v1"].ValueSpan, out var a) && a > 0) return a;
            return long.TryParse(m.Groups["v2"].ValueSpan, out var b) && b > 0 ? b : 0;
        }

        internal static BgiLogIssues FindIssues(ReadOnlySpan<char> line)
        {
            var issues = BgiLogIssues.None;
            if (line.Contains("[ERR]", StringComparison.Ordinal)) issues |= BgiLogIssues.Error;
            else if (line.Contains("[WRN]", StringComparison.Ordinal)) issues |= BgiLogIssues.Warning;
            if (line.Contains("执行失败", StringComparison.Ordinal)
                || line.Contains("未成功完成", StringComparison.Ordinal)
                || line.Contains("一条龙前置动作未成功", StringComparison.Ordinal)) issues |= BgiLogIssues.Failure;
            return issues;
        }
    }

    /// <summary>A bounded decoded chunk, shared by the log consumers for one account and file.</summary>
    internal sealed class BgiLogBatch
    {
        private BgiLogBatchLine[]? _lines;
        private List<BgiGroupEvent>? _groupEvents;
        private MatchCollection? _pickMatches, _expMatches, _moraMatches;
        private readonly DateTime _previousTimestamp;

        internal BgiLogBatch(string text, string sourceFile = "", DateTime previousTimestamp = default,
            bool? teaBagVersion = null)
        {
            Text = text;
            Now = DateTime.Now;
            FileDay = BgiLogParser.TryFileDate(sourceFile, out var fileDay) ? fileDay : null;
            _previousTimestamp = previousTimestamp;
            TeaBagVersion = teaBagVersion;
        }

        internal string Text { get; }
        internal DateTime Now { get; }
        internal DateTime? FileDay { get; }
        internal bool? TeaBagVersion { get; }
        internal BgiLogBatchLine[] Lines => _lines ??= SplitLines();
        internal MatchCollection PickMatches => _pickMatches ??= BgiLogParser.Pick.Matches(Text);
        internal MatchCollection ExpMatches => _expMatches ??= BgiLogParser.Exp.Matches(Text);
        internal MatchCollection MoraMatches => _moraMatches ??= BgiLogParser.Mora.Matches(Text);
        internal IReadOnlyList<BgiGroupEvent> GroupEvents => _groupEvents ??= ReadGroupEvents();

        internal bool TryWallTime(Match timestamp, out DateTime at)
            => BgiLogParser.TryWallTime(timestamp, Now, FileDay, out at);

        internal DateTime TimestampAt(int position)
        {
            var lines = Lines;
            int lo = 0, hi = lines.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (lines[mid].Start <= position) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo - 1; i >= 0; i--)
                if (TryWallTime(lines[i].Timestamp, out var at)) return at;
            return _previousTimestamp;
        }

        private BgiLogBatchLine[] SplitLines()
        {
            var rawLines = Text.Split('\n');
            var lines = new BgiLogBatchLine[rawLines.Length];
            int start = 0;
            for (int i = 0; i < rawLines.Length; i++)
            {
                var raw = rawLines[i];
                lines[i] = new BgiLogBatchLine(start, raw);
                start += raw.Length + 1;
            }
            return lines;
        }

        private List<BgiGroupEvent> ReadGroupEvents()
        {
            var events = new List<BgiGroupEvent>();
            AddEvents(BgiLogParser.GroupStart, BgiGroupEventKind.Start);
            AddEvents(BgiLogParser.GroupFinish, BgiGroupEventKind.Finish);
            AddEvents(BgiLogParser.GroupFail, BgiGroupEventKind.Fail);
            AddEvents(BgiLogParser.GroupCancel, BgiGroupEventKind.Cancel);
            events.Sort((a, b) => a.Position.CompareTo(b.Position));
            return events;

            void AddEvents(Regex regex, BgiGroupEventKind kind)
            {
                for (var m = regex.Match(Text); m.Success; m = m.NextMatch())
                {
                    string name = m.Groups["g"].Value.Trim();
                    int count = kind == BgiGroupEventKind.Start && int.TryParse(m.Groups["n"].ValueSpan, out int n) ? n : 0;
                    string result = kind == BgiGroupEventKind.Fail ? m.Groups["r"].Value.Trim() : "";
                    events.Add(new BgiGroupEvent(m.Index, kind, name, count, result));
                }
            }
        }
    }

    internal struct BgiLogBatchLine(int start, string raw)
    {
        private string? _text;
        private Match? _timestamp, _pick;
        private BgiLogIssues? _issues;

        internal int Start { get; } = start;
        internal string Raw { get; } = raw;
        internal string Text => _text ??= Raw.TrimEnd('\r');
        internal Match Timestamp => _timestamp ??= Raw.StartsWith('[') ? BgiLogParser.LineTimestamp.Match(Text) : Match.Empty;
        internal Match Pick => _pick ??= BgiLogParser.Pick.Match(Text);
        internal BgiLogIssues Issues => _issues ??= BgiLogParser.FindIssues(Raw);
    }
}
