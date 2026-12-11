using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace SoulLink.Services;

internal static partial class NaturalAutomationDraft
{
    private sealed record Intent(string? Name, BgiKind? Kind);
    private static string KindName(BgiKind kind) => kind == BgiKind.OneDragon ? "一条龙" : "配置组";
    private const string Arabic = "[0-9０-９]{1,2}";
    private const string Numbers = "(?:" + Arabic + "|[零〇一二两三四五六七八九十]{1,3})";
    private const string Prefix = @"(?:(?<prefix>上午|早上|清晨|中午|下午|傍晚|晚上|凌晨)\s*)?";
    private const string Suffix = @"(?:\s*(?<suffix>am|pm|a\.m\.?|p\.m\.?))?";
    private const string ClockDetail =
        @"(?<colon>[:：])\s*(?<m>[0-9０-９]{2})(?:\s*[:：]\s*(?<s>[0-9０-９]{2}))?"
        + @"|(?<hour>点钟|点|时)\s*(?:(?<half>半)|(?<min>" + Numbers + @")\s*(?:分|(?![0-9０-９零〇一二两三四五六七八九十秒])))?"
        + @"(?:\s*(?<second>" + Numbers + @")\s*秒)?";
    private static readonly Regex Clock = R(@"\A" + Prefix + "(?<h>" + Numbers + @")\s*(?:" + ClockDetail + ")?" + Suffix + @"\z");
    private static readonly Regex FindClock = R(@"(?<![a-z0-9０-９:：])" + Prefix + Numbers
        + @"\s*(?:" + ClockDetail + ")" + Suffix + @"(?![0-9０-９:：])");
    private const string Verb = @"(?:开始\s*)?(?:跑起来|跑一下|跑一趟|启动|运行|执行|打开|跑|(?:start|run|launch|execute)\b)";
    private const string KindLabel = @"(?:一条龙(?:方案)?|配置组|one[\s-]+dragon\b|(?:configuration\s+|config\s+)?group\b)";
    private static readonly Regex Lead = R(@"\A(?:(?:请(?:帮我)?|帮我|麻烦(?:帮我)?|到点(?:就)?|的时候|时(?:就)?|就|在|到|每天|每日|每晚|每早|每天都)\s*|(?:please|daily|every\s+day|at)\b\s*)+");
    private static readonly Regex Trail = R(@"(?:(?:每天|每日|的时候|时|吧|一下)\s*|\s+(?:please|daily|every\s+day|at)\b)+\z");
    private static readonly Regex Relative = R(@"\A(?:请\s*)?(?<day>今天|明天|today\b|tomorrow\b)\s*");
    private static readonly Regex LeadAction = R(@"\A" + Verb + @"\s*");
    private static readonly Regex TrailAction = R(@"\s*" + Verb + @"(?:一下)?\z");
    private static readonly Regex Product = R(@"\A(?:bettergi|bgi)(?![a-z])\s*(?:的\s*)?");
    private static readonly Regex LeadKind = R(@"\A(?<kind>" + KindLabel + @")(?:\s*(?:叫做|叫|名为|named\b|called\b))?\s*");
    private static readonly Regex TrailKind = R(@"(?:\s*(?:这个|这项)\s*)?(?:(?:bettergi|bgi)\s*)?(?<kind>" + KindLabel + @")\z");
    private static readonly Regex LeadTask = R(@"\A(?:任务|task\b)(?:\s*(?:叫做|叫|名为|named\b|called\b))?\s*");
    private static readonly Regex TrailTask = R(@"(?:这个|这项)?任务\z|\s+task\z");
    private static readonly Regex LeadAccount = R(@"\A(?:给|为|帮|for\b)\s*(?<account>.+?)\s*(?=" + Verb + @"|把)");
    private static readonly Regex TrailAccount = R(@"(?:\bfor\b|\s(?:给|为))\s*(?<account>.+)\z");
    private static readonly Regex AccountBeforeDaily = R(@"\A(?:请\s*)?(?<account>" + ScopeToken + @")\s*(?:每天|每日)\z");
    private static readonly Regex BareTaskClause = R(@"[,，、;；。！？!?]|忙就|忙着|跳过|再试|跑完|通知|提醒|先别|不要|不运行|不执行|\b(?:skip|retry|notify|remind)\b");
    private sealed record SpokenBgiSlot(string Clock, string Account, Intent Task);

    private static SpokenBgiSlot[]? ReadDailyBgiSlots(string text, DateTime now)
    {
        if (!DailyPrefix.IsMatch(text)) return null;
        var clauses = SplitSlots(text);
        if (clauses.Count < 2) return null;
        var result = new List<SpokenBgiSlot>();
        foreach (var clause in clauses)
        {
            if (!ReadFlexible(clause, now, out var clock, out var action, out var account, out var date) ||
                date != null || !ReadAction(action, out var task, allowBareTask: true) || task.Name == null)
                return null;
            result.Add(new(clock, account, task with { Kind = task.Kind ?? BgiKind.ScriptGroup }));
        }
        return result.ToArray();
    }

    private static bool TryDailyBgiPlan(SpokenBgiSlot[] requests, IReadOnlyList<Target> configured, string? selectedId,
        Func<Target, IReadOnlyList<string>> readGroups, Func<Target, Catalog>? readCatalog,
        out Plan? plan, out string error, IReadOnlyList<ClarificationChoice>? answers, Action<Clarification>? ask)
    {
        plan = null;
        if (requests.Length > MaxBranches)
        { error = "一份草稿最多 12 个时刻。"; return false; }
        if (!ResolveTargets(requests[0].Account, configured, selectedId, out var targets, answers, ask) || targets.Count != 1)
        { error = "分时 BetterGI 草稿需要一个唯一账号。"; return false; }
        foreach (var scope in requests.Skip(1).Select(request => request.Account).Where(account => account.Length > 0))
            if (!ResolveTargets(scope, configured, selectedId, out var explicitTargets, answers, ask) ||
                explicitTargets.Count != 1 || explicitTargets[0] != targets[0])
            { error = "同一份分时 BetterGI 草稿需要使用同一个账号。"; return false; }

        var slots = new List<BgiSlot>();
        bool assumedClock = false;
        string period = "";
        var catalog = readCatalog?.Invoke(targets[0]) ?? new Catalog(readGroups(targets[0]), []);
        foreach (var request in requests)
        {
            var time = NormalizeTime(request.Clock);
            var form = Clock.Match(time);
            if (form.Groups["prefix"].Success) period = form.Groups["prefix"].Value;
            else if (!form.Groups["suffix"].Success && form.Groups["hour"].Success && period.Length > 0)
                time = period + time;
            else period = "";
            if (!ParseClock(time, out var clock, out var assumed, allowUnqualified: true) ||
                slots.Any(slot => slot.Time == clock))
            { error = "请提供有效且不重复的时刻，例如上午四点、05:00 或下午五点。"; return false; }
            assumedClock |= assumed;
            if (!ResolveTask(request.Task, targets, readGroups, _ => catalog, out var names, out var kind,
                out error, answers, ask)) return false;
            slots.Add(new(clock, names[0], kind));
        }
        var sorted = slots.OrderBy(slot => slot.Time).ToArray();
        plan = new(null, sorted.Select(slot => slot.Time).ToArray(), targets.ToArray(), null, [],
            AssumedLocalClock: assumedClock, BgiSlots: sorted);
        error = "";
        return true;
    }

    private static bool ReadFlexible(string input, DateTime now, out string when, out string action,
        out string account, out DateOnly? date)
    {
        when=action=account="";
        date=null;
        var masked=HideQuoted(input);
        if (masked == null) return false;
        var found=FindClock.Matches(masked).Take(2).ToArray();
        if (found.Length!=1) return false;
        var match=found[0];
        when=input.Substring(match.Index,match.Length).Trim();
        var head=input[..match.Index].Trim();
        var dailyAccount=AccountBeforeDaily.Match(head);
        if (dailyAccount.Success)
        {
            account=dailyAccount.Groups["account"].Value;
            head="";
        }
        if (head.EndsWith("每晚",StringComparison.Ordinal) && !Clock.Match(when).Groups["prefix"].Success)
            when="晚上"+when;
        if (head.EndsWith("每早",StringComparison.Ordinal) && !Clock.Match(when).Groups["prefix"].Success)
            when="早上"+when;
        var after=input[(match.Index+match.Length)..].Trim();
        // The clock may be to either side of the request. Remove only known
        // connective words; do not discard an arbitrary unparsed clause.
        if (after.StartsWith("的时候",StringComparison.Ordinal)) after=after[3..].TrimStart();
        else if (after.StartsWith("时",StringComparison.Ordinal)) after=after[1..].TrimStart();
        if (head.EndsWith("在",StringComparison.Ordinal) || head.EndsWith("到",StringComparison.Ordinal))
            head=head[..^1].TrimEnd();
        if (head.EndsWith(" at",StringComparison.OrdinalIgnoreCase)) head=head[..^3].TrimEnd();
        action=TrimEdges((head+" "+after).Trim());
        var relative=Relative.Match(action);
        if (relative.Success)
        {
            var day=relative.Groups["day"].Value;
            date=DateOnly.FromDateTime(now).AddDays(day is "明天" || day.Equals("tomorrow",StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            action=TrimEdges(action[relative.Length..]);
        }
        action=TrimEdges(Lead.Replace(action,"",1));
        action=TrimEdges(Trail.Replace(action,"",1));
        var lead=LeadAccount.Match(action);
        if (lead.Success)
        {
            if (account.Length > 0) return false;
            account=lead.Groups["account"].Value.Trim();
            action=action[lead.Length..].Trim();
        }
        else if (HideQuoted(action) is { } outside && TrailAccount.Match(outside) is { Success: true } tail)
        {
            if (account.Length > 0) return false;
            account=action[tail.Groups["account"].Index..].Trim();
            action=action[..tail.Index].TrimEnd();
        }
        return action.Length!=0;
    }

    private static string TrimEdges(string s) => s.Trim().Trim(',', '，', '、').Trim();
    private static string? HideQuoted(string input)
    {
        bool quote=false;
        var masked=input.ToCharArray();
        for (int i=0;i<masked.Length;i++)
        {
            if (masked[i]=='"') { quote=!quote; masked[i]='\u0001'; }
            else if (quote) masked[i]='\u0001';
        }
        return quote ? null : new string(masked);
    }

    private static bool ReadAction(string raw, out Intent intent, bool allowBareTask = false)
    {
        intent=new(null,null);
        var action=TrimEdges(raw);
        var verb=LeadAction.Match(action);
        if (verb.Success) action=action[verb.Length..].Trim();
        else if (action.StartsWith("把",StringComparison.Ordinal) && TrailAction.Match(action) is { Success: true } after)
            action=action[1..after.Index].Trim();
        else return false;

        var product=Product.Match(action);
        if (product.Success) action=action[product.Length..].Trim();
        BgiKind? kind=null;
        var head=LeadKind.Match(action);
        if (head.Success)
        {
            kind=ReadKind(head.Groups["kind"].Value);
            action=action[head.Length..].Trim();
        }
        else if (HideQuoted(action) is { } outside && TrailKind.Match(outside) is { Success: true } tail)
        {
            kind=ReadKind(tail.Groups["kind"].Value);
            action=action[..tail.Index].Trim();
        }

        if (action.Length==0) return product.Success && !kind.HasValue;
        bool quoted=action.Length>=2 && action[0]=='"' && action[^1]=='"';
        // Plain names are supported only for verified catalogue lookup on the scheduling route.
        if (!product.Success && !kind.HasValue && !quoted && (!allowBareTask || BareTaskClause.IsMatch(action))) return false;
        if (!kind.HasValue && product.Success)
        {
            var task=LeadTask.Match(action);
            if (task.Success) action=action[task.Length..].Trim();
            else if (HideQuoted(action) is { } outside && TrailTask.Match(outside) is { Success: true } end)
                action=action[..end.Index].Trim();
        }
        if (action.Length>=2 && action[0]=='"' && action[^1]=='"') action=action[1..^1];
        if (!IsGroupName(action)) return false;
        intent=new(action,kind);
        return true;
    }

    private static BgiKind ReadKind(string text) => text.StartsWith("一条龙",StringComparison.Ordinal) ||
        text.StartsWith("one",StringComparison.OrdinalIgnoreCase) ? BgiKind.OneDragon : BgiKind.ScriptGroup;

    private static bool ResolveTask(Intent intent, IReadOnlyList<Target> targets,
        Func<Target,IReadOnlyList<string>> readGroups, Func<Target,Catalog>? readCatalog,
        out string[] names,out BgiKind kind,out string error,
        IReadOnlyList<ClarificationChoice>? answers = null, Action<Clarification>? ask = null)
    {
        kind=intent.Kind??BgiKind.ScriptGroup;
        names=new string[targets.Count];
        error="";
        if (intent.Name is not { } name) return true;
        var answered = answers?.LastOrDefault(choice => choice.TaskKind != null &&
            string.Equals(choice.TaskName, name, StringComparison.OrdinalIgnoreCase));
        if (intent.Kind == null && answered?.TaskKind is { } selectedKind)
            intent = intent with { Kind = selectedKind };
        BgiKind? resolved=null;
        foreach (var (target,i) in targets.Select((target,i)=>(target,i)))
        {
            var catalog=readCatalog?.Invoke(target);
            var group=catalog?.ScriptGroups??(intent.Kind!=BgiKind.OneDragon ? readGroups(target) : []);
            var dragon=catalog?.OneDragon??[];
            string[] Match(IReadOnlyList<string> values) => values
                .Where(n => string.Equals(n,name,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            var groups=intent.Kind==BgiKind.OneDragon ? [] : Match(group);
            var dragons=intent.Kind==BgiKind.ScriptGroup ? [] : Match(dragon);
            if (groups.Length+dragons.Length!=1)
            {
                if (groups.Length>0 && dragons.Length>0)
                {
                    string question=$"{target.User} 同时有一条龙和配置组叫「{name}」。你要哪一个？";
                    error=question+$"可写「执行一条龙“{dragons[0]}”」或「执行配置组“{groups[0]}”」。";
                    if (ask != null)
                    {
                        var options = new List<ClarificationChoice>();
                        if (groups.Length == 1) options.Add(new($"配置组「{groups[0]}」", TaskName:name, TaskKind:BgiKind.ScriptGroup));
                        if (dragons.Length == 1) options.Add(new($"一条龙「{dragons[0]}」", TaskName:name, TaskKind:BgiKind.OneDragon));
                        if (options.Count > 0) ask(new(question, options.ToArray()));
                    }
                }
                else if (groups.Length+dragons.Length>1)
                    error=$"{target.User} 有多个{KindName(groups.Length>0 ? BgiKind.ScriptGroup : BgiKind.OneDragon)}叫「{name}」，请先在 BetterGI 中区分名称。";
                else
                {
                    var examples=(intent.Kind==BgiKind.OneDragon ? [] : group.Where(IsGroupName).Take(3).Select(n=>"配置组「"+n+"」"))
                        .Concat(intent.Kind==BgiKind.ScriptGroup ? [] : dragon.Where(IsGroupName).Take(3).Select(n=>"一条龙「"+n+"」"))
                        .Take(4).ToArray();
                    error=$"未在 {target.User} 找到{(intent.Kind is { } k ? KindName(k) : "一条龙或配置组")}「{name}」。请核对任务的准确名称。"
                        +(examples.Length==0 ? "" : " 该账号已有："+string.Join("、",examples)+"。");
                }
                return false;
            }
            var found=groups.Length==1 ? BgiKind.ScriptGroup : BgiKind.OneDragon;
            var canonical=groups.Length==1 ? groups[0] : dragons[0];
            if (!IsGroupName(canonical)) { error="现有名称不能安全用作单项 BetterGI 任务。"; return false; }
            if (resolved is { } previous && previous!=found)
            {
                error="多个账号中的同名任务类型不同，请指定一条龙或配置组，或分别生成。";
                return false;
            }
            resolved=found;
            names[i]=canonical;
        }
        kind=resolved??kind;
        return true;
    }

    private static bool ParseClock(string text,out TimeOnly time) => ParseClock(text,out time,out _);
    private static bool ParseClock(string text,out TimeOnly time,out bool ambiguous,bool allowUnqualified=false)
    {
        time=default;
        ambiguous=false;
        var m=Clock.Match(NormalizeTime(text.Trim()));
        if (!m.Success) return false;
        var p=m.Groups["prefix"].Value;
        var s=m.Groups["suffix"].Value.ToLowerInvariant().Replace(".", "");
        if (p.Length>0 && s.Length>0) return false;
        var hText=m.Groups["h"].Value;
        int h=Number(hText), min=m.Groups["half"].Success ? 30 :
            Number(m.Groups["m"].Success ? m.Groups["m"].Value : m.Groups["min"].Value);
        int sec=Number(m.Groups["s"].Success ? m.Groups["s"].Value : m.Groups["second"].Value);
        if (h is < 0 or > 23 || min is < 0 or > 59 || sec is < 0 or > 59 ||
            (m.Groups["half"].Success && m.Groups["second"].Success)) return false;
        if (p.Length>0 || s.Length>0)
        {
            if (h is < 1 or > 12 ||
                (p=="中午" && h!=12) || (p=="上午" && h==12) ||
                ((p is "早上" or "清晨") && h is < 4 or 12) ||
                (p=="凌晨" && h is > 5 and < 12) || ((p is "傍晚" or "晚上") && h is < 6 or 12))
                return false;
            h%=12;
            if (s=="pm" || p is "中午" or "下午" or "傍晚" or "晚上") h+=12;
        }
        else
        {
            if (!m.Groups["colon"].Success && !m.Groups["hour"].Success) return false;
            if (h is > 0 and <= 12 && (hText.Length!=2 || hText.Any(c=>c is < '0' or > '9')))
            { ambiguous=true; if (!allowUnqualified) return false; }
        }
        time=new TimeOnly(h,min,sec);
        return true;
    }

    private static int Number(string s)
    {
        if (s.Length==0) return 0;
        if (int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out int n)) return n;
        static int Digit(char c) => c=='〇' ? 0 : c=='两' ? 2 : "零一二三四五六七八九".IndexOf(c);
        if (s.Length==1) return s[0]=='十' ? 10 : Digit(s[0]);
        if (s.Length==2 && s[0]=='十' && Digit(s[1]) is > 0 and var ones) return 10+ones;
        if (s.Length==2 && s[1]=='十' && Digit(s[0]) is >= 2 and var tens) return tens*10;
        if (s.Length==3 && s[1]=='十' && Digit(s[0]) is >= 2 and var t && Digit(s[2]) is > 0 and var o) return t*10+o;
        return -1;
    }
}
