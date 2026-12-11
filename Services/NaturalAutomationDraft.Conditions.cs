using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SoulLink.Models;

namespace SoulLink.Services;

internal static partial class NaturalAutomationDraft
{
    internal enum ParseDisposition { NoMatch, Parsed, Rejected }
    internal enum DeleteTargetKind { Flow, WorkTree }
    internal sealed record DeleteIntent(string TargetLabel, DeleteTargetKind TargetKind);
    internal enum ConditionKind { VerifiedBgiIdle, BgiBecomesIdle, CurrentTaskCompleted, BgiLogQuiet, BgiNotRunning, BgiRunning, SessionOnline, SessionDisconnected, SessionMissing, StateUnavailable }
    internal sealed record Condition(ConditionKind Kind, int? Seconds = null, string? AccountHint = null, bool Negated = false)
    {
        internal bool CanGenerate => Kind is ConditionKind.BgiNotRunning or ConditionKind.BgiRunning
            or ConditionKind.SessionOnline or ConditionKind.SessionDisconnected;
        internal string Describe()
        {
            var basis = Kind switch
            {
                ConditionKind.VerifiedBgiIdle => Negated ? "确认 BGI 不空闲" : "确认 BGI 空闲",
                ConditionKind.BgiBecomesIdle => "等待同一会话的 BGI 从忙转为空闲",
                ConditionKind.CurrentTaskCompleted => "等待现在这次任务正式完成",
                ConditionKind.BgiLogQuiet => "BGI 日志无新记录（不代表任务空闲）",
                ConditionKind.BgiNotRunning => "所选会话的 BGI 进程未运行",
                ConditionKind.BgiRunning => "所选会话的 BGI 进程在运行",
                ConditionKind.SessionOnline => "所选 Windows 会话在线",
                ConditionKind.SessionDisconnected => "所选 Windows 会话已断开（不是注销）",
                ConditionKind.SessionMissing => "所选 Windows 会话不存在",
                ConditionKind.StateUnavailable => "所选状态尚无法核实",
                _ => "未知条件"
            };
            return Seconds is { } n ? $"{basis}，持续 {n} 秒" : basis;
        }

        internal string UnsupportedReason() => Kind switch
        {
            ConditionKind.VerifiedBgiIdle => "当前版本没有可核实的 BGI 空闲回执。没日志或缺数据都不算已确认；不会替换成定时、日志静默或进程停止。仅识别条件，不生成可运行草稿。",
            ConditionKind.BgiBecomesIdle => "没有可信的同会话忙→闲事件。必须先确认本轮确实忙，再观察同一会话变为空闲；已经空闲和状态缺失都不能触发。仅识别，不生成可运行草稿。",
            ConditionKind.CurrentTaskCompleted => "当前没有这次任务的权威结束结果。日志静默、提交成功、进程停掉都不算这次任务完成。仅识别，不生成可运行草稿。",
            ConditionKind.BgiLogQuiet => "这是「日志静默」而不是「BGI 空闲」。当前版本无法安全确认没有新日志而不是遥测缺失；仅识别条件，不生成可运行草稿。",
            ConditionKind.StateUnavailable => "状态缺失不是空闲、没有运行或注销。该条件不产生可运行草稿。",
            ConditionKind.SessionMissing => "所选动作要在目标 Windows 会话中执行；没有会话时无法提交这项 BGI 动作。没有擅自加入登录步骤。",
            _ => "没有可核实的执行条件。"
        };
    }

    private const string ScopeToken = @"(?:""[^""]{1,120}""|[\p{L}\p{Nd}_.-]{1,64})";
    private const string BgiSubject = @"(?:BetterGI|BGI)(?![a-z])";
    private const string SessionSubject = @"(?:(?:Windows\s+)?(?:用户\s*|登录\s*)?会话|(?:Windows\s+)?session\b)";
    private const string StateNum = @"(?<duration>[0-9０-９]{1,5}|[零〇一二两三四五六七八九十]{1,3})";
    private const string StateUnit = @"(?<unit>分钟|分|秒钟|秒|minutes?\b|mins?\b|seconds?\b|secs?\b)";
    private const string DurationTail = @"(?:\s*(?:持续(?:了)?|已经|了|for\b)?\s*" + StateNum + @"\s*" + StateUnit + @")?";
    private static readonly Regex BgiClause = R(@"\A(?:(?:(?:账号|用户)\s*)?(?<before>" + ScopeToken
        + @")(?:\s*的\s*|[’\x27]s\s+|\s+|(?<=[\p{L}\p{Nd}])(?=" + BgiSubject + @")))?"
        + BgiSubject + @"\s*(?:的\s*)?(?<state>.+?)(?:\s+\bfor\s+(?<after>" + ScopeToken + @"))?\z");
    private static readonly Regex SessionClause = R(@"\A(?:(?:(?:账号|用户)\s*)?(?!(?:Windows)\b)(?<before>" + ScopeToken
        + @")(?:\s*的\s*|[’\x27]s\s+|\s+|(?<=[\p{L}\p{Nd}])(?=" + SessionSubject + @")))?"
        + SessionSubject + @"\s*(?<state>.+?)(?:\s+\bfor\s+(?<after>" + ScopeToken + @"))?\z");
    private static readonly Regex ProcessUp = R(@"\A(?:(?:现在|当前|已经|正在|还在|在)\s*)*(?:运行(?:中)?|已启动|开着|running|is\s+running)\z");
    private static readonly Regex ProcessDown = R(@"\A(?:(?:现在|当前|已经|目前|已)\s*)*(?:没有(?:在)?运行|没(?:有)?在运行|未在运行|不在运行|未运行|没运行|没(?:有)?启动|未启动|没有开|没开|已停止运行|停止运行|(?:is\s+)?not\s+running|isn't\s+running|(?:is\s+)?stopped|(?:has\s+)?not\s+started|isn't\s+started|is\s+not\s+started)\z");
    private static readonly Regex StoppedBeforeSubject = R(@"\A(?:未运行|没(?:有)?在运行|没(?:有)?启动|未启动|没开|未开|已停止运行)\s*" + BgiSubject + @"\z");
    private static readonly Regex UnknownState = R(@"\A(?:(?:状态|status\b)\s*)?(?:未知|不明|未确认|无法确认|拿不到|没有遥测|未读取|读不到|(?:is\s+)?unknown|(?:is\s+)?unavailable|(?:is\s+)?not\s+available)\z");
    private static readonly Regex IdleState = R(@"\A(?:(?:已|已经|现在|当前|目前|正|正在)\s*)*(?:(?:has\s+been|is\s+currently|is|currently)\s+)?"
        + @"(?:(?<neg>不是|不|not)\s*)?(?:处于\s*)?(?:空闲|闲置|空着|不忙|idle\b|not\s+busy\b|available\b)"
        + DurationTail + @"(?:\s*(?:以上|or\s+longer))?\z");
    private static readonly Regex IdleEdge = R(@"\A(?:(?:马上|接下来|再|重新)\s*)*(?:从(?:忙(?:碌)?|工作中|运行中)(?:变|转)(?:成|为|到)?空闲|(?:变|转)(?:成|为|得|到)?(?:空闲|闲置|不忙)|重新空闲|(?:becomes?|turns?|goes)\s+idle|(?:transitions?|switches?)\s+from\s+busy\s+to\s+idle)\z");
    private const string ScopedTask = @"(?:(?:现在|当前|正在|这次|本次)(?:这个|的)?\s*(?:正在)?(?:忙的|运行中的|执行中的)?\s*(?:这[个项]|本次)?\s*任务|(?:the\s+)?current(?:ly\s+running)?\s+(?:BGI\s+)?(?:job|task)\b)";
    private static readonly Regex TaskCompleted = R(@"\A" + ScopedTask + @"\s*(?:做完(?:了)?|跑完(?:了)?|执行完(?:成)?|完成(?:了)?|成功结束|(?:is\s+)?(?:done|finished|complete(?:d)?)|finishes|completes)\z");
    private static readonly Regex CurrentBgiTaskPrefix = R(@"\A(?:(?:现在|当前|本次|这次)\s*)" + BgiSubject + @"(?:\s*的)?\s*(?=任务)");
    private static readonly Regex QuietState = R(@"\A(?:最近\s*)?(?:日志(?:已经|已|现在|当前)?\s*(?:安静|静默|无更新|不更新|没(?:有)?新日志|没(?:有)?更新|没有新记录)|"
        + @"logs?\s+(?:(?:have\s+been|has\s+been|are|is)\s+)?(?:quiet|silent|not\s+updating)|no\s+new\s+logs?)"
        + DurationTail + @"(?:\s*(?:以上|or\s+longer))?\z");
    private static readonly Regex QuietBack = R(@"\A(?:日志)?\s*(?:已经|连续|最近)?\s*" + StateNum + @"\s*" + StateUnit
        + @"\s*(?:没有(?:新日志|新记录|更新)|没更新|没(?:有)?新日志)\z");
    private static readonly Regex SessionOn = R(@"\A(?:(?:目前|现在|当前|已|已经|处于)\s*)*(?:在线|已连接|(?:is\s+)?(?:online|connected|active))\z");
    private static readonly Regex SessionDisc = R(@"\A(?:(?:目前|现在|当前|已|已经|处于)\s*)*(?:(?:还(?:在)?登录着(?:但|不过)\s*)?(?:(?:已)?断开(?:连接)?(?:了)?)|(?:is\s+)?disconnected)\z");
    private static readonly Regex SessionGone = R(@"\A(?:不存在|没有|未建立|未登录|已注销|(?:is\s+)?missing|does\s+not\s+exist|(?:is\s+)?signed\s+out)\z");

    private static readonly Regex ClauseBeginning = R(@"\A(?:(?:请(?:帮我)?|麻烦(?:帮我)?)\s*)?(?:仅当|只在|只要|如果|一旦|等到|等|当(?!前)|(?:please\s+)?(?:when|if)\b)\s*");
    private static readonly Regex ExplicitStateMarker = R(@"(?:仅当|只在|只要|如果|同时满足|除非|否则|\b(?:when|if|unless|otherwise|provided\s+that|only\s+if)\b)");
    private static readonly Regex EnglishReverse = R(@"\b(?:when|if)\b");
    private static readonly Regex ClauseEnd = R(@"[,，]\s*(?:(?:就|则|便|then\b)\s*)?|(?:的时候|时|之后|以后|后)\s*(?:(?:就|则|再|便)\s*)?|(?:就|则|便)\s*|(?:再|才)(?=\s*" + Verb + @")\s*|\bthen\b\s*");
    private static readonly Regex ClauseSuffix = R(@"(?:的时候|时|之后|以后|后|[,，])\s*\z");

    private static readonly Regex DeletePrefix = R(@"\A(?:(?:请(?:帮我)?|帮我|麻烦(?:帮我)?)\s*|(?:please\s+))?"
        + @"(?:删除\s*(?<zh>自动化流程|流程|工作树)\s*[:：]?\s*(?:(?:叫做|叫|名为)\s*)?|delete\s+(?:(?:the|this)\s+)?(?<en>automation\s+flow|flow|work\s+tree|worktree)\s*[:：]?\s+(?:(?:named|called)\s+)?)");
    private static readonly Regex ReverseDelete = R(@"\A(?:(?:请|麻烦)\s*)?把\s*(?<zh>自动化流程|流程|工作树)\s*(?:(?:叫做|叫|名为)\s*)?(?<label>.+?)\s*(?:删除|删掉|删了)(?:[。！!])?\z");
    private static readonly Regex PossibleDelete = R(@"(?:删(?:除|掉)|\b(?:delete|remove)\b)");
    private static readonly Regex UnquotedDelete = R(@"\A[\p{L}\p{Nd}][\p{L}\p{Nd} _.-]{0,79}\z");
    private static readonly Regex AmbiguousName = R(@"、|以及|还有|并且|并|和|或者|或|全部|所有|然后|另一个|当前|这[个棵]|未[命取]名|\b(?:and|or|all|everything|both|then|this|current|the)\b");

    /// <summary>One exact, typed authoring request. This API does not query or delete anything.</summary>
    internal static ParseDisposition ParseDelete(string? text, out DeleteIntent? intent, out string error)
    {
        intent = null;
        error = "";
        string input = text?.Trim() ?? "";
        if (input.Length == 0) return ParseDisposition.NoMatch;
        if (input.Length > MaxText || input.Any(char.IsControl))
        {
            error = "只接受一条明确的删除预览请求。";
            return ParseDisposition.Rejected;
        }

        try
        {
            var head = DeletePrefix.Match(input);
            var reverse = head.Success ? Match.Empty : ReverseDelete.Match(input);
            if (!head.Success && !reverse.Success)
            {
                // Account, task, or app deletion is never accepted by this grammar.
                string outside=HideQuoted(NormalizePrompt(input))??input;
                if (PossibleDelete.IsMatch(outside) && (outside.Contains("流程") || outside.Contains("工作树")
                    || outside.Contains("flow", StringComparison.OrdinalIgnoreCase) || outside.Contains("tree", StringComparison.OrdinalIgnoreCase)))
                {
                    error = "没有明确、单一且肯定的删除目标。未修改流程。";
                    return ParseDisposition.Rejected;
                }
                return ParseDisposition.NoMatch;
            }

            string rawName = (head.Success ? input[head.Length..] : reverse.Groups["label"].Value).Trim();
            if (!TryExactDeleteLabel(rawName, out string label))
            {
                error = "请给出一个确切名称。只预览，不会按省略、泛指或复合命令删除。";
                return ParseDisposition.Rejected;
            }
            var isTree = (head.Success ? head : reverse).Groups["zh"].Value == "工作树" ||
                head.Groups["en"].Value.Replace(" ", "").Equals("worktree", StringComparison.OrdinalIgnoreCase);
            intent = new(label, isTree ? DeleteTargetKind.WorkTree : DeleteTargetKind.Flow);
            return ParseDisposition.Parsed;
        }
        catch (RegexMatchTimeoutException)
        {
            error = "删除请求过于复杂，未解析或修改。";
            return ParseDisposition.Rejected;
        }
    }

    private static bool TryExactDeleteLabel(string raw, out string label)
    {
        label="";
        if(raw.Length == 0) return false;
        char closing = raw[0] switch { '"' => '"', '“' => '”', '「' => '」', '『' => '』', _ => '\0' };
        if (closing != '\0')
        {
            var end = raw.IndexOf(closing,1);
            if (end < 2 || raw[(end+1)..].Trim() is not ("" or "。" or "！" or "." or "!")) return false;
            var candidate=raw[1..end];
            if (candidate.Length > 120 || candidate.Trim() != candidate) return false;
            label=candidate;
            return true;
        }
        raw=raw.TrimEnd('。','！','!').TrimEnd();
        if (!UnquotedDelete.IsMatch(raw) || raw.EndsWith('.') || AmbiguousName.IsMatch(raw) || PossibleDelete.IsMatch(raw)) return false;
        label=raw;
        return true;
    }

    internal static ParseDisposition ParseCondition(string? text, out Condition? condition, out string error)
    {
        condition=null;
        error="";
        string input=text?.Trim()??"";
        if (input.Length == 0) return ParseDisposition.NoMatch;
        if (input.Length > MaxText || input.Any(char.IsControl))
        {
            error="条件过长或不是一个可识别句子。";
            return ParseDisposition.Rejected;
        }

        try
        {
            input=NormalizePrompt(input);
            var spokenPrefix=ClauseBeginning.Match(input);
            input=ClauseBeginning.Replace(input,"",1);
            input=ClauseSuffix.Replace(input,"",1).Trim();
            if (StoppedBeforeSubject.IsMatch(input))
            {
                condition=new(ConditionKind.BgiNotRunning);
                return ParseDisposition.Parsed;
            }
            string withGenericTask=CurrentBgiTaskPrefix.Replace(input,"当前",1);
            if (TaskCompleted.IsMatch(withGenericTask))
            {
                condition=new(ConditionKind.CurrentTaskCompleted);
                return ParseDisposition.Parsed;
            }
            if (IdleEdge.IsMatch(input) && spokenPrefix.Value.StartsWith("等",StringComparison.Ordinal))
            {
                condition=new(ConditionKind.BgiBecomesIdle);
                return ParseDisposition.Parsed;
            }
            if (HideQuoted(input)==null)
            {
                error="请结束引号后再写条件。";
                return ParseDisposition.Rejected;
            }
            var match = BgiClause.Match(input);
            bool bgi=match.Success;
            if (!bgi) match=SessionClause.Match(input);
            if (!match.Success) return ParseDisposition.NoMatch;

            if (match.Groups["before"].Success && match.Groups["after"].Success)
            {
                error="同一条件只能明确指定一个目标账号。";
                return ParseDisposition.Rejected;
            }
            var account=match.Groups["before"].Success?match.Groups["before"].Value:match.Groups["after"].Value;
            string? hint=account.Length==0?null:account;
            string state=match.Groups["state"].Value.Trim();
            if (UnknownState.IsMatch(state)) condition=new(ConditionKind.StateUnavailable,AccountHint:hint);
            else if (bgi)
            {
                if (ProcessDown.IsMatch(state)) condition=new(ConditionKind.BgiNotRunning,AccountHint:hint);
                else if (ProcessUp.IsMatch(state)) condition=new(ConditionKind.BgiRunning,AccountHint:hint);
                else if (IdleEdge.IsMatch(state)) condition=new(ConditionKind.BgiBecomesIdle,AccountHint:hint);
                else if (TaskCompleted.IsMatch(state)) condition=new(ConditionKind.CurrentTaskCompleted,AccountHint:hint);
                else
                {
                    // \"不忙\" is a positive idle request. Handle it before the
                    // negative predicate, never invert an unknown runtime input.
                    var idleText = state switch
                    {
                        "不忙" or "当前不忙" or "现在不忙" or "目前不忙" => "空闲",
                        _ => state
                    };
                    var idle=IdleState.Match(idleText);
                    var quiet=QuietState.Match(state);
                    if (!quiet.Success) quiet=QuietBack.Match(state);
                    var durationMatch=quiet.Success?quiet:idle;
                    if (durationMatch.Success && TryDuration(durationMatch,out int? seconds))
                    {
                        if (quiet.Success) condition=new(ConditionKind.BgiLogQuiet,seconds,hint);
                        else if (!idle.Groups["neg"].Success || !idle.Value.Contains("不忙",StringComparison.Ordinal))
                            condition=new(ConditionKind.VerifiedBgiIdle,seconds,hint,idle.Groups["neg"].Success);
                    }
                }
            }
            else if (SessionOn.IsMatch(state)) condition=new(ConditionKind.SessionOnline,AccountHint:hint);
            else if (SessionDisc.IsMatch(state)) condition=new(ConditionKind.SessionDisconnected,AccountHint:hint);
            else if (SessionGone.IsMatch(state)) condition=new(ConditionKind.SessionMissing,AccountHint:hint);
            if (condition!=null) return ParseDisposition.Parsed;
            error="未识别出单一、明确的状态条件。不会推断账号、忽略否定或删掉其它条件。";
            return ParseDisposition.Rejected;
        }
        catch (RegexMatchTimeoutException)
        {
            error="条件句式太复杂，请简化。";
            return ParseDisposition.Rejected;
        }
    }

    private static bool TryDuration(Match expression,out int? seconds)
    {
        seconds=null;
        var capture=expression.Groups["duration"];
        if (!capture.Success) return true;
        string digits=NormalizeTime(capture.Value);
        int num=int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out int arabic)?arabic:Number(digits);
        string unit=expression.Groups["unit"].Value;
        bool minute=unit.StartsWith('分') || unit.StartsWith("min",StringComparison.OrdinalIgnoreCase);
        int value=num*(minute?60:1);
        if (num<1 || value>86400) return false;
        seconds=value;
        return true;
    }

    private static ParseDisposition ConditionalRequest(string input,out Condition? condition,out string action,out string error)
    {
        condition=null;
        action=error="";
        input=input.Replace('『','"').Replace('』','"');
        var masked=HideQuoted(input);
        if (masked==null) return ParseDisposition.NoMatch; // legacy path retains its existing quote check
        var prefix=ClauseBeginning.Match(masked);
        int tested=0;
        foreach (Match gap in ClauseEnd.Matches(masked))
        {
            if (++tested>8) break;
            if (gap.Index<=prefix.Length || gap.Index+gap.Length>=input.Length) continue;
            var status=ParseCondition(input[..gap.Index],out var candidate,out var why);
            if (status==ParseDisposition.Rejected && prefix.Success) error=why;
            if (status!=ParseDisposition.Parsed || candidate==null) continue;
            var proposed=input[(gap.Index+gap.Length)..].Trim();
            if (!ReadAction(proposed,out _)) continue;
            condition=candidate;
            action=proposed;
            return ParseDisposition.Parsed;
        }

        foreach(Match link in EnglishReverse.Matches(masked).Take(2))
        {
            if (link.Index==0) continue;
            string before=input[..link.Index].Trim().TrimEnd(',', '，');
            if (!ReadAction(before,out _)) continue;
            var disposition=ParseCondition(input[(link.Index+link.Length)..],out condition,out error);
            if (disposition==ParseDisposition.Parsed) { action=before; return disposition; }
            error=error.Length==0?"请写出明确的实际条件；未生成草稿。":error;
            return ParseDisposition.Rejected;
        }
        // Recognizable condition language must not fall through to clock
        // parsing, which could otherwise discard a guard as prose.
        if (prefix.Success || ExplicitStateMarker.IsMatch(masked))
        {
            error=error.Length==0?"请分别写一个明确、确切的状态条件和一个现有 BGI 动作；未生成草稿。":error;
            return ParseDisposition.Rejected;
        }
        return ParseDisposition.NoMatch;
    }

    private static bool TryMakeConditionPlan(Condition? condition,string action,IReadOnlyList<Target> configured,string? selectedId,
        Func<Target,IReadOnlyList<string>> readGroups,Func<Target,Catalog>? readCatalog,out Plan? plan,out string error,
        IReadOnlyList<ClarificationChoice>? answers,Action<Clarification>? ask)
    {
        plan=null;
        error="";
        if (condition==null || !ReadAction(action,out var task)) { error=Unsupported(); return false; }
        // No expression of state may be retargeted to a guess or an unrelated
        // pair of accounts, even if both happen to have a similarly named job.
        if (!ResolveTargets(condition.AccountHint??"",configured,selectedId,out var accounts,answers,ask) || accounts.Count!=1)
        { error="状态触发需要一个准确且唯一的目标账号。"; return false; }
        if (!condition.CanGenerate)
        {
            error=$"识别到：「{condition.Describe()}」。{condition.UnsupportedReason()}";
            return false;
        }
        if (!ResolveTask(task,accounts,readGroups,readCatalog,out var names,out var kind,out error,answers,ask)) return false;
        plan=new(null,[],accounts.ToArray(),task.Name,names,BgiTask:kind,When:condition with { AccountHint=null });
        return true;
    }

    private static AutomationFlow ToConditionFlow(Plan plan,DateTime now)
    {
        var c=plan.When??throw new InvalidOperationException("Missing condition binding.");
        if (!c.CanGenerate || plan.Accounts.Length!=1 || plan.Times.Length!=0 || plan.Date!=null ||
            c.Negated || c.Seconds!=null || c.AccountHint!=null)
            throw new InvalidOperationException("Condition cannot be emitted in this build.");
        var target=plan.Accounts[0];
        var flow=new AutomationFlow
        {
            AccountId=target.Id,Name="状态触发 · BetterGI",AutoName=false,Enabled=false,Paused=false,EngineVersion=2,CreatedAt=now
        };
        var cond=Node(c.Kind is ConditionKind.BgiRunning or ConditionKind.BgiNotRunning ? FlowNodeType.CondBgiRunning : FlowNodeType.CondSessionState,40);
        cond.Logic=FlowLogicOp.LD;
        cond.Set("latch","false");
        cond.Set("expect",c.Kind switch
        {
            ConditionKind.BgiRunning=>"true",ConditionKind.BgiNotRunning=>"false",ConditionKind.SessionOnline=>"active",
            ConditionKind.SessionDisconnected=>"disc",_=>throw new InvalidOperationException("Unsupported condition.")
        });
        var act=Node(plan.Group==null?FlowNodeType.ActStartBgi:
            plan.BgiTask==BgiKind.OneDragon?FlowNodeType.ActStartOneDragon:FlowNodeType.ActStartGroups,160);
        if (plan.Group!=null) act.Set(plan.BgiTask==BgiKind.OneDragon?"name":"groups",plan.Groups[0]);
        // Model a live state, not a synthetic timestamp or implicit END.
        if (FlowGraphRules.Connect(flow,cond,act,null,out _)!=EdgeConnectResult.Added)
            throw new InvalidOperationException("无法安全连接状态触发草稿。");
        return flow;

        FlowNode Node(FlowNodeType type,double y)
        {
            var def=FlowNodeCatalog.Get(type)??throw new InvalidOperationException("缺少草稿模块。");
            var n=new FlowNode { Type=type,Kind=def.Kind,X=40,Y=y };
            foreach(var p in def.Params) n.Set(p.Key,p.Default);
            n.Set("user",target.User);
            flow.Nodes.Add(n);
            return n;
        }
    }
}
