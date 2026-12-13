using System;using System.Collections.Generic;using System.Threading;using System.Threading.Tasks;using SoulLink.Services;
public static class BgiStartGuardCheck
{
 static bool running = true;
 static int fails;static void Check(bool ok,string s){Console.WriteLine((ok?"ok   ":"FAIL ")+s);if(!ok)fails++;}
 public static async Task<int> Main()
 {
  await VerifyGroupWriteAsync();
  string exe=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"isolated-only","BetterGI.exe");
  var steps=new List<string>();bool allowStop=true,allowClose=true,allowExit=true;
  string via="relay";
  var ports=new BgiStartGuard.Ports{
    IsRunning=(s,e)=>running, Hotkey=(s,e)=>"F12", FindPid=(s,e)=>{steps.Add("find-pid");return 4321;},
    StopScript=(sid,pid,hk,c)=>{steps.Add("send:"+via+":"+pid);return Task.FromResult((true,via,via));},
    ScriptStopped=(s,hk,c)=>{steps.Add("confirm-script:"+hk);return Task.FromResult(allowStop);},
    CloseProcesses=(s,e,c)=>{steps.Add("close");return Task.FromResult(allowClose);},
    ConfirmExited=(s,e,c)=>{steps.Add("confirm-exit:"+e);return Task.FromResult(allowExit);}};

  var ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,ports);
  // ★ hotkey 会一路传到 ScriptStopped（日志按键名判定要用），所以断言里带 :F12
  Check(ok.Ok&&string.Join(",",steps)=="find-pid,send:relay:4321,confirm-script:F12,close,confirm-exit:"+exe,"完整顺序：找pid→投送通道发键→等F12确认→关闭→确认退出");
  Check(ok.StopMethod=="relay","StopMethod 记录为 relay");

  // 投送不通 → 兜底消息
  steps.Clear(); via="postmessage";
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,ports);
  Check(ok.Ok&&steps.Contains("send:postmessage:4321"),"投送通道不可用时改用窗口消息");
  Check(ok.StopMethod=="postmessage","StopMethod 记录为 postmessage");

  // 有快捷键但没等到日志 → 仍然杀进程（用户要求）
  steps.Clear(); via="relay"; allowStop=false;
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,ports);
  Check(ok.Ok&&steps.Contains("close")&&steps.Contains("confirm-exit:"+exe),"没等到停止日志仍然杀进程并确认退出");

  // 两条都发不出去 → 不崩，仍然杀进程
  steps.Clear(); allowStop=true;
  var noSend=new BgiStartGuard.Ports{
    IsRunning=(s,e)=>true, Hotkey=(s,e)=>"F12", FindPid=(s,e)=>0,
    StopScript=(sid,pid,hk,c)=>{steps.Add("send-failed");return Task.FromResult((false,"none","两条都不通"));},
    CloseProcesses=(s,e,c)=>{steps.Add("close");return Task.FromResult(true);},
    ConfirmExited=(s,e,c)=>{steps.Add("exit");return Task.FromResult(true);}};
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,noSend);
  Check(ok.Ok&&ok.ProcessExited&&steps.Contains("close"),"两条通道都失败时仍然关闭并确认进程退出");

  // 关闭失败 → 阻止
  steps.Clear(); allowClose=false;
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,ports);
  Check(!ok.Ok&&!steps.Contains("confirm-exit:"+exe),"关闭失败时不继续");

  // 没退干净 → 阻止
  steps.Clear();allowClose=true;allowExit=false;
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,ports);
  Check(!ok.Ok&&!ok.ProcessExited,"进程未退出时启动被拒绝");

  // 没有快捷键 → 直接杀进程
  steps.Clear();
  var noKey=new BgiStartGuard.Ports{
    IsRunning=(s,e)=>running, Hotkey=(s,e)=>"", FindPid=(s,e)=>{steps.Add("find-pid");return 4321;},
    StopScript=(sid,pid,hk,c)=>{steps.Add("send");return Task.FromResult((true,"x","x"));},
    CloseProcesses=(s,e,c)=>{steps.Add("direct-close");return Task.FromResult(true);},
    ConfirmExited=(s,e,c)=>{steps.Add("exit");return Task.FromResult(true);}};
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,noKey);
  Check(ok.Ok&&string.Join(",",steps)=="direct-close,exit","没有快捷键时直接关闭");

  steps.Clear();
  int authorizations = 0;
  ok = await BgiStartGuard.BeforeStartAsync(2, exe, default, ports,
      authorize: () => ++authorizations == 1);
  Check(!ok.Ok && steps.Contains("send:relay:4321") && !steps.Contains("close"), "发停止键后撤销授权时不再关闭 BGI");

  steps.Clear();
  ok = await BgiStartGuard.BeforeStartAsync(2, exe, default, noKey, authorize: () => false);
  Check(!ok.Ok && steps.Count == 0, "关闭前授权不通过时无进程操作");

  steps.Clear();running=false;
  ok=await BgiStartGuard.BeforeStartAsync(2,exe,default,noKey);
  Check(ok.Ok&&!ok.ProcessExited&&steps.Count==0,"BGI 未运行时直接继续");

  steps.Clear(); running=true;
  foreach (string invalid in new[] { "", "BetterGI.exe", System.IO.Path.ChangeExtension(exe, ".bat") })
  {
    var rejected = await BgiStartGuard.BeforeStartAsync(2, invalid, default, ports);
    Check(!rejected.Ok && steps.Count == 0, "缺少完整 BetterGI 路径不会发送按键或关闭实例");
  }
  var wrongSession = await BgiStartGuard.BeforeStartAsync(-1, exe, default, ports);
  Check(!wrongSession.Ok && steps.Count == 0, "未知会话不能进入清场");
  var exitedBeforeSend = await BgiTaskPreparer.SendStopHotkeyAsync(2, int.MaxValue, "F12", default, () => false);
  Check(!exitedBeforeSend.Sent, "发送前进程已退出时不回报已发送停止键");
  var noWindow = await BgiTaskPreparer.SendStopHotkeyAsync(2, int.MaxValue, "F12", default, () => true);
  Check(!noWindow.Sent, "没有目标窗口时不回报窗口消息发送成功");
  Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
 }

 static async Task VerifyGroupWriteAsync()
 {
  var path = Path.GetTempFileName();
  try
  {
   File.WriteAllBytes(path, [1]);
   int attempts = 0;
   var result = await BgiGroupWrite.PrepareAsync(path, data =>
   {
    if (++attempts == 1) File.WriteAllBytes(path, [2]);
    return [..data, 3];
   }, () => true, default);
   Check(result.Status == BgiGroupWrite.Result.Verified && attempts == 2 &&
    File.ReadAllBytes(path).SequenceEqual(new byte[]{2,3}), "退出时回写配置后基于最新版本重新准备");
   attempts = 0;
   result = await BgiGroupWrite.PrepareAsync(path, data =>
   {
    File.WriteAllBytes(path, [(byte)++attempts]);
    return data;
   }, () => true, default);
   Check(result.Status == BgiGroupWrite.Result.ChangedBeforeWrite && attempts == 3, "持续冲突有界退出");
   int guards = 0;
   result = await BgiGroupWrite.PrepareAsync(path, _ => [9], () => ++guards < 3, default);
   Check(result.Status == BgiGroupWrite.Result.GuardLost && guards == 3 && File.ReadAllBytes(path)[0] == 3,
    "车次失效不能重试或覆盖配置");
   result = await BgiGroupWrite.PrepareAsync(path, _ => null, () => true, default);
   Check(result.Status == BgiGroupWrite.Result.InvalidGroup, "失效配置组阻止启动");
  }
  finally { File.Delete(path); }
 }
}
