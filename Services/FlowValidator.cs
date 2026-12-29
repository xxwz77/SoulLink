using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>PLC v2 结构校验：多 LD 入口合法；实时条件与本轮瞬时信号分开处理。</summary>
    public static class FlowValidator
    {
        public sealed class Issue { public string Message = ""; public bool IsError; public FlowNode? Node; public string ParamKey = ""; public string Target = ""; }
        public sealed class Report
        {
            public List<Issue> Issues = new();
            public bool HasError => Issues.Exists(i => i.IsError);
            public bool Ok => Issues.Count == 0;
            public string ToText() => string.Join("\n", Issues.Select(i => (i.IsError ? "✕ " : "⚠ ") + i.Message));
        }
        public static Report Validate(AutomationFlow flow, AppConfig? cfg = null, Func<string, string?>? draftBgiPath = null)
        {
            var report = ValidateStructure(flow);
            if (flow != null && cfg != null) ValidateEnvironment(flow, cfg, report, draftBgiPath);
            return report;
        }

        // Old workbench merges lost the plan ID. Quarantine whole connected components,
        // never individual conditions. Keep the original node references for checkpoints.
        internal static AutomationFlow ScheduledComponents(AutomationFlow flow)
        {
            if (string.IsNullOrWhiteSpace(flow.AccountId) ||
                flow.Id.StartsWith(FlowNodeCatalog.MainPlanPrefix, StringComparison.Ordinal) ||
                flow.Id.StartsWith(FlowNodeCatalog.AlternatePlanPrefix, StringComparison.Ordinal) ||
                !flow.Nodes.Any(FlowNodeCatalog.PlanMarker)) return flow;
            var ids = flow.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Count != flow.Nodes.Count || ids.Any(string.IsNullOrWhiteSpace) ||
                flow.Edges.Any(e => !ids.Contains(e.From) || !ids.Contains(e.To) || e.Branch.Length > 0)) return flow;
            var paths = PlcLogic.ConnectedPaths(flow);
            var held = flow.Nodes.Where(FlowNodeCatalog.PlanMarker).Select(n => paths[n.Id]).ToHashSet();
            bool Included(string id) => !held.Contains(paths[id]);
            var nodes = flow.Nodes.Where(n => Included(n.Id)).ToList();
            if (nodes.Count == 0) return flow;
            return new AutomationFlow
            {
                Id = flow.Id, AccountId = flow.AccountId, Nodes = nodes,
                Edges = flow.Edges.Where(e => Included(e.From)).ToList()
            };
        }

        internal static Report ValidateStructure(AutomationFlow flow, bool migrated = false)
        {
            var r = new Report(); if (flow == null) { r.Issues.Add(new Issue { IsError=true, Message="流程为空" }); return r; }
            if (!migrated) flow.EnsurePlcModel();
            void Error(FlowNode? n,string m) => r.Issues.Add(new Issue { Node=n,IsError=true,Message=m });
            void Field(FlowNode n,string key,string m) => r.Issues.Add(new Issue { Node=n,IsError=true,Message=m,ParamKey=key,Target="field" });
            var ids = flow.Nodes.Select(n=>n.Id).ToHashSet(StringComparer.Ordinal);
            if (flow.Nodes.Any(n => string.IsNullOrWhiteSpace(n.Id))) { Error(null, "节点编号不能为空"); return r; }
            if (FlowNodeCatalog.BoundPlan(flow)) ValidatePlan(flow, Error);
            if (flow.Edges.GroupBy(e => e.From + "|" + e.To, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                Error(null,"存在重复连线，请删除多余连线");
            if (flow.Nodes.DistinctBy(n => n.Id, StringComparer.OrdinalIgnoreCase).Count() != flow.Nodes.Count) { Error(null,"节点 Id 重复"); return r; }
            if (flow.Nodes.Count == 0) Error(null,"没有条件：请先添加一个判断模块");
            foreach (var e in flow.Edges)
            {
                if (!ids.Contains(e.From) || !ids.Contains(e.To)) Error(null,"存在指向已删除模块的连线");
                if (e.Branch.Length > 0) Error(flow.FindNode(e.From),"旧是/否分支尚未迁移");
                if (flow.FindNode(e.From)?.Kind == FlowNodeKind.Terminate) Error(flow.FindNode(e.From),"「当天完成」是最后一步，不能有出口");
            }
            foreach (var n in flow.Nodes)
            {
                if (!n.IsContact && flow.SourcesOf(n.Id).Count == 0) Error(n,"「"+n.Title+"」前面没有条件，不会自行执行");
                if (n.IsContact && n.Logic == FlowLogicOp.LD && flow.SourcesOf(n.Id).Count > 0) Error(n,"起始条件不能再连接上游");
                // 只有条件需要继续连接；动作放在末尾是正常结构。
                if (n.IsContact && flow.TargetsOf(n.Id).Count == 0)
                    r.Issues.Add(new Issue { Node=n,Message="条件「"+n.Title+"」后面还没有连接动作" });
                var def = FlowNodeCatalog.Get(n.Type);
                if (def == null) { Error(n,"未知模块："+n.Type); continue; }
                if (FlowNodeCatalog.IsSystemCommand(n.Type) && FlowNodeCatalog.CommandIssue(n) is { } commandIssue)
                    Field(n, commandIssue.Key, "「" + n.Title + "」" + commandIssue.Message);
                if (n.ModuleAction is { } binding && (n.Kind != FlowNodeKind.Action ||
                    !FlowNodeCatalog.ValidModuleActionId(binding.ModuleId) ||
                    !FlowNodeCatalog.ValidModuleActionId(binding.ActionId)))
                    Error(n, "桌面模块动作绑定无效，请从动作列表重新添加。");
                if (n.ModuleAction != null && n.Params.ContainsKey(FlowNodeCatalog.ModuleChoiceKey) &&
                    !FlowNodeCatalog.ValidModuleActionId(n.Get(FlowNodeCatalog.ModuleChoiceKey)))
                    Error(n, "请先为「" + n.Title + "」选择要运行的项目。");
                foreach (var p in def.Params)
                {
                    if (p.Kind == FlowParamKind.NotificationChannels)
                    {
                        if (FlowNodeCatalog.ReadNotificationChannels(n.Get(p.Key)).Length == 0)
                            Field(n, p.Key, "「" + n.Title + "」至少需要选择一个通知渠道");
                    }
                    else if (p.Required && p.Default.Length == 0 && string.IsNullOrWhiteSpace(n.Get(p.Key)))
                        Field(n, p.Key, "「" + n.Title + "」的「" + p.Label + "」没有填写");
                }
                if (n.Type == FlowNodeType.ActSendThirdPartyNotification &&
                    !n.GetBool(FlowNodeCatalog.NotificationScreenshotKey, false) && !n.GetBool(FlowNodeCatalog.NotificationRawLogKey, true))
                    Field(n, FlowNodeCatalog.NotificationRawLogKey, "「" + n.Title + "」至少需要选择一项发送内容");
                if (n.Type is FlowNodeType.ActStartOneDragon or FlowNodeType.ActStartGroups)
                {
                    string mode = n.Get(FlowNodeCatalog.BgiQueueModeKey, FlowNodeCatalog.BgiQueueOff);
                    if (mode is not (FlowNodeCatalog.BgiQueueOff or FlowNodeCatalog.BgiQueueNormal or FlowNodeCatalog.BgiQueuePreempt or FlowNodeCatalog.BgiQueueAfterGroup))
                        Field(n, FlowNodeCatalog.BgiQueueModeKey, "「" + n.Title + "」的队列模式无效，请重新选择");
                    else if (mode != FlowNodeCatalog.BgiQueueOff && n.Type == FlowNodeType.ActStartOneDragon &&
                             string.IsNullOrWhiteSpace(n.Get("name").Trim().Trim('"')))
                        Field(n, "name", "启用茶包版队列通道时，请选择具体的一条龙");
                }
                if (n.Type == FlowNodeType.TrigSchedule && PlcSchedule.Validate(n) is { } scheduleIssue)
                    Field(n, scheduleIssue.Field, "「" + n.Title + "」" + scheduleIssue.Message);
                if (n.Type == FlowNodeType.CondTimeRange && (!TimeSpan.TryParse(n.Get("from"),out _) || !TimeSpan.TryParse(n.Get("to"),out _))) Error(n,"时间段必须是 HH:mm");
                if (FlowNodeCatalog.IsRecording(n.Type))
                {
                    if (FlowNodeCatalog.RecordingIssue(n, 600) is { } issue)
                        Field(n, issue.Field, "「" + n.Title + "」" + issue.Message);
                }
                else if (n.Type != FlowNodeType.TrigSchedule)
                    foreach (var p in def.Params.Where(p=>p.Kind==FlowParamKind.Number && n.Get(p.Key).Length>0))
                        if (!double.TryParse(n.Get(p.Key),out var v) || v<0) Error(n,"「"+n.Title+"」的「"+p.Label+"」必须是非负数字");
                if (n.Type == FlowNodeType.ActDelay && n.GetInt("seconds",0)>3600) Error(n,"等待最长 3600 秒");
                if (n.GetBool("isRegex",false) && n.Get("pattern").Length>0)
                    try { _=new System.Text.RegularExpressions.Regex(n.Get("pattern")); } catch(Exception ex) { Error(n,"正则无效："+ex.Message); }

            }
            if (HasCycle(flow)) Error(null,"连线形成循环，请改成从上到下依次执行");
            var reachable=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var ep in flow.EntryPoints){reachable.Add(ep.Id);Reach(flow,ep.Id,reachable);}
            foreach(var n in flow.Nodes)if(!reachable.Contains(n.Id))Error(n,"「"+n.Title+"」没有连接到起始条件");
            if (!flow.Nodes.Any(n=>n.Kind==FlowNodeKind.Action||n.Kind==FlowNodeKind.Terminate))Error(null,"还没有动作或「当天完成」模块");
            var ends=flow.Nodes.Where(n=>n.Kind==FlowNodeKind.Terminate).ToList();
            if (ends.Count == 0 && flow.Nodes.Any(n => n.Kind == FlowNodeKind.Action))
                r.Issues.Add(new Issue { Message = "未设置「当天完成」：流程会循环执行，完成后重新获取条件" });
            if (ends.Count > 1 && ids.Count == flow.Nodes.Count)
            {
                var paths = PlcLogic.ConnectedPaths(flow);
                foreach (var group in ends.GroupBy(end => paths[end.Id]).Where(group => group.Count() > 1))
                    Error(group.Last(), "同一组相连的流程最多一个「当天完成」，独立流程可以各自添加");
            }
            return r;
        }
        private static void ValidatePlan(AutomationFlow flow, Action<FlowNode?, string> error)
        {
            bool main = flow.Id.StartsWith(FlowNodeCatalog.MainPlanPrefix, StringComparison.Ordinal);
            string prefix = main ? FlowNodeCatalog.MainPlanPrefix : FlowNodeCatalog.AlternatePlanPrefix;
            if (!flow.Id.StartsWith(prefix, StringComparison.Ordinal) ||
                flow.Id[prefix.Length..].Split('-') is not { Length: 4 } parts ||
                parts.Any(part => !Guid.TryParseExact(part, "N", out var id) || id == Guid.Empty))
            {
                error(null, "联机排程已丢失角色绑定。请在联机狗粮中打开对应角色的每日安排，核对后重新保存。");
                return;
            }

            bool Upstream(string source, string target)
            {
                var visited = new HashSet<string> { source };
                var queue = new Queue<string>();
                queue.Enqueue(source);
                while (queue.TryDequeue(out var id))
                    foreach (var next in flow.TargetsOf(id))
                    {
                        if (next == target) return true;
                        if (visited.Add(next)) queue.Enqueue(next);
                    }
                return false;
            }

            string schedule = main ? "coop-schedule" : "coop-alt-schedule";
            string join = main ? "coop-join" : "coop-alt-join";
            if (flow.FindNode(schedule)?.Type != FlowNodeType.TrigSchedule ||
                flow.FindNode(join)?.Type != FlowNodeType.ActCoopWaitRoomJoin || !Upstream(schedule, join))
                error(null, "联机排程缺少定时到候车的有效路径，请重新生成。");
            if (!main)
            {
                if (flow.Nodes.Any(n => FlowNodeCatalog.PlanOnly(n.Type))) error(null, "替补排程不能使用大号专用条件。");
                return;
            }
            string role = parts[1] == parts[3] ? parts[3] : parts[3] + "/" + parts[1];
            if (!string.Equals(flow.FindNode(join)?.Get("role"), role, StringComparison.OrdinalIgnoreCase))
                error(flow.FindNode(join), "候车角色与排程绑定不一致，请重新生成。");
            if (flow.FindNode("coop-route-b") is not { Type: FlowNodeType.CondDogfoodRoute } other ||
                other.GetBool("expectA", true) || !Upstream("coop-solo-done", other.Id) || !Upstream(other.Id, "coop-run-b"))
                error(null, "联机排程缺少 B 线判断或收尾动作，请重新生成。");
            if (flow.FindNode("coop-solo-done") is not { Type: FlowNodeType.CondBgiTaskCompleted } done ||
                done.Get("task") != "coop-solo" || !Upstream(schedule, "coop-solo") ||
                !Upstream(done.Id, "coop-route-a") || !Upstream("coop-route-a", join) ||
                flow.FindNode("coop-route-a") is not { Type: FlowNodeType.CondDogfoodRoute } route || !route.GetBool("expectA", false))
                error(null, "联机排程缺少单人任务完成确认或 A 线判断，请重新生成。");
            foreach (var node in flow.Nodes)
            {
                if ((FlowNodeCatalog.PlanOnly(node.Type) || node.Id is "coop-route-a" or "coop-route-b" or "coop-join") &&
                    (node.Negated || flow.SourcesOf(node.Id).Count != 1 || node.Logic != FlowLogicOp.AND))
                    error(node, "联机检查必须按顺序执行，不能反转条件或加入其他入口。");
                if (node.Type is FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon &&
                    node.Id is not ("coop-solo" or "coop-before-join" or "coop-waiting" or "coop-after-hosted-ride" or
                        "coop-after-hosted-ride-failure" or "coop-run-b"))
                    error(node, "联机排程中的额外 BGI 任务请在每日安排中配置。");
                if (node.Type == FlowNodeType.ActCoopWaitRoomJoin && node.Id != join)
                    error(node, "联机排程只能使用绑定角色的候车动作。");
                if (!FlowNodeCatalog.PlanOnly(node.Type) || node.Type == FlowNodeType.ActCoopFinish) continue;
                string expected = node.Type is FlowNodeType.CondCoopHostFinished or FlowNodeType.CondCoopHostFailed ? join :
                    node.Id == "coop-before-join-done" ? "coop-before-join" : "coop-solo";
                var task = flow.FindNode(node.Get("task"));
                if (task == null || task.Id != expected || !Upstream(expected, node.Id) ||
                    (expected != join && task.Type is not (FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon)))
                    error(node, "「" + node.Title + "」引用的上游任务已失效，请在联机狗粮中重新生成排程。");
            }
            var failedRide = flow.FindNode("coop-hosted-ride-failed");
            var failureTask = flow.FindNode("coop-after-hosted-ride-failure");
            if (failedRide != null || failureTask != null || flow.Nodes.Any(n => n.Type == FlowNodeType.CondCoopHostFailed))
            {
                if (failedRide is not { Type: FlowNodeType.CondCoopHostFailed } || failedRide.LatchesContact ||
                    flow.SourcesOf(failedRide.Id) is not ["coop-join"] ||
                    flow.Nodes.Count(n => n.Type == FlowNodeType.CondCoopHostFailed) != 1 ||
                    failureTask is not { Type: FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon } ||
                    flow.SourcesOf(failureTask.Id) is not ["coop-hosted-ride-failed"] ||
                    flow.FindNode(join)?.BranchMode != FlowBranchMode.Parallel ||
                    flow.FindNode("coop-hosted-ride-done")?.Type != FlowNodeType.CondCoopHostFinished ||
                    flow.FindNode("coop-after-hosted-ride") is not
                        { Type: FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon or FlowNodeType.ActCoopFinish } completion ||
                    flow.SourcesOf(completion.Id) is not ["coop-hosted-ride-done"])
                    error(failedRide ?? failureTask, "炸车任务和正常完成任务必须保留各自的车次确认，请在联机狗粮中核对排程。");
            }
        }

        internal static bool HasEnvironmentRules(FlowNode node)
            => node.Get("user").Length > 0 || UsesBgi(node.Type) || BgiDataDependency.NeedsBoundBgi(node.Type)
                || node.Type == FlowNodeType.ActRunAction;

        internal static Report ValidateEnvironment(AutomationFlow flow, AppConfig cfg, Report? report = null,
            Func<string, string?>? draftBgiPath = null)
        {
            var r = report ?? new Report();
            void Field(FlowNode n, string key, string message)
                => r.Issues.Add(new Issue { Node = n, IsError = true, Message = message, ParamKey = key, Target = "field" });
            foreach (var n in flow.Nodes)
            {
                if (FlowNodeCatalog.Get(n.Type) == null) continue;
                // ★ 只校验"账号存在"，**不**按 AccountScope 排除主用户。
                //   原来这处会让引用主用户的流程直接校验失败 → 整个流程拒绝运行。
                //   用户原话：「不能停啊，它是主控」—— 主控自己的自动化必须能跑。
                //   （"不把主用户当投送目标"由 SystemLauncher / RequestHandler 负责。）
                if (n.Type != FlowNodeType.ActRunAction && n.Get("user").Length > 0
                    && !cfg.Accounts.Any(a => string.Equals(a.UserName, SessionService.BareName(n.Get("user")), StringComparison.OrdinalIgnoreCase)))
                    Field(n,"user","「"+n.Title+"」的目标账号不存在；不会回退操作其它账号");
                if (UsesBgi(n.Type))
                {
                    string user = n.Get("user");
                    if (user.Length == 0) user=cfg.Accounts.FirstOrDefault(a=>a.Id==flow.AccountId)?.UserName ?? "";
                    string path=draftBgiPath?.Invoke(user) ?? BgiPathResolver.GetPath(user);
                    if (path.Length == 0) r.Issues.Add(new Issue{Node=n,IsError=true,Message="「"+n.Title+"」找不到目标账号 BGI 路径",Target="bgi"});
                    else if (!System.IO.File.Exists(path)) r.Issues.Add(new Issue{Node=n,IsError=true,Message="「"+n.Title+"」BGI 路径不存在："+path,Target="bgi"});
                }
                // ★ 依赖日志数据的节点：账号未绑定 BGI 路径时直接判校验失败。
                //   用户要求「使用日志判断的直接不显示未绑定的用户」；
                //   已存在的旧流程若还指着未绑定账号，这里给出明确错误，
                //   避免运行时静默 return false 让用户以为自动化坏了。
                if (BgiDataDependency.NeedsBoundBgi(n.Type)
                    && !BgiDataDependency.IsSatisfied(n, flow, cfg))
                {
                    string u = BgiDataDependency.EffectiveUser(n, flow, cfg);
                    if (draftBgiPath?.Invoke(u) is not { Length: > 0 })
                        Field(n, "user", "「" + n.Title + "」的目标账号"
                            + (u.Length == 0 ? "（流程账号）" : "「" + u + "」")
                            + " 未绑定 BGI 路径，拿不到日志数据");
                }
                if (n.Type == FlowNodeType.ActRunAction &&
                    FlowActionBinding.Resolve(n, flow.AccountId, cfg, out string actionField, out string actionError) == null)
                    Field(n, actionField, "「" + n.Title + "」" + actionError);
            }
            return r;
        }

        private static bool UsesBgi(FlowNodeType t)=>t==FlowNodeType.ActStartBgi||t==FlowNodeType.ActStartOneDragon||t==FlowNodeType.ActStartGroups||t==FlowNodeType.ActStopBgi;
        private static void Reach(AutomationFlow f,string id,HashSet<string> seen){foreach(var t in f.TargetsOf(id))if(seen.Add(t))Reach(f,t,seen);}
        private static bool HasCycle(AutomationFlow f)
        {
            var state=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            bool Dfs(string id){if(state.TryGetValue(id,out var s))return s==1;state[id]=1;foreach(var t in f.TargetsOf(id))if(Dfs(t))return true;state[id]=2;return false;}
            return f.Nodes.Any(n=>!state.ContainsKey(n.Id)&&Dfs(n.Id));
        }
    }
}
