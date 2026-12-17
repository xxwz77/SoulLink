using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SoulLink.Services;

internal enum BgiCoopHostFailure { None, Script, Group }

internal readonly record struct BgiCoopProhibition(long Sequence, string RawText);
internal readonly record struct BgiCoopSeatLogLine(long Time, string Source, string Text, long ProhibitionSequence = 0)
{
    internal string? DailyFile { get; init; }
    internal string? ProcessScope { get; init; }
}

internal readonly record struct BgiCoopSeatEvidence(int GuestPosition, bool GuestRouteFinished, bool GuestReturned,
    bool HostAllPositioned, bool HostReturned, long GroupStartedAtMs, bool GuestHolding = false, bool GroupEnded = false,
    int ConfirmedHostKicks = 0, bool GuestApplying = false)
{
    internal bool RosterCanceled { get; init; }
    internal BgiCoopHostFailure HostFailure { get; init; }
    internal BgiCoopProhibition? Prohibition { get; init; }
}

internal static partial class BgiLogParser
{
    internal const string NativeCoopAnchor = "coop_native_seat_v1";
    internal const string CoopProhibitionAnchor = "coop_prohibition_v1";
    internal const string CoopProhibitionErrorKind = "coop_prohibited";
    private const string CoopProhibitionMessage = "角色当前处于禁止联机状态，禁止上线";
    private const string CoopScript = "\"AAA狗粮联机团购\"";
    private const string ScriptStart = "→ 开始执行JS脚本:";
    private const string ScriptEnd = "→ 脚本执行结束:";
    private const string HostStart = "是1p，检测当前总人数";
    private const string GuestSearch = "不处于多人世界，开始尝试加入";
    private const string GuestRouteEnd = " 的全部路线已完成";
    private const string Solo = "识别结果为0P";
    private const string ExplicitReturn = "已回到单人世界，结束占位";
    private const string EnergySavingBook = "已开书，进入节能占位模式";
    private const string AllReady = "所有队友已就绪";
    private static readonly Regex ProcessStamp = new(
        @"^\[(?:Primary|ChildSession):S\d+:P\d+:T\d+\]$", RegexOptions.Compiled);

    private static bool IsNextDailyFile(string? previous, string? current)
    {
        if (previous == null || current == null || !TryFileDate(previous, out var day)) return false;
        static string DailyName(DateTime date) => FormattableString.Invariant($"better-genshin-impact{date:yyyyMMdd}.log");
        return previous.Equals(DailyName(day), StringComparison.OrdinalIgnoreCase) &&
            current.Equals(DailyName(day.AddDays(1)), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex GuestTarget = new(@"^将要进入序号1，uid为(?<uid>[1-9][0-9]{8,9})的世界$", RegexOptions.Compiled);
    private static readonly Regex GuestJoined = new(@"^加入成功，队伍编号\s*(?<pos>[234])$", RegexOptions.Compiled);
    private static readonly Regex ReadyPosition = new(@"^玩家\s*(?<pos>[234])P\s*已就绪$", RegexOptions.Compiled);
    private static readonly Regex HostPlayerCount = new(@"^当前联机世界玩家总数（含自己）：(?<count>[1-4])$", RegexOptions.Compiled);
    private static readonly Regex HostKick = new(@"^执行(?<pos>[234])P路线后，踢出对应占位号$", RegexOptions.Compiled);
    private static readonly Regex OtherPosition = new(@"^(?:识别结果为[1-4]P|当前识别为[1-4]P)$", RegexOptions.Compiled);
    private static readonly Regex EnergySavingCoop = new(
        @"^已按\s*(?:F2\s*打开联机界面|[A-Za-z0-9_+-]{1,32}\s+打开静止界面)[，,]\s*进入节能占位模式[。]?$",
        RegexOptions.Compiled);

    private static bool IsGuestHolding(string text) => text == EnergySavingBook || EnergySavingCoop.IsMatch(text);

    internal static bool IsCoopProhibition(string message) => message.AsSpan().Trim().SequenceEqual(CoopProhibitionMessage);

    internal static bool IsCoopProhibitionException(string message)
    {
        const string prefix = "执行脚本时发生异常";
        ReadOnlySpan<char> body = message.AsSpan().Trim();
        if (!body.StartsWith(prefix, StringComparison.Ordinal)) return false;
        body = body[prefix.Length..].Trim(" :：\"“”");
        if (body.StartsWith("Error:", StringComparison.Ordinal)) body = body["Error:".Length..].Trim();
        return body.SequenceEqual(CoopProhibitionMessage);
    }

    private static bool IsCoopStop(string text) => IsStopHotkey(text) || TeaBagSuspend.IsMatch(text) ||
        text.TrimEnd('。', '.') is "已停止运行" or "已结束运行" or "任务已停止" or "已停止当前任务";

    private static bool StrictCancellation(string text) => text is
        "强迫症模式已触发，直接执行踢出所有人操作" or
        "强迫症模式启用中，队友不齐或未及时到位，跳过所有路线直接踢人" or
        "强迫症模式启用中，队友不齐或未及时到位，跳过所有路线" or
        "本次运行启用并触发了强迫症模式，且未完成收尾路线需要重新上线";

    // A wake-up only. The full dispatch replay is the sole authority for actual seat changes.
    internal static bool MayConfirmHostSeatChange(string anchor, string line)
    {
        if (anchor == "run_finish") return true;
        if (anchor is not (NativeCoopAnchor or "route_coop_context")) return false;
        string text = Body(line);
        if (text == Solo) return true;
        if (HostPlayerCount.Match(text) is { Success: true } count) return count.Groups["count"].ValueSpan[0] != '4';
        return CoopRunEvidence.Match(text) is { Success: true } context && context.Groups["host"].Success &&
            context.Groups["players"].ValueSpan[0] != '4';
    }

    internal static bool IsNativeCoopEvent(string line)
    {
        string text = Body(line);
        return StrictCancellation(text) || TryGroupEvent(text, 0, out _) || text.StartsWith(ScriptStart, StringComparison.Ordinal)
            || text.StartsWith(ScriptEnd, StringComparison.Ordinal) || text is CoopProhibitionMessage or HostStart or GuestSearch or Solo
                or ExplicitReturn or AllReady or "当前联机世界玩家总数（含自己）：4"
            || text.StartsWith("程序版本", StringComparison.Ordinal) || IsCoopStop(text)
            || text.StartsWith("执行脚本时发生异常", StringComparison.Ordinal)
            || text.EndsWith(GuestRouteEnd, StringComparison.Ordinal) || IsGuestHolding(text)
            || GuestTarget.IsMatch(text) || GuestJoined.IsMatch(text) || ReadyPosition.IsMatch(text) ||
               HostPlayerCount.IsMatch(text) || HostKick.IsMatch(text) || OtherPosition.IsMatch(text);
    }

    // A historical close receipt does not carry the host UID. Recover it only inside the same
    // dispatch and replay the native guest state machine up to positioning, before the stop hotkey.
    internal static bool WasPositionedGuest(List<BgiCoopSeatLogLine> lines,
        long dispatched, string group, long started)
    {
        string? target = null;
        for (int i = 0; i < lines.Count; i++)
        {
            string text = Body(lines[i].Text);
            if (GuestTarget.Match(text) is { Success: true } match) target = match.Groups["uid"].Value;
            if (target == null || !text.EndsWith(GuestRouteEnd, StringComparison.Ordinal)) continue;
            var guest = ReadNativeCoopSeat(lines.GetRange(0, i + 1), dispatched, group, target);
            return guest.GroupStartedAtMs == started && guest.GuestRouteFinished &&
                guest.GuestPosition is >= 2 and <= 4 && !guest.GuestReturned && !guest.GroupEnded;
        }
        return false;
    }

    internal static BgiCoopSeatEvidence ReadNativeCoopSeat(
        IEnumerable<(long Time, string Source, string Text)> lines, long dispatched, string group, string hostUid)
        => ReadNativeCoopSeat(System.Linq.Enumerable.Select(lines, line => new BgiCoopSeatLogLine(line.Time, line.Source, line.Text)),
            dispatched, group, hostUid);

    internal static BgiCoopSeatEvidence ReadNativeCoopSeat(
        IEnumerable<BgiCoopSeatLogLine> lines, long dispatched, string group, string hostUid)
    {
        const long dispatchWindowMs = 120_000;
        string? source = null, firstFile = null, scope = null;
        bool rotated = false, consistentScope = true;
        bool active = false, done = false, target = false, searched = false, route = false, home = false, holding = false;
        bool canceled = false, host = false, full = false, all = false;
        int position = 0, ready = 0;
        int count = 0, pendingKick = 0, confirmedKicks = 0;
        long groupStartedAt = 0;
        foreach (var line in lines)
        {
            if (line.Time < dispatched) continue;
            string text = Body(line.Text);
            // Nested map routes emit unscoped script-end headers. They are not a lifecycle
            // event for this JS and must not establish (or invalidate) a daily rotation.
            bool scriptEnd = text.StartsWith(ScriptEnd, StringComparison.Ordinal);
            if (active && scriptEnd && text.Contains(".json\",", StringComparison.OrdinalIgnoreCase)) continue;
            if (source != null)
            {
                consistentScope &= scope == line.ProcessScope;
                // Only a single daily rotation within this dispatch can change the physical source.
                // Missing scope, a replacement on the same day or a new process cannot bridge files.
                if (source != line.Source)
                {
                    if (rotated || !consistentScope || scope == null || !ProcessStamp.IsMatch(scope) ||
                        !IsNextDailyFile(firstFile, line.DailyFile)) return default;
                    rotated = true;
                    source = line.Source;
                }
                if (rotated && !consistentScope) return default;
            }
            if (TryGroupEvent(text, 0, out var evt))
            {
                if (evt.Kind == BgiGroupEventKind.Start)
                {
                    if (source != null || line.Time - dispatched > dispatchWindowMs ||
                        !string.Equals(evt.Name, group, StringComparison.OrdinalIgnoreCase)) return default;
                    source = line.Source;
                    firstFile = line.DailyFile;
                    scope = line.ProcessScope;
                    groupStartedAt = line.Time;
                    continue;
                }
                if (source == null) continue;
                if (!string.Equals(evt.Name, group, StringComparison.OrdinalIgnoreCase)) return default;
                if (evt.Kind != BgiGroupEventKind.Finish || !done)
                    return new(0, false, false, false, false, groupStartedAt, GroupEnded: true)
                    {
                        HostFailure = host && !canceled && evt.Kind == BgiGroupEventKind.Fail &&
                            evt.Result.Equals("Failed", StringComparison.OrdinalIgnoreCase) ? BgiCoopHostFailure.Group : BgiCoopHostFailure.None
                    };
                return new(position, route, position != 0 && home, all, host && full && home, groupStartedAt,
                    GroupEnded: true, ConfirmedHostKicks: confirmedKicks);
            }
            if (source == null) continue;
            if (IsCoopStop(text) || text.StartsWith("程序版本", StringComparison.Ordinal))
                return new(0, false, false, false, false, groupStartedAt, GroupEnded: true);
            if (text.StartsWith(ScriptStart, StringComparison.Ordinal))
            {
                if (active) return default;
                if (text.AsSpan(ScriptStart.Length).Trim().SequenceEqual(CoopScript))
                {
                    if (done) return default;
                    active = true;
                }
                continue;
            }
            if (!active) continue;
            if (line.ProhibitionSequence > 0 && IsCoopProhibition(text))
                return new(0, false, false, false, false, groupStartedAt, GroupEnded: true)
                { Prohibition = new(line.ProhibitionSequence, line.Text) };
            if (text.StartsWith("执行脚本时发生异常", StringComparison.Ordinal))
                return new(0, false, false, false, false, groupStartedAt, GroupEnded: true)
                { HostFailure = host && !canceled && !CancellationException.IsMatch(text)
                    ? BgiCoopHostFailure.Script : BgiCoopHostFailure.None };
            if (scriptEnd && text.AsSpan(ScriptEnd.Length).TrimStart().StartsWith(CoopScript + ",", StringComparison.Ordinal))
            {
                if (canceled && !all && confirmedKicks == 0)
                    return new(0, false, false, false, false, groupStartedAt, GroupEnded: true) { RosterCanceled = true };
                if (home && (position != 0 || host && full))
                    return new(position, route, position != 0, all, host, groupStartedAt,
                        GroupEnded: true, ConfirmedHostKicks: confirmedKicks);
                done = true;
                active = false;
                continue;
            }
            var entry = GuestTarget.Match(text);
            if (entry.Success)
            {
                if (position != 0 || host || entry.Groups["uid"].Value != hostUid) return default;
                target = true;
                searched = false;
            }
            if (target && text == GuestSearch) searched = true;
            var joined = GuestJoined.Match(text);
            if (target && searched && joined.Success)
            {
                if (position != 0) return default;
                position = joined.Groups["pos"].ValueSpan[0] - '0';
            }
            if (position != 0 && text.EndsWith(GuestRouteEnd, StringComparison.Ordinal)) route = true;
            if (route && position != 0 && !home && IsGuestHolding(text)) holding = true;
            if (position != 0 && text == ExplicitReturn)
                return new(position, route, true, false, false, groupStartedAt);
            if (text == HostStart)
            {
                if (target || host) return default;
                host = true;
            }
            if (host && !all && StrictCancellation(text)) canceled = true;
            // 跑图时的房主人数可核实刚才的踢人。只认可同一脚本内预期的一人变化，
            // 不以跑图日志发起踢人，也不使用其他世界的队伍人数。
            if (pendingKick is 2 or 3 && !canceled && CoopRunEvidence.Match(text) is { Success: true } context &&
                context.Groups["host"].Success)
            {
                int remaining = context.Groups["players"].ValueSpan[0] - '0';
                if (remaining == count - 1) confirmedKicks |= 1 << pendingKick;
                if (remaining != count) pendingKick = 0;
            }
            if (host && HostPlayerCount.Match(text) is { Success: true } detected)
            {
                int current = detected.Groups["count"].ValueSpan[0] - '0';
                if (pendingKick != 0 && current == count - 1) confirmedKicks |= 1 << pendingKick;
                pendingKick = 0;
                count = current;
                if (count == 4) full = true;
            }
            var player = ReadyPosition.Match(text);
            if (full && player.Success) ready |= 1 << (player.Groups["pos"].ValueSpan[0] - '0');
            if (full && text == AllReady && ready == 28) all = true;
            if (all && count is >= 2 and <= 4 && HostKick.Match(text) is { Success: true } kick)
            {
                int original = kick.Groups["pos"].ValueSpan[0] - '0';
                if (count == 6 - original && confirmedKicks == ((1 << original) - 4)) pendingKick = original;
            }
            if (host && pendingKick == 4 && count == 2 && text == Solo) confirmedKicks |= 1 << 4;

            if ((route || full) && text is Solo or ExplicitReturn)
            {
                home = true;
                holding = false;
            }
            else if (OtherPosition.IsMatch(text)) home = false;
        }
        // Returning to 0P confirms the last kick, but does not complete the host script.
        return active && (!home || host && confirmedKicks != 0) ? new(position, route, false, all, false, groupStartedAt, holding,
            ConfirmedHostKicks: confirmedKicks, GuestApplying: target && !host && position == 0) : default;
    }
}
