using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Services;
public static class BgiDataCenterCheck
{
 static int fails;static void Check(bool ok,string s){Console.WriteLine((ok?"ok   ":"FAIL ")+s);if(!ok)fails++;}
 static string Account(string root,string name,string key,string group,string dragon)
 {
  string path=Path.Combine(root,name);Directory.CreateDirectory(Path.Combine(path,"User","ScriptGroup"));Directory.CreateDirectory(Path.Combine(path,"User","OneDragon"));
  File.WriteAllText(Path.Combine(path,"User","config.json"),"{\"cancelTaskHotkey\":\""+key+"\",\"cancelTaskHotkeyType\":\"KeyboardMonitor\"}");
  File.WriteAllText(Path.Combine(path,"User","ScriptGroup",group+".json"),"{}");File.WriteAllText(Path.Combine(path,"User","OneDragon",dragon+".json"),"{}");return path;
 }
 public static int Main()
 {
  string root=Path.Combine(Path.GetTempPath(),"SoulLink-BgiDataCenter-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  string a=Account(root,"A","F12","A-组","A-龙"),b=Account(root,"B","NumPad9","B-组","B-龙");
  var da=BgiDataCenter.ReadFiles("A",Path.Combine(a,"BetterGI.exe"));var db=BgiDataCenter.ReadFiles("B",Path.Combine(b,"BetterGI.exe"));
  Check(da.OneDragonConfigs[0]=="A-龙"&&da.ScriptGroups[0]=="A-组"&&da.CancelTaskHotkey=="F12"&&da.CancelTaskHotkeyType=="KeyboardMonitor","账号 A 读取自己的目录和快捷键");
  Check(db.OneDragonConfigs[0]=="B-龙"&&db.ScriptGroups[0]=="B-组"&&db.CancelTaskHotkey=="NumPad9","账号 B 不串用 A 的数据");
Check(string.Equals(da.DirectoryOf("User"),Path.Combine(a,"User"),StringComparison.OrdinalIgnoreCase),"配置目录跟随账号路径");
  var empty=BgiDataCenter.ReadFiles("C","");Check(empty.Error.Contains("尚未设置")&&empty.ScriptGroups.Count==0,"没有路径时返回明确状态而非借用其它账号");
  File.WriteAllText(Path.Combine(a,"User","config.json"),"{\"cancelTaskHotkey\":\"F11\",\"cancelTaskHotkeyType\":\"KeyboardMonitor\"}");
  var changed=BgiDataCenter.ReadFiles("A",Path.Combine(a,"BetterGI.exe"));Check(changed.CancelTaskHotkey=="F11","配置文件变更后重新读取快捷键");
  var all=new List<BgiAccountData>();
  foreach(var name in new[]{"A1","A2","A3","lummy"})
  {string p=Account(root,name,"F12",name+"-组",name+"-龙");all.Add(BgiDataCenter.ReadFiles(name,Path.Combine(p,"BetterGI.exe")));}
  Check(all.Count==4&&all.Select(x=>x.UserName).Distinct().Count()==4,"保存四个账号就分别读取四个账号，不限制双账号");
  Check(all.All(x=>x.ScriptGroups.Count==1&&x.OneDragonConfigs.Count==1),"每个保存账号都有自己的配置目录");
  File.WriteAllText(Path.Combine(a,"User","config.json"),"{\"cancelTaskHotkey\":\"F12\",\"cancelTaskHotkeyType\":\"KeyboardMonitor\",\"autoPickEnabled\":true}");
  var filtered=BgiDataCenter.ReadFiles("A",Path.Combine(a,"BetterGI.exe"));
  Check(filtered.Hotkeys.Count==1&&filtered.Hotkeys.ContainsKey("cancelTaskHotkey"),"快捷键集合不包含监听类型和启用开关");
  Check(filtered.DisplayHotkeys.Count==1&&filtered.DisplayHotkeys[0].Name=="停止当前脚本"&&filtered.DisplayHotkeys[0].Key=="F12","只输出中文功能名和明确按键");
  try
  {
   CheckPublicTask(a);
   CheckUpdateBindings(a, b);
  }
  finally { Directory.Delete(root, recursive: true); }
  Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
 }

 static void CheckUpdateBindings(string firstInstall, string secondInstall)
 {
  string firstExe = Path.Combine(firstInstall, "BetterGI.exe");
  string secondExe = Path.Combine(secondInstall, "BetterGI.exe");
  var config = App.Config;
  config.Accounts.Add(new("Selected"));
  config.Accounts.Add(new("Previous"));
  BgiDataCenter.SetPath("Selected", firstExe);
  BgiDataCenter.SetPath("Previous", firstExe);
  config.Settings.SetBgiUpdateAction("Previous", new(true));
  Check(BgiPathResolver.HasSharedBoundDirectory("Selected", firstExe), "已配置账号的同目录绑定继续受保护");

  config.Accounts.RemoveAll(account => account.UserName == "Previous");
  Check(!BgiPathResolver.HasSharedBoundDirectory("Selected", firstExe) &&
   BgiPathResolver.FindConflictingUpdateBinding("Selected", firstExe) == "Previous",
   "移除 RDP 账号保留目录绑定，仍阻止更新并指出冲突账号");
  config.Settings.BgiPaths["PREVIOUS"] = firstExe;
  BgiDataCenter.ClearPath("Previous");
  Check(!config.Settings.BgiPaths.ContainsKey("Previous") && !config.Settings.BgiPaths.ContainsKey("PREVIOUS") &&
   !config.Settings.BgiPinnedUsers.Contains("Previous") && !config.Settings.BgiActions.ContainsKey("Previous"),
   "解绑清除旧路径、大小写重复和更新后任务");
  var suggestions = BgiPathResolver.ResolveMany(["Previous"], persist: false);
  Check(suggestions["Previous"].Path == firstExe && BgiPathResolver.FindConflictingUpdateBinding("Selected", firstExe) == null,
   "刷新可以提示历史路径，不能恢复已解除的目录绑定");
  Check(config.Settings.BgiPaths["Selected"] == firstExe,
   "解绑其他账号后保留选中账号的路径");
  BgiDataCenter.SetPath("Previous", secondExe);
  Check(BgiPathResolver.FindConflictingUpdateBinding("Selected", firstExe, matchBareAccount: true) == null,
   "各自绑定独立安装目录可继续通过更新目录验证");
  config.Settings.BgiPaths[@".\Selected"] = firstExe;
  Check(BgiPathResolver.FindConflictingUpdateBinding("Selected", firstExe, matchBareAccount: true) == null,
   "普通更新继续识别同一用户的本机限定账号名");
 }

 static void CheckPublicTask(string install)
 {
  const int targetPid = 4120;
  const string dragon = "BetterGenshinImpact.GameTask.OneDragon.OneDragonTask";
  const string oldDragon = "BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel";
  const string script = "BetterGenshinImpact.Service.ScriptService";
  const string runner = "BetterGenshinImpact.GameTask.TaskRunner";
  const string hotkey = "BetterGenshinImpact.ViewModel.Pages.HotKeyPageViewModel";
  const string control = "BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel";
  var now = DateTime.Now.AddMinutes(-1);
  var start = now.AddSeconds(-5).ToUniversalTime();
  string exe = Path.Combine(install, "BetterGI.exe");
  string file = BgiDailyLogProbe.ExpectedPath(exe, now.Date);
  Directory.CreateDirectory(Path.GetDirectoryName(file)!);

  string Line(int offset, string logger, string body, int? pid = null, string role = "Primary")
  {
   string scope = pid.HasValue ? $"[{role}:S4:P{pid}:T1] " : "";
   return $"[{now.AddSeconds(offset):yyyy-MM-dd HH:mm:ss.fff}] [INF] {scope}{logger}\r\n{body}\r\n\r\n";
  }
  string Start(int offset, string name = "采集", int? pid = null, string role = "Primary")
   => Line(offset, script, $"配置组 \"{name}\" 加载完成，共1个脚本，开始执行", pid, role)
    + Line(offset + 1, script, "→ 开始执行JS脚本: \"实际脚本\"", pid, role);
  BgiActiveTask? Resolve(string logs, DateTime? processStart = null)
  {
   File.WriteAllText(file, logs);
   return BgiDataCenter.ResolvePublicActiveTask(exe, targetPid, processStart ?? start);
  }

  string active = Line(0, dragon, "启用一条龙配置：\"每日任务\"")
   + Line(1, dragon, "配置组任务执行: 1/2") + Start(2);
  var outer = Resolve(active);
  Check(outer is { Kind: BgiActiveTaskKind.OneDragon, Name: "每日任务", CurrentStep: "采集" },
   "公开版一条龙保留真实父名称和正在执行的子配置组");
  Check(Resolve(active.Replace(dragon, oldDragon)) is { Kind: BgiActiveTaskKind.OneDragon },
   "兼容旧版一条龙日志记录器");
  Check(Resolve(active + Line(4, runner, "→ \"任务结束\"")) == null,
   "当前子配置组结束后不沿用上一项");
  Check(Resolve(active + Line(4, runner, "→ \"任务结束\"")
   + Line(5, dragon, "配置组任务执行: 2/2") + Start(6, "背包扫描")) is
   { Kind: BgiActiveTaskKind.OneDragon, Name: "每日任务", CurrentStep: "背包扫描" } changed
   && changed.Identity != outer?.Identity, "下一项与上一项使用不同恢复标识");
  Check(Resolve(active + Line(4, dragon, "一条龙和配置组任务结束") + Start(5, "独立配置")) is
   { Kind: BgiActiveTaskKind.Group, Name: "独立配置", CurrentStep: "实际脚本" },
   "原一条龙结束后按独立配置组识别");
  Check(Resolve(active + Line(4, runner, "→ \"一条龙任务结束\"") + Start(5, "独立配置")) is
   { Kind: BgiActiveTaskKind.Group, Name: "独立配置" }, "支持新版一条龙外层任务结束");
  Check(Resolve(active + Line(4, hotkey, "检测到您配置的停止快捷键F12按下，停止当前执行任务")) == null,
   "收到停止指令即清除恢复证据");
  Check(Resolve(active + Line(4, script, "取消执行配置组: \"The operation was canceled.\"")) == null,
   "取消执行的旧子配置组不能被恢复");
  Check(Resolve(Line(0, dragon, "启用一条龙配置：每日任务") + Start(1)) == null,
   "没有父级分派的组不能被当作一条龙子项");
  Check(Resolve(Line(0, dragon, "配置组任务执行: 1/2") + Start(1)) == null,
   "缺失父级开始记录的子项不能被当作独立组");
  Check(Resolve(active + Line(4, dragon, "一条龙任务执行: 1/2")) == null,
   "只有内置任务序号时不猜测子项名称");
  Check(Resolve(Start(0, pid: targetPid + 1)) == null && Resolve(Start(0, pid: targetPid), now.AddSeconds(2).ToUniversalTime()) == null,
   "过滤其它进程以及选定进程启动前的旧记录");
  Check(Resolve(Start(0, pid: targetPid, role: "ChildSession")) is { Kind: BgiActiveTaskKind.Group },
   "子实例日志仅在明确匹配选定 PID 时使用");
  Check(Resolve(Line(0, control, "开始连续执行选中配置组:\"采集,背包扫描\"")
   + Line(1, runner, "→ \"任务启动！\"") + Start(2) + Line(4, runner, "→ \"任务结束\"")
   + Start(5, "背包扫描")) == null, "不能把多个连续配置组中当前的一组当作整个任务");
  Check(Resolve(Line(0, control, "开始连续执行选中配置组:\"采集\"")
   + Line(1, runner, "→ \"任务启动！\"") + Start(2)) is { Kind: BgiActiveTaskKind.Group, Name: "采集" },
   "官方单组入口仍按确切名称恢复");
  var group = Resolve(Start(0));
  Check(Resolve(Start(0) + Line(2, script, "→ 开始执行键鼠脚本: \"下一脚本\"")) is
   { Kind: BgiActiveTaskKind.Group, CurrentStep: "下一脚本" } sameGroup && sameGroup.Identity == group?.Identity,
   "同一配置组的脚本切换保持运行身份，更新时只从组开头重新执行");
  Check(Resolve(Start(0) + "尚未写完的新日志") == null, "尾部日志未写完时暂缓识别");

  DateTime? Completed(string logs, BgiActiveTaskKind kind, string name)
  {
   var parser = new BgiPublicTaskLog(targetPid, start, DateTime.Now, true, kind, name);
   var stream = new BgiLogParser.Stream();
   // Lifecycle headers and their payloads may arrive in different reads.
   foreach (string line in logs.Split('\n'))
    parser.Read(new BgiLogBatch(line + "\n", file, stream: stream), file, 0);
   return parser.CompletedAt;
  }
  string groupDone = Line(5, script, "配置组 \"采集\" 执行结束");
  Check(Completed(Start(0) + Line(4, runner, "→ \"任务结束\"") + groupDone, BgiActiveTaskKind.Group, "采集") == now.AddSeconds(5).AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond)),
   "单人配置组必须由同一次启动且同名的正常结束确认");
  Check(Completed(groupDone, BgiActiveTaskKind.Group, "采集") == null &&
   Completed(Start(0, pid: targetPid + 1) + groupDone, BgiActiveTaskKind.Group, "采集") == null,
   "旧配置组结尾和其它进程的启动都无法释放后续动作");
  Check(Completed(Start(0) + Line(4, hotkey, "检测到您配置的停止快捷键F12按下，停止当前执行任务") + groupDone,
   BgiActiveTaskKind.Group, "采集") == null, "停止后出现的清理日志不能作为批发成功");
  string dragonDone = Line(6, runner, "→ \"一条龙任务结束\"");
  Check(Completed(active + groupDone + dragonDone, BgiActiveTaskKind.OneDragon, "每日任务") != null,
   "选中的一条龙实际结束后才能继续");
  Check(Completed(active + groupDone, BgiActiveTaskKind.OneDragon, "每日任务") == null &&
   Completed(active + groupDone + Line(5, dragon, "一条龙执行失败") + dragonDone, BgiActiveTaskKind.OneDragon, "每日任务") == null &&
   Completed(active + groupDone + dragonDone, BgiActiveTaskKind.OneDragon, "其它计划") == null,
   "子配置组结束、失败和同进程的其它一条龙均不可作完成凭证");

  Func<BgiDragonStart> Probe(string plan = "每日任务")
  {
   var baseline = BgiDataCenter.ReadTaskLogBaseline(exe, now);
   return BgiDataCenter.WatchDragonStart(new(exe, plan, true, targetPid, start, baseline.Day,
       baseline.Offset, baseline.Identity, baseline.Fingerprint), 4);
  }
  const string gate = "BetterGenshinImpact.GameTask.Common.TaskControl";
  string selection = Line(0, oldDragon, "启用一条龙配置：每日任务", targetPid)
    + Line(1, oldDragon, "启用任务总数量: 4", targetPid);
  string native = Line(2, oldDragon, "一条龙任务执行: 1/2", targetPid);
  string groups = Line(2, oldDragon, "配置组任务执行: 1/4", targetPid)
    + Line(3, script, "配置组 \"采集\" 加载完成，共1个脚本，开始执行", targetPid);
  string launched = Line(4, runner, "→ \"任务启动！\"", targetPid);
  File.WriteAllText(file, selection + native);
  var failure = Probe();
  File.AppendAllText(file, selection + Line(2, gate, "游戏启动准备失败，未开始执行任务", targetPid + 1)
    + native.Replace(":S4:", ":S5:") + native.Replace(":T1]", ":T2]") + Line(2, script, "一条龙执行失败", targetPid));
  Check(failure() == BgiDragonStart.Waiting, "旧运行、选择配置、其他进程、会话、实例及脚本文案都不能确认启动结果");
  File.AppendAllText(file, Line(3, gate, "游戏启动准备失败，未开始执行任务：\"游戏窗口不能最小化\"", targetPid)
    + Line(4, oldDragon, "一条龙执行失败", targetPid));
  Check(failure() == BgiDragonStart.GameMinimized, "识别前台回执之前的最小化失败并保留具体原因");
  var success = Probe();
  File.AppendAllText(file, selection + groups + launched.TrimEnd());
  Check(success() == BgiDragonStart.Waiting, "配置组分派与未写完的启动行不能提前计成功");
  File.AppendAllText(file, "\r\n");
  Check(success() == BgiDragonStart.Started && failure() == BgiDragonStart.GameMinimized,
    "新的子任务启动可确认本次一条龙，不能覆盖上次启动失败");
  var wrong = Probe("另一配置");
  var defaultPlan = Probe("");
  File.AppendAllText(file, (selection + native).Replace(oldDragon, dragon));
  Check(wrong() == BgiDragonStart.Unavailable && defaultPlan() == BgiDragonStart.Started,
    "具名任务必须匹配，默认一条龙支持原生步骤");
  var cancelled = Probe();
  File.AppendAllText(file, selection + Line(2, oldDragon, "一条龙在启动阶段被取消", targetPid) + native);
  Check(cancelled() == BgiDragonStart.Cancelled, "启动取消后不能沿用新的任务证据");
  var failed = Probe();
  File.AppendAllText(file, selection + Line(2, oldDragon, "一条龙执行失败", targetPid));
  Check(failed() == BgiDragonStart.Failed, "即使没有前置异常详情，也识别明确失败");
  var reset = Probe();
  File.WriteAllText(file, selection + native);
  Check(reset() == BgiDragonStart.Unavailable, "日志重写时不接受新文件的成功记录");
 }
}
