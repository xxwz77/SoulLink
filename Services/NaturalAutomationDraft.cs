using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SoulLink.Models;

namespace SoulLink.Services;

/// <summary>Local, closed grammar. Never executes, persists, or emits arbitrary commands.</summary>
internal static partial class NaturalAutomationDraft
{
    internal const int MaxText = 420;
    private const int MaxBranches = 12;
    internal sealed record Target(string Id, string User, string Caption);
    internal enum BgiKind { ScriptGroup, OneDragon }

    internal sealed record ClarificationChoice(string Label, string? AccountProbe = null, Target? Account = null,
        string? TaskName = null, BgiKind? TaskKind = null);
    internal sealed record Clarification(string Question, ClarificationChoice[] Choices);
    internal sealed record Catalog(IReadOnlyList<string> ScriptGroups, IReadOnlyList<string> OneDragon);
    internal sealed record Shortcut(string Id, string Name, bool StopBgiFirst = false, bool CloseGenshin = false,
        int StopWaitSeconds = 0, string QueueMode = "");
    internal sealed record ShortcutSlot(TimeOnly Time, Shortcut Action);
    internal sealed record BgiSlot(TimeOnly Time, string Name, BgiKind Kind);
    internal sealed record Plan(DateOnly? Date, TimeOnly[] Times, Target[] Accounts, string? Group, string[] Groups,
        ShortcutSlot[]? Shortcuts = null, BgiKind BgiTask = BgiKind.ScriptGroup, bool AssumedLocalClock = false,
        Condition? When = null, BgiSlot[]? BgiSlots = null)
    {
        internal string Preview
        {
            get
            {
                if (Shortcuts is { } slots)
                {
                    var list = slots.Select(slot => slot.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                        " → " + slot.Action.Name);
                    return "每天 · " + Accounts[0].User + "（本机时间，错过不补跑）\n" + string.Join("\n", list)
                        + "\n同一流程内各时刻独立，不要求上一任务完成。沿用所选快捷动作的设置，不新增停止动作。"
                        + "\n若主控到点仍在等待上次调用返回，本次可能错过。草稿不会启用或执行。";
                }
                if (When is { } condition)
                {
                    var target = Accounts[0];
                    var task = Group == null ? "启动 BetterGI" : "提交 " + KindName(BgiTask) + "「" + Groups[0] + "」";
                    return $"{target.Caption}（{target.User}） · {condition.Describe()} → {task}"
                        + "\n采用现有账号状态触点，条件即时判断，不记住已经离开的状态；未知状态不视作成立。"
                        + "\n不是定时草稿，不代表任务已完成。请审查后保存为未启用。";
                }
                if (BgiSlots is { } jobs)
                {
                    var target = Accounts[0];
                    return $"每天 · {target.Caption}（{target.User}，本机时间，错过不补跑）\n"
                        + string.Join("\n", jobs.Select(job => $"{FormatClock(job.Time)} → {KindName(job.Kind)}「{job.Name}」"))
                        + "\n各时刻独立触发。草稿以停用状态打开。"
                        + (AssumedLocalClock ? "\n未注明上午或下午的时刻按 24 小时制显示。" : "");
                }
                var dates = Date is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "（仅一次）" : "每天";
                var times = string.Join("、", Times.Select(t => t.ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
                var action = Group == null ? "启动 BetterGI" : "提交 BetterGI " + KindName(BgiTask);
                var people = Accounts.Select((a, i) => (a.Caption == a.User ? a.User : $"{a.Caption} ({a.User})")
                    + (Group == null ? "" : $" → {Groups[i]}"));
                return $"{dates} {times}（本机时间，错过不补跑）\n{action}：{string.Join("、", people)}"
                    + (AssumedLocalClock ? "\n未写上午或下午，预览按 24 小时制理解；若指下午，可直接在原句加「下午」。" : "")
                    + (Group == null ? "" : "\n提交成功不表示任务已完成。");
            }
        }

        // Review exact canonical ids, times and names again immediately before opening.
        internal bool SameAs(Plan other) => Date == other.Date && Group == other.Group &&
            BgiTask == other.BgiTask && AssumedLocalClock == other.AssumedLocalClock && When == other.When && Times.SequenceEqual(other.Times) && Accounts.SequenceEqual(other.Accounts) &&
            Groups.SequenceEqual(other.Groups, StringComparer.Ordinal) &&
            (Shortcuts ?? []).SequenceEqual(other.Shortcuts ?? []) &&
            (BgiSlots ?? []).SequenceEqual(other.BgiSlots ?? []);
    }

    private const string DateToken = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    private const string EnHead = @"(?:start|run)\s+(?:bettergi|bgi)\b(?:\s+(?:config(?:uration)?\s+)?group\s*""[^""]+"")?";
    private const string ZhHead = @"(?:启动|运行|执行)\s*(?:配置组|bettergi|bgi).*?";
    private static TimeSpan MatchTimeout => TimeSpan.FromMilliseconds(100);
    private static Regex R(string p) => new(p, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex[] Forms =
    [
        R(@"\A(?:请\s*)?(?:每天|每日)\s*(?<time>.+?)(?:\s*(?:为|给)\s*(?<acct>.+?))?\s*(?<action>" + ZhHead + @")\z"),
        R(@"\A(?:请\s*)?(?<date>" + DateToken + @")\s+(?<time>.+?)(?:\s*(?:为|给)\s*(?<acct>.+?))?\s*(?<action>" + ZhHead + @")\z"),
        R(@"\A(?:please\s+)?(?:every\s+day|daily)\s+at\s+(?<time>.+?)(?:\s+for\s+(?<acct>.+?))?\s+(?<action>" + EnHead + @")(?:\s+for\s+(?<after>.+))?\z"),
        R(@"\A(?:please\s+)?on\s+(?<date>" + DateToken + @")\s+at\s+(?<time>.+?)(?:\s+for\s+(?<acct>.+?))?\s+(?<action>" + EnHead + @")(?:\s+for\s+(?<after>.+))?\z"),
        R(@"\A(?:please\s+)?(?<action>" + EnHead + @")(?:\s+for\s+(?<acct>.+?))?\s+(?:every\s+day|daily)\s+at\s+(?<time>.+)\z"),
        R(@"\A(?:please\s+)?(?<action>" + EnHead + @")(?:\s+for\s+(?<acct>.+?))?\s+on\s+(?<date>" + DateToken + @")\s+at\s+(?<time>.+)\z")
    ];
    private static readonly Regex Sequencing = R(@"→|->|完成后|完成再|之后再|依次|然后|先.+(?:再|后)\s*(?:启动|运行|执行)|\b(?:then|after)\b");
    private static readonly Regex ShortcutHeader = R(
        @"\A(?:(?:每天|每日)(?:\s*(?:为|给)\s*(?<acct>[^:：]+?))?|(?:every\s+day|daily)(?:\s+for\s+(?<acct>[^:：]+?))?)\s*[:：]\s*(?<slots>.+)\z");
    private static readonly Regex ShortcutEntry = R(
        @"\A(?<time>.+?)\s*(?:(?:执行|运行)\s*快捷动作|(?:run|execute)\s+(?:shortcut\s+)?action)\s*""(?<name>[^""]{1,120})""\z");
    private static readonly Regex Separator = R(@"\s*(?:[,，、]|\band\b|和|及)\s*");
    internal static bool TryPlan(string text, IReadOnlyList<Target> configured, string? selectedId,
        Func<Target, IReadOnlyList<string>> readGroups, DateTime now, out Plan? plan, out string error,
        Func<Target, IReadOnlyList<Shortcut>>? readShortcuts = null, Func<Target, Catalog>? readCatalog = null,
        IReadOnlyList<ClarificationChoice>? answers = null, Action<Clarification>? ask = null)
    {
        plan = null;
        error = "";
        var raw = text.Trim();
        if (raw.Length is 0 or > MaxText || raw.Any(char.IsControl))
        { error = "请输入不超过 420 字的单句。 Enter one sentence (max 420 characters)."; return false; }

        // Only translate quote markers and full-width time punctuation/digits.
        // Do not normalize, trim internally, or otherwise rewrite configured identities.
        var input = NormalizePrompt(raw);
        try
        {
            var shortcutForm = ShortcutHeader.Match(input);
            if (shortcutForm.Success)
                return TryShortcutPlan(shortcutForm, configured, selectedId, readShortcuts, out plan, out error, answers, ask);
            var disposition=ConditionalRequest(input,out var condition,out var conditionalAction,out var why);
            if (disposition==ParseDisposition.Parsed)
                return TryMakeConditionPlan(condition,conditionalAction,configured,selectedId,readGroups,readCatalog,out plan,out error,answers,ask);
            if (disposition==ParseDisposition.Rejected) { error=why; return false; }
            var outsideQuotes = string.Join(' ', input.Split('"').Where((_, i) => i % 2 == 0));
            if (Sequencing.IsMatch(outsideQuotes))
            {
                error = "未生成草稿：各自到点的任务可以独立定时。需要等上一项完成或抢占的任务必须另设依赖。 Multi-action timelines with preemption or completion dependencies require a separate mode.";
                return false;
            }
            var slots = ReadDailyBgiSlots(input, now);
            if (slots != null)
                return TryDailyBgiPlan(slots, configured, selectedId, readGroups, readCatalog,
                    out plan, out error, answers, ask);
            var form = Forms.Select(f => f.Match(input)).FirstOrDefault(m => m.Success);
            DateOnly? date;
            string when, accountText, action;
            if (form != null)
            {
                if (form.Groups["acct"].Success && form.Groups["after"].Success)
                { error = Unsupported(); return false; }
                accountText = form.Groups["acct"].Success ? form.Groups["acct"].Value : form.Groups["after"].Value;
                when = form.Groups["time"].Value;
                action = form.Groups["action"].Value;
                date = null;
                if (form.Groups["date"].Success)
                {
                    if (!DateOnly.TryParseExact(form.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                    { error = "日期无效，请用 yyyy-MM-dd。 Use a valid ISO date."; return false; }
                    date = day;
                }
            }
            else if (!ReadFlexible(input, now, out when, out action, out accountText, out date))
            { error = Unsupported(); return false; }
            if (!ReadAction(action, out var intent, allowBareTask: form == null))
            { error = Unsupported(); return false; }

            // Restrict full-width conversion to the time expression.
            when = NormalizeTime(when);
            var times = new List<TimeOnly>();
            var seenTimes = new HashSet<TimeOnly>();
            bool assumedClock = false;
            foreach (var part in Separator.Split(when))
            {
                if (!ParseClock(part.Trim(), out var time, out var ambiguous, allowUnqualified: intent.Name != null || accountText.Trim().Length > 0))
                {
                    error = ambiguous
                        ? "这个时刻是凌晨/上午，还是下午/晚上？例如输入「凌晨4点钟」「下午4点钟」或 04:00、16:00。"
                        : "时刻无效。可用「凌晨4点5分6秒」、04:05:06 或 4:05 PM（分、秒为 0–59）。";
                    return false;
                }
                assumedClock |= ambiguous;
                if (!seenTimes.Add(time)) { error = "时刻重复，请只保留一次。 Times must be distinct."; return false; }
                if (date is { } day)
                {
                    var local = day.ToDateTime(time);
                    if (local <= now)
                    { error = "一次性时刻必须在将来。 One-time requests must be in the future."; return false; }
                    if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
                    { error = "该时刻遇到夏令时切换，请选一个明确、不重复的本地时刻。 Choose an unambiguous local time."; return false; }
                }
                if (times.Count==MaxBranches)
                { error = "一份草稿最多 12 个时刻。 A draft supports at most 12 times."; return false; }
                times.Add(time);
            }

            if (!ResolveTargets(accountText, configured, selectedId, out var accounts, answers, ask))
            {
                string label = accountText.Trim().Trim('"');
                var matches = configured.Where(a => a.User.Equals(label, StringComparison.OrdinalIgnoreCase) ||
                    a.Caption.Equals(label, StringComparison.OrdinalIgnoreCase)).Select(a => a.User).Take(5).ToArray();
                error = matches.Length > 1
                    ? $"「{label}」匹配多个账号，请指定用户名（{string.Join("、", matches)}）。"
                    : "找不到唯一的目标账号。请用准确账号、唯一备注或当前账号；多个账号用「、」分隔。 Choose exact, unambiguous accounts.";
                return false;
            }
            if (accounts.Count * times.Count > MaxBranches)
            { error = "一份草稿最多 12 个「账号 × 时刻」。 A draft supports at most 12 account/time combinations."; return false; }

            if (!ResolveTask(intent, accounts, readGroups, readCatalog, out var groupValues, out var kind, out error, answers, ask))
                return false;
            plan = new(date, times.Order().ToArray(), accounts.ToArray(), intent.Name, groupValues, BgiTask: kind, AssumedLocalClock: assumedClock);
            return true;
        }
        catch (RegexMatchTimeoutException)
        { error = "句式太复杂，请按示例简化。 Use a shorter supported request."; return false; }
    }

    private static string NormalizePrompt(string raw) =>
        raw.Replace('“', '"').Replace('”', '"').Replace('「', '"').Replace('」', '"').TrimEnd('。', '.', '！', '!');

    private static string NormalizeTime(string when) =>
        new(when.Select(c => c is >= '０' and <= '９' ? (char)(c - '０' + '0') : c == '：' ? ':' : c).ToArray());

    // Resolve without reading unrelated accounts' actions. The editor snapshots this target on the UI thread.
    internal static Target? ShortcutTarget(string text, IReadOnlyList<Target> configured, string? selectedId,
        IReadOnlyList<ClarificationChoice>? answers = null)
    {
        if (text.Length is 0 or > MaxText) return null;
        try
        {
            var form = ShortcutHeader.Match(NormalizePrompt(text.Trim()));
            return form.Success && ResolveTargets(form.Groups["acct"].Value.Trim(), configured, selectedId, out var matches, answers)
                && matches.Count == 1 ? matches[0] : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static bool TryShortcutPlan(Match form, IReadOnlyList<Target> configured, string? selectedId,
        Func<Target, IReadOnlyList<Shortcut>>? readShortcuts, out Plan? plan, out string error,
        IReadOnlyList<ClarificationChoice>? answers, Action<Clarification>? ask)
    {
        plan = null;
        error = "";
        if (!ResolveTargets(form.Groups["acct"].Value.Trim(), configured, selectedId, out var targets, answers, ask) || targets.Count != 1)
        { error = "分时快捷动作需要一个唯一账号。 Choose one unambiguous account for timed shortcuts."; return false; }
        if (readShortcuts == null)
        { error = "未提供所选账号的现有快捷动作。 No saved shortcut catalogue was supplied."; return false; }

        var clauses = SplitSlots(form.Groups["slots"].Value);
        if (clauses.Count is < 2 or > MaxBranches)
        { error = "请明确写出 2 到 12 个「时刻 + 快捷动作」项，以分号或逗号分隔。 Supply 2–12 explicit time/action pairs separated by semicolons or commas."; return false; }

        var choices = readShortcuts(targets[0]);
        var slots = new List<ShortcutSlot>();
        foreach (var clause in clauses)
        {
            var entry = ShortcutEntry.Match(clause);
            if (!entry.Success || !ParseClock(NormalizeTime(entry.Groups["time"].Value.Trim()), out var time)
                || slots.Any(slot => slot.Time == time))
            { error = "请使用明确、不重复的时刻和带引号的现有快捷动作名。 Use distinct times and quoted existing shortcut names."; return false; }
            string name = entry.Groups["name"].Value;
            if (name.Trim() != name || name.Length == 0)
            { error = "请输入快捷动作的准确名称。 Use the exact saved shortcut name."; return false; }
            var matches = choices.Where(action => string.Equals(action.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Id) || choices.Count(a => a.Id == matches[0].Id) != 1)
            { error = "这个账号找不到唯一同名的单项快捷动作。 A unique single shortcut must already exist for this account."; return false; }
            slots.Add(new(time, matches[0]));
        }
        var sorted = slots.OrderBy(item => item.Time).ToArray();
        plan = new(null, sorted.Select(item => item.Time).ToArray(), targets.ToArray(), null, [], sorted);
        return true;
    }

    private static List<string> SplitSlots(string text)
    {
        var pieces = new List<string>();
        bool quoted = false;
        int start = 0;
        for (int i = 0; i < text.Length; ++i)
        {
            if (text[i] == '"') quoted = !quoted;
            else if (!quoted && text[i] is ';' or '；' or ',' or '，' or '、')
            {
                pieces.Add(text[start..i].Trim());
                start = i + 1;
            }
        }
        if (!quoted) pieces.Add(text[start..].Trim());
        else pieces.Clear();
        return pieces;
    }

    private static string Unsupported() => "请用一句话说明时刻和 BetterGI 要做的事，例如「下午4点帮我启动 BGI 的启动任务」。"
        + " 也可用明确的账号状态，不支持立即执行、任意命令、通知或未核实条件。 No immediate run, arbitrary commands, notifications, or unverified states.";

    private static bool IsGroupName(string n) => n.Length is > 0 and <= 120 && n.Trim() == n &&
        !n.StartsWith('-') && !n.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c));

    private static bool ResolveTargets(string input, IReadOnlyList<Target> all, string? selectedId, out List<Target> results,
        IReadOnlyList<ClarificationChoice>? answers = null, Action<Clarification>? ask = null)
    {
        results = [];
        // Quoted account names may contain list separators; unquoted separators introduce multiple accounts.
        var words = new List<string>();
        var i = 0;
        while (i < input.Length)
        {
            while (i < input.Length && char.IsWhiteSpace(input[i])) ++i;
            if (i == input.Length) break;
            if (input[i] == '"')
            {
                int close = input.IndexOf('"', i+1);
                if (close <= i + 1) return false;
                words.Add(input[(i+1)..close]);
                i = close + 1;
                var separator = Separator.Match(input, i);
                if (i < input.Length)
                {
                    if (!separator.Success || separator.Index != i) return false;
                    i += separator.Length;
                    if (i == input.Length) return false;
                }
            }
            else
            {
                var separator = Separator.Match(input, i);
                int end = separator.Success ? separator.Index : input.Length;
                var word = input[i..end].Trim();
                if (word.Contains('"')) return false;
                words.Add(word);
                i = separator.Success ? end + separator.Length : end;
                if (separator.Success && i == input.Length) return false;
            }
        }

        if (words.Count == 0) words.Add("");
        if (words.Count > MaxBranches || words.Count > 1 && words.Any(string.IsNullOrWhiteSpace)) return false;
        foreach (var probe in words)
        {
            bool selected = probe.Length == 0 || probe is "当前账号" or "所选账号" or "当前会话" ||
                probe.Equals("the selected account", StringComparison.OrdinalIgnoreCase) ||
                probe.Equals("current account", StringComparison.OrdinalIgnoreCase) ||
                probe.Equals("selected account", StringComparison.OrdinalIgnoreCase);
            var candidates = all.Where(a => selected ? a.Id == selectedId :
                a.User.Equals(probe, StringComparison.OrdinalIgnoreCase) ||
                a.Caption.Equals(probe, StringComparison.OrdinalIgnoreCase)).ToArray();
            var answered = answers?.LastOrDefault(answer => answer.Account != null &&
                string.Equals(answer.AccountProbe, probe, StringComparison.OrdinalIgnoreCase));
            Target chosen;
            if (answered is not null)
            {
                if (!candidates.Contains(answered.Account!)) return false;
                chosen = answered.Account!;
            }
            else if (candidates.Length == 1)
                chosen = candidates[0];
            else
            {
                if (candidates.Length > 1 && ask != null)
                {
                    var alreadySelected = results;
                    var options = candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate.Id) &&
                        !string.IsNullOrWhiteSpace(candidate.User) &&
                        candidate.User == SessionService.BareName(candidate.User).Trim() &&
                        all.Count(item => item.Id == candidate.Id) == 1 &&
                        all.Count(item => item.User.Equals(candidate.User, StringComparison.OrdinalIgnoreCase)) == 1 &&
                        !alreadySelected.Any(item => item.Id == candidate.Id)).Take(MaxBranches)
                        .Select(candidate => new ClarificationChoice(candidate.User, AccountProbe: probe, Account: candidate))
                        .ToArray();
                    if (options.Length > 0)
                        ask(new($"「{probe}」对应哪个账号？", options));
                }
                return false;
            }
            if (string.IsNullOrWhiteSpace(chosen.Id) || string.IsNullOrWhiteSpace(chosen.User) ||
                chosen.User != SessionService.BareName(chosen.User).Trim() ||
                all.Count(a => a.Id == chosen.Id) != 1 ||
                all.Count(a => SessionService.BareName(a.User).Equals(chosen.User, StringComparison.OrdinalIgnoreCase)) != 1 ||
                results.Any(a => a.Id == chosen.Id)) return false;
            results.Add(chosen);
        }
        return results.Count > 0;
    }

    internal static AutomationFlow ToFlow(Plan plan, DateTime now)
    {
        if (plan.When != null) return ToConditionFlow(plan, now);
        if (plan.Shortcuts is { } shortcuts)
            return ToShortcutFlow(plan.Accounts[0], shortcuts, now);
        var flow = new AutomationFlow
        {
            AccountId = plan.Accounts[0].Id,
            Name = plan.BgiSlots != null ? "分时执行 BetterGI" :
                plan.Group == null ? "定时启动 BetterGI" : "定时执行 BetterGI · " + plan.Group,
            AutoName = false,
            Enabled = false,
            Paused = false,
            EngineVersion = 2,
            CreatedAt = now
        };
        int branch = 0;
        var branches = plan.BgiSlots is { } bgiSlots
            ? bgiSlots.Select(slot => (Clock: slot.Time, Account: plan.Accounts[0], Name: (string?)slot.Name, Kind: slot.Kind))
            : plan.Times.SelectMany(clock => plan.Accounts.Select((account, i) =>
                (Clock: clock, Account: account, Name: plan.Group == null ? null : plan.Groups[i], Kind: plan.BgiTask)));
        foreach (var (clock, account, taskName, taskKind) in branches)
        {
            var tick = Node(FlowNodeType.TrigSchedule, 40);
            tick.Logic = FlowLogicOp.LD;
            tick.Set("recurrence", plan.Date.HasValue ? "once" : "daily");
            tick.Set("time", clock.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            tick.Set("catchUpHours", "0");
            if (plan.Date is { } day) tick.Set("startDate", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var actionType = taskName == null ? FlowNodeType.ActStartBgi
                : taskKind == BgiKind.OneDragon ? FlowNodeType.ActStartOneDragon : FlowNodeType.ActStartGroups;
            var action = Node(actionType, 160);
            // Explicit even for the flow owner, so changing owner in the editor
            // cannot silently retarget a generated action.
            action.Set("user", account.User);
            if (taskName != null) action.Set(taskKind == BgiKind.OneDragon ? "name" : "groups", taskName);
            var end = Node(FlowNodeType.ActEndFlow, 280);
            end.DayBoundaryHour = 0;
            if (FlowGraphRules.Connect(flow, tick, action, null, out _) != EdgeConnectResult.Added ||
                FlowGraphRules.Connect(flow, action, end, null, out _) != EdgeConnectResult.Added)
                throw new InvalidOperationException("无法安全连接草稿节点。");
            ++branch;

            FlowNode Node(FlowNodeType type, double y)
            {
                var def = FlowNodeCatalog.Get(type) ?? throw new InvalidOperationException("缺少草稿模块。");
                var node = new FlowNode { Type = type, Kind = def.Kind, X = 40 + (branch % 4) * 270, Y = y + (branch / 4) * 360 };
                foreach (var param in def.Params) node.Set(param.Key, param.Default);
                flow.Nodes.Add(node);
                return node;
            }
        }
        return flow;
    }

    private static AutomationFlow ToShortcutFlow(Target target, ShortcutSlot[] slots, DateTime now)
    {
        var flow = new AutomationFlow
        {
            AccountId = target.Id, Name = "分时执行快捷动作", AutoName = false,
            Enabled = false, Paused = false, EngineVersion = 2, CreatedAt = now
        };
        var root = Node(FlowNodeType.CondTimeRange, 40, 40);
        root.Set("from", "00:00:00");
        root.Set("to", "23:59:59.9999999");
        root.Set("latch", "false");
        root.BranchMode = FlowBranchMode.Parallel;
        int branch = 0;
        foreach (var slot in slots)
        {
            double x = 40 + (branch % 4) * 270, y = 178 + (branch / 4) * 280;
            var clock = Node(FlowNodeType.TrigSchedule, x, y);
            clock.Set("recurrence", "daily");
            clock.Set("time", slot.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            clock.Set("catchUpHours", "0");
            var action = Node(FlowNodeType.ActRunAction, x, y + 120);
            action.Set("user", target.User);
            action.Set("actionId", slot.Action.Id);
            // Connect converts the clock contact to AND under the always-open parallel anchor.
            // Never infer an END, a stop step, an ordering edge, or settings on the saved shortcut.
            Join(root, clock);
            Join(clock, action);
            ++branch;
        }
        return flow;

        FlowNode Node(FlowNodeType type, double x, double y)
        {
            var definition = FlowNodeCatalog.Get(type) ?? throw new InvalidOperationException("缺少草稿模块。");
            var node = new FlowNode { Type = type, Kind = definition.Kind, X = x, Y = y };
            foreach (var param in definition.Params) node.Set(param.Key, param.Default);
            flow.Nodes.Add(node);
            return node;
        }
        void Join(FlowNode from, FlowNode to)
        {
            if (FlowGraphRules.Connect(flow, from, to, null, out _) != EdgeConnectResult.Added)
                throw new InvalidOperationException("无法安全连接分时草稿节点。");
        }
    }

}
