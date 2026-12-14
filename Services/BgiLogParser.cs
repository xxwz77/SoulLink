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

    [Flags]
    internal enum BgiLogLevel
    {
        None = 0,
        Critical = 1,
        Error = 2,
        Warning = 4,
        Information = 8,
        Debug = 16,
        Trace = 32,
        Unclassified = 64,
        All = Critical | Error | Warning | Information | Debug | Trace | Unclassified,
    }

    internal enum BgiGroupEventKind
    {
        Start,
        Finish,
        Fail,
        Cancel,
        Interrupt
    }

    internal readonly record struct BgiGroupEvent(int Position, BgiGroupEventKind Kind,
        string Name, int ScriptCount, string Result);

    internal readonly record struct BgiPickEvent(int Position, string Kind, string Item)
    {
        internal bool IsPicked => Kind == "picked";
    }

    internal enum BgiCharacterEventKind { Death, Revival }

    internal enum BgiRouteEvidenceKind
    {
        Tracking = 1, CoopTracking, CombatStart, CombatEnd, CombatStop, RouteStop,
        TeleportStart, TeleportArrival, TeleportFailure, TeleportRetry, TeleportCancel,
        RouteCompleted, TrackingTaskEnded, CombatIntent, RoundStart, InheritedTracking
    }

    internal readonly record struct BgiCharacterEvent(long TsMs, string SrcFile, BgiCharacterEventKind Kind,
        string Character, string Message);

    internal enum BgiCoopRosterPhase { Observed, KickRequested, KickConfirmed }
    internal readonly record struct BgiCoopRoster(Guid Ride, long Sequence, BgiCoopRosterPhase Phase,
        int Target, string Host, string? Player2, string? Player3, string? Player4);
    internal readonly record struct BgiCoopRosterEvent(BgiCoopRoster Roster, DateTimeOffset ObservedAt, string SourceFile, string RawId);
    internal readonly record struct BgiCoopOutcome(Guid Ride, Guid Execution, long Sequence, string Outcome, string Reason, string HostUid);
    internal readonly record struct BgiCoopOutcomeEvent(BgiCoopOutcome Result, DateTimeOffset ObservedAt, string SourceFile, string RawId);

    internal static partial class BgiLogParser
    {
        internal static BgiLogLevel ClassifyLevel(string? level) => level?.Trim().ToUpperInvariant() switch
        {
            "FTL" or "FATAL" or "CRT" or "CRIT" or "CRITICAL" => BgiLogLevel.Critical,
            "ERR" or "ERROR" => BgiLogLevel.Error,
            "WARN" or "WARNING" or "WRN" => BgiLogLevel.Warning,
            "INF" or "INFO" or "INFORMATION" => BgiLogLevel.Information,
            "DBG" or "DEBUG" => BgiLogLevel.Debug,
            "TRC" or "TRACE" or "VRB" or "VERBOSE" => BgiLogLevel.Trace,
            _ => BgiLogLevel.Unclassified,
        };

        internal const string CoopRosterAnchor = "coop_roster_v1";
        internal const string CoopOutcomeAnchor = "coop_outcome_v1";
        internal const string GuestReadyAnchor = "coop_guest_ready_v1";

        internal static bool TryCoopOutcome(string line, out BgiCoopOutcome outcome)
        {
            outcome = default;
            const string prefix = "[SoulLink-Coop-Outcome/1] ";
            if (!line.Contains(prefix, StringComparison.Ordinal)) return false;
            var body = Body(line).AsSpan();
            if (body.Length > 160 || !body.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var payload = body[prefix.Length..];
            Span<Range> fields = stackalloc Range[7];
            if (payload.Split(fields, ' ') != 6 ||
                !Guid.TryParseExact(payload[fields[0]], "N", out var ride) || ride == Guid.Empty ||
                !Guid.TryParseExact(payload[fields[1]], "N", out var execution) || execution == Guid.Empty ||
                !long.TryParse(payload[fields[2]], NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) ||
                sequence is < 1 or > 10000) return false;
            var state = payload[fields[3]];
            var reason = payload[fields[4]];
            if (state switch
            {
                "succeeded" => reason is not "group-completed",
                "failed" => reason is not ("script-failed" or "join-timeout" or "readiness-timeout" or
                    "roster-unverified" or "release-unverified" or "required-route-missing"),
                _ => true
            }) return false;

            var uid = payload[fields[5]];
            if (uid.Length is < 9 or > 10 || uid[0] == '0' ||
                !ulong.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
            outcome = new(ride, execution, sequence, state.ToString(), reason.ToString(), uid.ToString());
            return true;
        }

        internal static bool TryGuestReady(string line, out Guid ride, out string uid)
        {
            ride = default;
            uid = "";
            const string prefix = "[SoulLink-Guest/1] ";
            if (!line.Contains(prefix, StringComparison.Ordinal)) return false;
            var body = Body(line);
            if (!body.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var fields = body[prefix.Length..].Split(' ');
            if (fields.Length != 3 || fields[2] != "ready" || !Guid.TryParseExact(fields[0], "N", out ride) ||
                ride == Guid.Empty || fields[1].Length is < 9 or > 10 || fields[1][0] == '0' ||
                !System.Linq.Enumerable.All(fields[1], char.IsAsciiDigit)) return false;
            uid = fields[1];
            return true;
        }
        private const string CoopRosterPrefix = "[SoulLink-Coop/1] ";

        internal static bool TryCoopRoster(string line, out BgiCoopRoster roster)
        {
            roster = default;
            if (!line.Contains(CoopRosterPrefix, StringComparison.Ordinal)) return false;
            var body = Body(line).AsSpan();
            if (body.Length > 153 || !body.StartsWith(CoopRosterPrefix, StringComparison.Ordinal)) return false;
            var payload = body[CoopRosterPrefix.Length..];
            Span<Range> fields = stackalloc Range[9];
            if (payload.Split(fields, ' ') != 8 ||
                !Guid.TryParseExact(payload[fields[0]], "N", out var ride) || ride == Guid.Empty ||
                !long.TryParse(payload[fields[1]], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
                sequence is < 1 or > 10000) return false;
            var phase = payload[fields[2]] switch
            {
                "roster" => BgiCoopRosterPhase.Observed,
                "kick" => BgiCoopRosterPhase.KickRequested,
                "left" => BgiCoopRosterPhase.KickConfirmed,
                _ => (BgiCoopRosterPhase)(-1)
            };
            if (!Enum.IsDefined(phase) || !int.TryParse(payload[fields[3]], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var target) ||
                (phase == BgiCoopRosterPhase.Observed ? target != 0 : target is < 2 or > 4)) return false;

            Span<ulong> identifiers = stackalloc ulong[4];
            for (int i = 0; i < identifiers.Length; i++)
            {
                var field = payload[fields[i + 4]];
                if (i != 0 && field.SequenceEqual("-")) continue;
                if (field.Length is < 8 or > 10 || field[0] == '0' ||
                    !ulong.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                    identifiers[..i].Contains(uid)) return false;
                identifiers[i] = uid;
            }
            roster = new(ride, sequence, phase, target, payload[fields[4]].ToString(),
                identifiers[1] == 0 ? null : payload[fields[5]].ToString(),
                identifiers[2] == 0 ? null : payload[fields[6]].ToString(),
                identifiers[3] == 0 ? null : payload[fields[7]].ToString());
            return true;
        }
        internal const string Investigation = "调查";
        internal const string NoInteraction = "不交互";
        internal const string NoPickTarget = "无有效结果";
        internal const string UnconfirmedTeleportRetry = "路线日志未确认传送重试结果";
        internal const string HotkeyInterruption = "停止快捷键中断";
        internal const string TeaBagInterruption = "茶包助手中断";

        internal static bool IsRequestedInterruption(string detail)
            => detail.StartsWith(HotkeyInterruption, StringComparison.Ordinal)
                || detail.StartsWith(TeaBagInterruption, StringComparison.Ordinal);

        private static readonly Regex GroupStart = new(
            @"配置组\s*""(?<g>[^""]+)""\s*加载完成[，,]\s*共\s*(?<n>\d+)\s*个脚本[，,]\s*开始执行", RegexOptions.Compiled);
        private static readonly Regex GroupFinish = new(
            @"配置组\s*""(?<g>[^""]+)""\s*执行结束", RegexOptions.Compiled);
        private static readonly Regex GroupFail = new(
            @"配置组\s*""(?<g>[^""]+)""\s*未成功完成[，,]?\s*结果\s*[:：]\s*(?<r>\S*)", RegexOptions.Compiled);
        private static readonly Regex GroupCancel = new(
            @"取消执行配置组\s*[:：]\s*""(?<g>[^""]+)""", RegexOptions.Compiled);
        private static readonly Regex GroupYield = new(
            @"配置组\s*""(?<g>[^""]+)""\s*已让位联机锄地批次，后续节点不再起步", RegexOptions.Compiled);
        private static readonly Regex StopHotkey = new(
            @"^检测到您配置的停止快捷键(?:“[^”]+”|""[^""]+""|[^""，,]+?)按下[，,]\s*停止当前执行任务",
            RegexOptions.Compiled);
        internal static bool IsStopHotkey(string message)
            => message.StartsWith("检测到您配置的停止快捷键", StringComparison.Ordinal) && StopHotkey.IsMatch(message);
        private static readonly Regex TeaBagSuspend = new(
            @"^\[""IPC task\.suspend""\]\s*已保存中断上下文\s*[:：]\s*Type=""(?<type>group|onedragon)""\s*,\s*Group=""(?<g>[^""]*)""", RegexOptions.Compiled);
        private static readonly Regex CancellationException = new(
            @"^(?:Microsoft\.ClearScript\.ScriptEngineException:\s*Error:\s*A task was canceled\.|(?:--->\s*)?(?:System\.(?:Threading\.Tasks\.)?)?(?:TaskCanceled|OperationCanceled)Exception:|执行脚本时发生异常\s*[:：]\s*""?(?:Error:\s*)?(?:A task was canceled|The operation was canceled)\.|任务中断\s*[:：]\s*""任务被取消"")",
            RegexOptions.Compiled);

        internal sealed class Stream
        {
            private string _group = "", _interruption = "";
            private string _interruptedGroup = "";
            private BgiLogIssues _headerIssue;
            private Match _lastTimestamp = Match.Empty;
            private DateTime _interruptedAt;
            private bool _expectScriptMessage;

            internal void Reset()
            {
                _group = _interruption = _interruptedGroup = "";
                _headerIssue = BgiLogIssues.None;
                _lastTimestamp = Match.Empty;
                _interruptedAt = default;
                _expectScriptMessage = false;
            }

            internal void Observe(ref BgiLogBatchLine line, DateTime now, DateTime? fileDay)
            {
                var raw = line.Text;
                if (raw.Length == 0) return;
                var text = raw.TrimStart();
                var issues = FindIssues(raw);
                var timestamp = line.Timestamp;
                bool scriptBody = !timestamp.Success && _expectScriptMessage && text.TrimEnd().Length != 0;
                if (timestamp.Success)
                {
                    _lastTimestamp = timestamp;
                    text = raw[timestamp.Length..].TrimStart();
                    _expectScriptMessage = text.TrimEnd().EndsWith("BetterGenshinImpact.Core.Script.Dependence.Log", StringComparison.Ordinal);
                }
                else if (text.TrimEnd().Length != 0) _expectScriptMessage = false;
                if ((timestamp.Success || scriptBody) && TryCoopRoster(raw, out var roster)) line.CoopRoster = roster;
                if ((timestamp.Success || scriptBody) && TryCoopOutcome(raw, out var outcome)) line.CoopOutcome = outcome;
                if (timestamp.Success || scriptBody) line.GuestReady = TryGuestReady(raw, out _, out _);
                line.CoopProhibited = (timestamp.Success || scriptBody) &&
                    _lastTimestamp.Groups["level"].ValueSpan.SequenceEqual("ERR") && IsCoopProhibition(text);

                if (_interruption.Length > 0 && _interruptedGroup.Length == 0 && _interruptedAt != default
                    && timestamp.Success && TryWallTime(timestamp, now, fileDay, out var at)
                    && (at < _interruptedAt || at - _interruptedAt > TimeSpan.FromSeconds(30)))
                    ClearInterruption();

                if (text.StartsWith("启用一条龙配置", StringComparison.Ordinal)
                    || text.StartsWith("启动等待已取消，未开始执行任务", StringComparison.Ordinal)
                    || text.StartsWith("程序版本", StringComparison.Ordinal))
                {
                    _group = "";
                    ClearInterruption();
                }
                else if (text.StartsWith("→ \"任务启动！\"", StringComparison.Ordinal))
                    ClearInterruption();

                Match suspend = text.StartsWith("[\"IPC task.suspend\"]", StringComparison.Ordinal)
                    ? TeaBagSuspend.Match(text) : Match.Empty;
                if (suspend.Success || IsStopHotkey(text))
                {
                    _interruption = suspend.Success ? TeaBagInterruption : HotkeyInterruption;
                    _interruptedGroup = suspend.Success && suspend.Groups["type"].Value == "group"
                        ? suspend.Groups["g"].Value : _group;
                    _interruptedAt = _interruptedGroup.Length == 0
                        && TryWallTime(_lastTimestamp, now, fileDay, out var interruptionAt) ? interruptionAt : default;
                    line.IsInterruptionSignal = true;
                }

                bool interruptingCurrentGroup = _interruption.Length > 0 && (_group.Length == 0
                    || _interruptedGroup.Length == 0 || _group.Equals(_interruptedGroup, StringComparison.OrdinalIgnoreCase));
                bool cleanup = interruptingCurrentGroup && CancellationException.IsMatch(text);
                bool actualFailure = interruptingCurrentGroup && !cleanup
                    && (text.StartsWith("执行脚本时发生异常:", StringComparison.Ordinal)
                        || text.StartsWith("执行脚本时发生异常：", StringComparison.Ordinal));
                if (actualFailure) ClearInterruption();

                // BGI writes the level and exception body on separate physical lines.
                // Classify the header when its body arrives, including across feed chunks.
                if (cleanup)
                {
                    _headerIssue = BgiLogIssues.None;
                    issues = BgiLogIssues.None;
                    line.IsInterruptionCleanup = true;
                }

                if (TryGroupEvent(text, raw.Length - text.Length + line.Start, out var groupEvent))
                {
                    if (groupEvent.Kind == BgiGroupEventKind.Start && ValidGroupName(groupEvent.Name))
                    {
                        _group = groupEvent.Name;
                        ClearInterruption();
                    }
                    else if (groupEvent.Kind != BgiGroupEventKind.Start)
                    {
                        bool active = _interruption.Length > 0
                            && (_interruptedGroup.Length == 0
                                || groupEvent.Name.Equals(_interruptedGroup, StringComparison.OrdinalIgnoreCase));
                        // Some cancelled calls emit an exception in the group-name field, then the actual named terminal.
                        if (ValidGroupName(groupEvent.Name))
                        {
                            if (active && groupEvent.Kind != BgiGroupEventKind.Finish)
                            {
                                groupEvent = groupEvent with { Kind = BgiGroupEventKind.Interrupt, Result = _interruption };
                                _headerIssue = BgiLogIssues.None;
                                issues = BgiLogIssues.None;
                            }
                            if (active) ClearInterruption();
                            if (_group.Equals(groupEvent.Name, StringComparison.OrdinalIgnoreCase)) _group = "";
                        }
                    }
                    line.GroupEvent = groupEvent;
                }

                line.InterruptionDetail = interruptingCurrentGroup ? _interruption : "";
                if (timestamp.Success && _interruption.Length > 0 && issues != BgiLogIssues.None
                    && text.EndsWith("BetterGenshinImpact.Service.ScriptService", StringComparison.Ordinal))
                {
                    line.Issues = _headerIssue;
                    _headerIssue = issues;
                }
                else
                {
                    line.Issues = issues | _headerIssue;
                    _headerIssue = BgiLogIssues.None;
                }
            }

            private void ClearInterruption()
            {
                _interruption = _interruptedGroup = "";
                _interruptedAt = default;
            }
        }

        private static bool TryGroupEvent(string text, int position, out BgiGroupEvent result)
        {
            result = default;
            if (!text.Contains("配置组", StringComparison.Ordinal)) return false;
            var kind = BgiGroupEventKind.Start;
            var match = GroupStart.Match(text);
            if (!match.Success) { kind = BgiGroupEventKind.Finish; match = GroupFinish.Match(text); }
            if (!match.Success) { kind = BgiGroupEventKind.Fail; match = GroupFail.Match(text); }
            if (!match.Success) { kind = BgiGroupEventKind.Cancel; match = GroupCancel.Match(text); }
            if (!match.Success) { kind = BgiGroupEventKind.Interrupt; match = GroupYield.Match(text); }
            if (!match.Success) return false;
            string name = match.Groups["g"].Value.Trim();
            int count = kind == BgiGroupEventKind.Start && int.TryParse(match.Groups["n"].ValueSpan, out int n) ? n : 0;
            string detail = kind switch
            {
                BgiGroupEventKind.Fail => match.Groups["r"].Value.Trim(),
                BgiGroupEventKind.Interrupt => "配置组已让位联机锄地批次",
                BgiGroupEventKind.Cancel => "Cancelled",
                _ => "",
            };
            result = new BgiGroupEvent(position + match.Index, kind, name, count, detail);
            return true;
        }

        private static readonly Regex PickEvent = new(
            """
            交互或拾取\s*[:：]\s*(?:["“](?<item>[^"”]+)["”]|(?<item>不交互|无有效结果))(?<skip>\s*[,，;；:：。]?\s*不交互(?=$|[\s,，。;；!！]))?|识别到\s*["“](?<recognized>[^"”]+)["”]\s*[,，;；。]\s*不交互|(?<missing>无有效结果)\s*[,，;；。]\s*不交互
            """, RegexOptions.Compiled);

        internal static IReadOnlyList<BgiPickEvent> ReadPickEvents(string line)
        {
            var match = PickEvent.Match(line);
            if (!match.Success) return Array.Empty<BgiPickEvent>();
            var events = new List<BgiPickEvent>(1);
            for (; match.Success; match = match.NextMatch())
            {
                string item = match.Groups["item"].Value.Trim();
                if (item == NoPickTarget || match.Groups["missing"].Success)
                    events.Add(new(match.Index, "no_target", NoPickTarget));
                else if (match.Groups["recognized"].Success)
                    events.Add(new(match.Index, "skipped", match.Groups["recognized"].Value.Trim()));
                else if (item == NoInteraction || match.Groups["skip"].Success)
                    events.Add(new(match.Index, "skipped", item));
                else if (item.Length > 0)
                    events.Add(new(match.Index, "picked", item));
            }
            return events;
        }
        internal static readonly Regex Exp = new(
            @"(?<!JS 通知关闭，消息被拦截:\s*)(?:狗粮路线获取狗粮经验\s*[:：]\s*(?<v1>\d+)|[\u4e00-\u9fa5]{1,6}可获得(?<v2>\d+)经验)",
            RegexOptions.Compiled);
        internal static readonly Regex Mora = new(
            @"(?<!JS 通知关闭，消息被拦截:\s*)(?:狗粮路线获取摩拉\s*[:：]\s*(?<v1>\d+)|[\u4e00-\u9fa5]{1,6}获得(?<v2>\d+)摩拉(?!鼬))",
            RegexOptions.Compiled);

        internal readonly record struct DogfoodGain(int Position, long? Exp, long? Mora, bool Settled);

        private static readonly Regex DogfoodGainPattern = new(
            """
            分解可获得经验\s*[:：]\s*(?<estimate>\d+)|狗粮路线获取狗粮经验\s*[:：]\s*(?<exp>\d+)|狗粮路线获取摩拉\s*[:：]\s*(?<mora>\d+)|收益\s*[:：]\s*经验\s*(?<exp>[^\s，,]+)\s*[，,]\s*摩拉\s*[:：]?\s*(?<mora>\d+|\S+)
            """, RegexOptions.Compiled);

        internal static IEnumerable<DogfoodGain> ReadDogfoodGains(string line)
        {
            if (!line.Contains("经验", StringComparison.Ordinal) && !line.Contains("摩拉", StringComparison.Ordinal))
                yield break;
            for (var match = DogfoodGainPattern.Match(line); match.Success; match = match.NextMatch())
            {
                var estimate = match.Groups["estimate"];
                long? exp = Amount(estimate.Success ? estimate : match.Groups["exp"]);
                long? mora = Amount(match.Groups["mora"]);
                if (exp.HasValue || mora.HasValue) yield return new(match.Index, exp, mora, !estimate.Success);
            }

            static long? Amount(Group value) => long.TryParse(value.ValueSpan, NumberStyles.None,
                CultureInfo.InvariantCulture, out var amount) ? amount : null;
        }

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
        internal const string SkipInteractionText = NoPickTarget;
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
            IsCoopProhibition(message) ? CoopProhibitionErrorKind
            : CombatStrategyCause(message, detail, out _) != null ? CombatStrategyErrorKind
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

        private static readonly Regex ConfirmedCombatEnd = new(
            @"^(?:(?:检测到|识别到)战斗结束(?=$|[，。,！!：:\s])|(?:二次检查\s*[:：]\s*)?战斗(?:已)?结束[。！!]?\s*$|战斗结束[，,]\s*战斗结果\s*[:：]\s*成功(?:[。！!]|$))",
            RegexOptions.Compiled);
        private static readonly Regex CombatStart = new(
            @"^开始战斗[！!。]?\s*$", RegexOptions.Compiled);
        private static readonly Regex CombatIntent = new(
            @"^执行\s*[""“]自动战斗[""”]\s*$", RegexOptions.Compiled);
        private static readonly Regex CoopRunEvidence = new(
            @"^(?:\[联机\]\s*上报路线列表\s*[:：]\s*[1-9]\d*\s*条\s*$|当前处于联机状态[，,]\s*且(?:在别人世界中|(?<host>当前账号是房主))[，,]\s*联机人数(?<players>[2-4])人\s*$|\[多世界\]\s*第\s*\d+\s*/\s*\d+\s*轮[，,]\s*房主\s*[:：]\s*""[^""]+""[，,]\s*我是""[^""]+""\s*$)",
            RegexOptions.Compiled);
        private static readonly Regex TeleportStart = new(
            @"^开始传送\s*[:：]\s*[""“][^""”\r\n]+[""”]\s*$", RegexOptions.Compiled);
        private static readonly Regex TeleportArrival = new(
            @"^传送完成(?:[，,]\s*(?:返回主界面|用时\s*\d+(?:\.\d+)?\s*秒))?\s*[。！!]?\s*$", RegexOptions.Compiled);

        internal static string Body(string line)
        {
            var stamp = line.StartsWith('[') ? LineTimestamp.Match(line) : Match.Empty;
            return stamp.Success ? line[stamp.Length..].Trim() : line.Trim();
        }

        internal static bool IsTeleportCompleted(string line) => TeleportArrival.IsMatch(Body(line));

        internal static bool IsRouteCombatStarted(string line)
            => CombatStart.IsMatch(Body(line));

        internal static bool IsExplicitCoopRun(string body) => CoopRunEvidence.IsMatch(body);

        internal static BgiRouteEvidenceKind? RouteActivity(string body)
        {
            if (body.Contains("战斗", StringComparison.Ordinal))
            {
                if (CombatStart.IsMatch(body)) return BgiRouteEvidenceKind.CombatStart;
                if (ConfirmedCombatEnd.IsMatch(body)) return BgiRouteEvidenceKind.CombatEnd;
                if (CombatIntent.IsMatch(body)) return BgiRouteEvidenceKind.CombatIntent;
                if (body.StartsWith("战斗超时结束", StringComparison.Ordinal) ||
                    body.StartsWith("自动战斗线程结束", StringComparison.Ordinal) ||
                    body.StartsWith("结束战斗操作线程", StringComparison.Ordinal) ||
                    body.StartsWith("战斗失败", StringComparison.Ordinal) ||
                    body.StartsWith("战斗结束，战斗结果：失败", StringComparison.Ordinal)) return BgiRouteEvidenceKind.CombatStop;
            }
            if (body.Contains("传送", StringComparison.Ordinal))
            {
                if (TeleportStart.IsMatch(body)) return BgiRouteEvidenceKind.TeleportStart;
                if (TeleportArrival.IsMatch(body)) return BgiRouteEvidenceKind.TeleportArrival;
                if (IsTeleportRetry(body)) return BgiRouteEvidenceKind.TeleportRetry;
                if (body.StartsWith("传送失败", StringComparison.Ordinal) || body.StartsWith("传送超时", StringComparison.Ordinal))
                    return BgiRouteEvidenceKind.TeleportFailure;
                if (body.StartsWith("取消传送", StringComparison.Ordinal)) return BgiRouteEvidenceKind.TeleportCancel;
            }
            return null;
        }

        internal static bool IsNamedOutcome(Match match, string name)
            => match.Success && string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase);

        private const string Timestamp = @"\[(?<date>\d{4}-\d{2}-\d{2}[ T])?(?<time>\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)\]";
        internal static readonly Regex LineTimestamp = new(
            "^" + Timestamp + @"\s*(?:\[(?<level>[A-Za-z]{3,5}|(?i:warning|verbose|critical|information))\])?", RegexOptions.Compiled);

        private static readonly string[] TaskDetailAnchors =
        ["开始执行地图追踪任务", "选用配队", "开始执行JS脚本", "锄地一条龙任务启动", "配对界面切换角色任务启动",
            "开始执行独立任务", "配置组 \"", "开始执行路线", "开始第"];

        internal static bool IsTaskDetail(string line)
        {
            foreach (var anchor in TaskDetailAnchors)
                if (line.Contains(anchor, StringComparison.Ordinal)) return true;
            return false;
        }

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

        private static BgiLogIssues FindIssues(ReadOnlySpan<char> line)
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
        private MatchCollection? _expMatches, _moraMatches;
        private IReadOnlyList<BgiPickEvent>? _pickEvents;
        private readonly DateTime _previousTimestamp;
        private readonly BgiLogParser.Stream _stream;

        internal BgiLogBatch(string text, string sourceFile = "", DateTime previousTimestamp = default,
            bool? teaBagVersion = null, BgiLogParser.Stream? stream = null, TimeSpan? sourceUtcOffset = null)
        {
            Text = text;
            Now = DateTime.Now;
            FileDay = BgiLogParser.TryFileDate(sourceFile, out var fileDay) ? fileDay : null;
            _previousTimestamp = previousTimestamp;
            TeaBagVersion = teaBagVersion;
            SourceUtcOffset = sourceUtcOffset;
            _stream = stream ?? new BgiLogParser.Stream();
        }

        internal string Text { get; }
        internal DateTime Now { get; }
        internal DateTime? FileDay { get; }
        internal bool? TeaBagVersion { get; }
        internal TimeSpan? SourceUtcOffset { get; }
        internal BgiLogBatchLine[] Lines => _lines ??= SplitLines();
        internal IReadOnlyList<BgiPickEvent> PickEvents => _pickEvents ??= ReadPickEvents();
        internal MatchCollection ExpMatches => _expMatches ??= BgiLogParser.Exp.Matches(Text);
        internal MatchCollection MoraMatches => _moraMatches ??= BgiLogParser.Mora.Matches(Text);
        internal IReadOnlyList<BgiGroupEvent> GroupEvents => _groupEvents ??= ReadGroupEvents();

        internal bool TryWallTime(Match timestamp, out DateTime at)
        {
            if (!BgiLogParser.TryWallTime(timestamp, Now, FileDay, out at)) return false;
            if (SourceUtcOffset is TimeSpan offset)
            {
                if (at.Year is < 2000 or > 2999) return false;
                at = new DateTimeOffset(at, offset).LocalDateTime;
            }
            return true;
        }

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
                _stream.Observe(ref lines[i], Now, FileDay);
                start += raw.Length + 1;
            }
            return lines;
        }

        private List<BgiGroupEvent> ReadGroupEvents()
        {
            var events = new List<BgiGroupEvent>();
            foreach (var line in Lines)
                if (line.GroupEvent is BgiGroupEvent groupEvent) events.Add(groupEvent);
            return events;
        }

        private List<BgiPickEvent> ReadPickEvents()
        {
            var events = new List<BgiPickEvent>();
            foreach (ref var line in Lines.AsSpan())
                foreach (var pick in line.PickEvents)
                    events.Add(pick with { Position = line.Start + pick.Position });
            return events;
        }
    }

    internal struct BgiLogBatchLine(int start, string raw)
    {
        private string? _text;
        private Match? _timestamp;
        private IReadOnlyList<BgiPickEvent>? _pickEvents;

        internal int Start { get; } = start;
        internal string Raw { get; } = raw;
        internal string Text => _text ??= Raw.TrimEnd('\r');
        internal string OriginalText => Raw.Length - Text.Length <= 1 ? Text : Raw[..^1];
        internal Match Timestamp => _timestamp ??= Raw.StartsWith('[') ? BgiLogParser.LineTimestamp.Match(Text) : Match.Empty;
        internal IReadOnlyList<BgiPickEvent> PickEvents => _pickEvents ??= BgiLogParser.ReadPickEvents(Text);
        internal BgiLogIssues Issues { get; set; }
        internal BgiGroupEvent? GroupEvent { get; set; }
        internal BgiCoopRoster? CoopRoster { get; set; }
        internal BgiCoopOutcome? CoopOutcome { get; set; }
        internal bool GuestReady { get; set; }
        internal bool CoopProhibited { get; set; }
        internal bool IsInterruptionSignal { get; set; }
        internal bool IsInterruptionCleanup { get; set; }
        internal string? InterruptionDetail { get; set; }
    }
}
