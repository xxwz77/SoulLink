using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;
using SoulLink.Services;
public static class ValidatorCheck
{
    static int fails;static void Check(bool ok,string s){Console.WriteLine((ok?"ok   ":"FAIL ")+s);if(!ok)fails++;}
    static FlowNode C(string id)=>new(){Id=id,Kind=FlowNodeKind.Condition,Type=FlowNodeType.CondTimeRange,Params=new(){{"from","00:00"},{"to","23:59"}}};
    static FlowNode A(string id)=>new(){Id=id,Kind=FlowNodeKind.Action,Type=FlowNodeType.ActDelay,Params=new(){{"seconds","0"}}};
    static FlowNode End()=>new(){Id="end",Kind=FlowNodeKind.Terminate,Type=FlowNodeType.ActEndFlow};
    static void Link(AutomationFlow f,FlowNode a,FlowNode b)=>FlowGraphRules.Connect(f,a,b,"",out _);
    static bool Error(FlowValidator.Report r,string s)=>r.Issues.Any(i=>i.IsError&&i.Message.Contains(s));
    public static int Main()
    {
        var f=new AutomationFlow();var c1=C("1");var c2=C("2");var a=A("a");f.Nodes.AddRange(new[]{c1,c2,a});Link(f,c1,a);Link(f,c2,a);
        var r=FlowValidator.Validate(f);Check(!r.HasError,"多 LD 入口汇入合法");
        Check(r.Issues.All(i=>!i.Message.Contains("否")&&!i.Message.Contains("只有「是」")&&!i.Message.Contains("超时")),"不再存在双出口/条件超时校验");
        var orphan=new AutomationFlow();orphan.Nodes.Add(A("orphan"));Check(Error(FlowValidator.Validate(orphan),"前面没有条件"),"无上游 OUT 拒绝");
        var cycle=new AutomationFlow();var x=C("x");var y=C("y");cycle.Nodes.AddRange(new[]{x,y,A("a")});cycle.Edges.Add(new FlowEdge{From="x",To="y"});cycle.Edges.Add(new FlowEdge{From="y",To="x"});Check(Error(FlowValidator.Validate(cycle),"循环"),"环拒绝");
        var e1=new AutomationFlow();var ec=C("c");var end=End();e1.Nodes.AddRange(new[]{ec,end});Link(e1,ec,end);Check(!FlowValidator.Validate(e1).HasError,"单 END 合法");
        e1.Nodes.Add(new FlowNode{Id="end2",Kind=FlowNodeKind.Terminate,Type=FlowNodeType.ActEndFlow});e1.Edges.Add(new FlowEdge{From="c",To="end2"});Check(Error(FlowValidator.Validate(e1),"最多一个"),"多 END 拒绝");
        var old=new AutomationFlow{EngineVersion=1};old.Active=true;old.Latched.Add("c");var oc=C("c");var oa=A("a");var no=A("no");old.Nodes.AddRange(new[]{oc,oa,no});old.Edges.Add(new FlowEdge{From="c",To="a",Branch="true"});old.Edges.Add(new FlowEdge{From="c",To="no",Branch="false"});old.EnsurePlcModel();Check(old.MigrationNotes.Any(x=>x.Contains("反向分支"))&&old.MigrationNotes.Any(x=>x.Contains("锁存")),"旧复杂图明确生成迁移提示");
        var cfg=new AppConfig();cfg.Actions.Add(new ActionItem{Id="action-1"});
        var edit=new AutomationFlow();var editCondition=C("edit-condition");var action=new FlowNode{Id="a",Kind=FlowNodeKind.Action,Type=FlowNodeType.ActRunAction,Params=new(){{"actionId",""}}};edit.Nodes.AddRange(new[]{editCondition,action});Link(edit,editCondition,action);
        Check(Error(FlowValidator.Validate(edit,cfg),"选择动作"),"未选动作时明确提示");
        action.Set("actionId","action-1");
        Check(!Error(FlowValidator.Validate(edit,cfg),"选择动作"),"选择动作后重新校验，不再提示未填写");
        var owner = new Account { Id = "owner", UserName = "test-owner" };
        cfg.Accounts.Add(owner);
        cfg.Actions.AddRange([
            new ActionItem { Id = "legacy", AccountId = owner.Id },
            new ActionItem { Id = "batch", AccountId = owner.Id, Steps = [new ActionItem { AccountId = owner.Id }] },
            new ActionItem { Id = "primary", AccountId = QuickActionPlan.PrimaryId }
        ]);
        Check(FlowActionBinding.Choices(cfg, owner).Select(choice => choice.Id).SequenceEqual(new[] { "legacy" })
            && FlowActionBinding.ResolveAction("batch", owner, cfg, out _) == null,
            "自动化节点继续只绑定所属账号的单项动作");
        var sessionFlow = new AutomationFlow { AccountId = owner.Id };
        var sessionContact = C("session-owner");
        sessionContact.Type = FlowNodeType.TrigSessionOnline;
        sessionContact.Set("user", owner.UserName);
        var sessionOutput = A("session-output");
        sessionFlow.Nodes.AddRange([sessionContact, sessionOutput]);
        Link(sessionFlow, sessionContact, sessionOutput);
        var structure = FlowValidator.ValidateStructure(sessionFlow);
        Check(!structure.HasError && !FlowValidator.ValidateEnvironment(sessionFlow, cfg).HasError,
            "结构通过后实时校验可用账号");
        cfg.Accounts.Remove(owner);
        Check(!structure.HasError && Error(FlowValidator.ValidateEnvironment(sessionFlow, cfg), "目标账号不存在"),
            "复用结构结果时撤销的目标账号仍拒绝执行");
        cfg.Accounts.Add(owner);
        var repeat=FlowValidator.Validate(f);
        Check(repeat.Issues.Any(i=>!i.IsError&&i.Message.StartsWith("未设置「当天完成」")),"无 END 提示循环执行");
        Check(repeat.Issues.All(i=>!i.Message.Contains("出口未连接")),"末尾动作不再误报出口未连接");
        var withEnd=new AutomationFlow();var wec=C("c");var wea=A("a");var we=End();withEnd.Nodes.AddRange(new[]{wec,wea,we});Link(withEnd,wec,wea);Link(withEnd,wea,we);
        Check(FlowValidator.Validate(withEnd).Issues.All(i=>!i.Message.Contains("循环触发")),"有当天完成时不提示循环触发");
        var duplicate=new AutomationFlow();duplicate.Nodes.AddRange(new[]{C("c"),A("a")});duplicate.Edges.Add(new FlowEdge{From="c",To="a"});duplicate.Edges.Add(new FlowEdge{From="c",To="a"});Check(Error(FlowValidator.Validate(duplicate),"重复连线"),"导入的重复连线拒绝运行");
        var json=System.Text.Json.JsonSerializer.Serialize(old);var copy=System.Text.Json.JsonSerializer.Deserialize<AutomationFlow>(json)!;Check(copy.DailyLatchKey==old.DailyLatchKey&&copy.EngineVersion==2&&copy.Nodes.Count==old.Nodes.Count,"PLC v2 配置 JSON 往返保留");
        var mergeConfig = new AppConfig();
        AutomationFlow Original(string id)
        {
            var source = new AutomationFlow { Id = id, AccountId = "owner", Name = id, EngineVersion = 2 };
            var condition = C("c");
            var executor = A("a");
            var ending = End();
            source.Nodes.AddRange(new[] { condition, executor, ending });
            Link(source, condition, executor);
            Link(source, executor, ending);
            return source;
        }
        var left = Original("left");
        var right = Original("right");
        PlcLogic.CompleteToday(left, DateTime.Now);
        mergeConfig.Automations.AddRange(new[] { left, right });
        var merge = WorkbenchMergeService.CreateDraft(mergeConfig, new[] { "left", "right" });
        Check(!left.Paused && !right.Paused && mergeConfig.Automations.Count == 2, "预览合并保留原流程运行状态");
        Check(merge.Flow.Nodes.Select(n => n.Id).Distinct().Count() == 6
            && merge.Flow.Edges.Count == 4 && !FlowValidator.Validate(merge.Flow).HasError,
            "合并去除编号冲突，保留各自连线和 END");
        var merged = WorkbenchMergeService.Commit(mergeConfig, merge.Flow, merge);
        Check(left.Paused && right.Paused && mergeConfig.Automations.Count == 3 && merged.EndLatchDays.Count == 1,
            "保存合并后暂停并保留原流程，沿用来源 END 的今天状态");

        var queueField = FlowNodeCatalog.Get(FlowNodeType.ActStartGroups)!.Params.Single(p => p.Key == "bgiQueueMode");
        Check(queueField.Options.SequenceEqual(new[] { "打断立即执行|Preempt" })
            && queueField.Hint == FlowNodeCatalog.BgiQueueHint
            && queueField.Hint.Contains("此方式会干扰茶包助手运行。联机前等待时请勿使用。", StringComparison.Ordinal),
            "茶包助手接口目录只提供打断模式并提示联机前等待");
        var legacyQueue = new AutomationFlow();
        legacyQueue.Nodes.Add(new FlowNode { Id = "bgi", Kind = FlowNodeKind.Action, Type = FlowNodeType.ActStartGroups,
            Params = new() { ["bgiQueueMode"] = "AfterGroup", ["bgiQueueResumeAfterPreempt"] = "true" } });
        var savedQueue = FlowEdits.Commit(legacyQueue, null, DateTime.Now, null).Nodes.Single();
        Check(savedQueue.Get("bgiQueueMode") == "Preempt" && !savedQueue.GetBool("bgiQueueResumeAfterPreempt", false),
            "旧插队配置保存为单一打断模式");
        var notificationType = FlowNodeCatalog.Get(FlowNodeType.ActSendThirdPartyNotification)!;
        Check((int)notificationType.Type == 51 && notificationType.Kind == FlowNodeKind.Action
            && notificationType.Params.Single(p => p.Key == "channels").Kind == FlowParamKind.NotificationChannels
            && notificationType.Params.Single(p => p.Key == "sendRawLog").Default == "true"
            && notificationType.Params.Single(p => p.Key == "sendScreenshot").Default == "false"
            && FlowNodeCatalog.Get(FlowNodeType.ActSendQqScreenshot)?.Title == "发送 QQ 截图",
            "通知节点公开多选渠道、两个内容默认值，保留旧 QQ 截图节点");
        var notificationFlow = new AutomationFlow();
        var trigger = C("notification-trigger");
        var notification = new FlowNode { Id = "notify", Type = FlowNodeType.ActSendThirdPartyNotification, Kind = FlowNodeKind.Action };
        notificationFlow.Nodes.AddRange([trigger, notification]);
        Link(notificationFlow, trigger, notification);
        notification.Set("channels", " ,  ,");
        Check(Error(FlowValidator.Validate(notificationFlow), "至少需要选择一个通知渠道"), "仅空白和分隔符也拒绝保存");
        notification.Set("channels", "saved-offline,active-test,saved-offline");
        Check(FlowNodeCatalog.ReadNotificationChannels(notification.Get("channels")).SequenceEqual(["saved-offline", "active-test"])
            && !FlowValidator.Validate(notificationFlow).HasError, "保留已选择的渠道 ID，默认发送原文");
        notification.Set("sendRawLog", "false");
        Check(Error(FlowValidator.Validate(notificationFlow), "至少需要选择一项发送内容"), "关闭两项发送内容时拒绝保存");
        notification.Set("sendScreenshot", "true");
        Check(!FlowValidator.Validate(notificationFlow).HasError, "允许只发送截图");
        notification.Set("sendRawLog", "true");
        var notificationCopy = FlowEdits.Commit(FlowEdits.DraftOf(notificationFlow), null, DateTime.Now, null)
            .Nodes.Single(node => node.Type == FlowNodeType.ActSendThirdPartyNotification);
        Check(notificationCopy.Get("channels") == notification.Get("channels") && notificationCopy.GetBool("sendScreenshot", false)
            && notificationCopy.GetBool("sendRawLog", false), "流程草稿保存保留未知渠道及并选内容");
        CheckScheduleEdit();
        Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
    }

    private static void CheckScheduleEdit()
    {
        var now = new DateTime(2026, 12, 5, 21, 0, 0);
        var live = new AutomationFlow { EngineVersion = 2, AccountId = "owner", RunCount = 7 };
        void AddSchedule(string id)
        {
            var schedule = new FlowNode { Id = id, Type = FlowNodeType.TrigSchedule, Kind = FlowNodeKind.Condition };
            schedule.Set("time", "23:42:00");
            schedule.Set("stepSeconds", "120");
            var output = A(id + "-action");
            var end = new FlowNode { Id = id + "-end", Type = FlowNodeType.ActEndFlow, Kind = FlowNodeKind.Terminate };
            live.Nodes.AddRange([schedule, output, end]);
            Link(live, schedule, output);
            Link(live, output, end);
            live.ScheduleFireCount[id] = 3;
            live.ScheduleLastTriggeredDay[id] = now.Date;
            live.ScheduleCycleDay[id] = "2026-12-05";
            live.SatisfiedContacts.Add(id);
            PlcLogic.SetEndToday(live, end, now, enabled: false);
        }
        AddSchedule("changed");
        AddSchedule("other");
        live.ActionResults["changed-action"] = new() { Ok = true };
        live.RunningActions["changed-action"] = new() { Ok = false, Message = "结果待确认" };
        var draft = FlowEdits.DraftOf(live);
        var changed = draft.FindNode("changed")!;
        changed.Set("time", "23:42");
        Check(FlowEdits.Commit(draft, live, now, null).ScheduleFireCount[changed.Id] == 3,
            "等效时刻格式保留定时进度");
        changed.Set("time", "22:18:30");
        FlowEdits.ReadRuntime(draft, live, now, null);
        Check(PlcSchedule.Next(draft, changed, now) is { StepIndex: 0 } preview && preview.At == now.Date.AddHours(22).AddMinutes(18).AddSeconds(30),
            "定时修改预览按新时间从第一轮计算");
        var saved = FlowEdits.Commit(draft, live, now, null);
        Check(!saved.ScheduleFireCount.ContainsKey(changed.Id) && !saved.ScheduleCycleDay.ContainsKey(changed.Id) &&
            !saved.ScheduleLastTriggeredDay.ContainsKey(changed.Id) && !saved.SatisfiedContacts.Contains(changed.Id) &&
            !saved.ActionResults.ContainsKey("changed-action") && !PlcLogic.IsEndComplete(saved, saved.FindNode("changed-end")!, now),
            "定时修改清理旧计数、触发记录、旧动作结果和关联的当天完成状态");
        Check(saved.ScheduleFireCount["other"] == 3 && PlcLogic.IsEndComplete(saved, saved.FindNode("other-end")!, now) &&
            saved.RunCount == 7 && saved.RunningActions.ContainsKey("changed-action") && live.ScheduleFireCount[changed.Id] == 3 &&
            live.ActionResults.ContainsKey("changed-action"), "保留其他路径、历史和未确认动作，并且不修改原保存对象");

        foreach (var (key, value) in new[] { ("stepSeconds", "240"), ("resetAfter", "3"), ("catchUpHours", "2") })
        {
            var parameterDraft = FlowEdits.DraftOf(live);
            parameterDraft.FindNode(changed.Id)!.Set(key, value);
            Check(!FlowEdits.Commit(parameterDraft, live, now, null).ScheduleFireCount.ContainsKey(changed.Id),
                $"编辑定时参数 {key} 重置定时进度");
        }
    }
}
