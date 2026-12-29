using System;using System.Linq;using System.Reflection;using System.Windows;using System.Windows.Controls;using SoulLink.Models;using SoulLink.Views;
public static class FlowEditorCheck
{
 static int fails;static void Check(bool ok,string s){Console.WriteLine((ok?"ok   ":"FAIL ")+s);if(!ok)fails++;}
 [STAThread]public static int Main(string[] args)
 {
  _=new Application();Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml",UriKind.Absolute)});
  var cfg=new AppConfig();var account=new Account{Id="a",UserName="tester"};cfg.Accounts.Add(account);
  if (args is ["system-commands"]) return CheckSystemCommands(cfg, account);
  if (args is ["notifications"]) return CheckNotifications(cfg, account);
  if (args is ["launch-modes"]) return CheckLaunchModes(cfg, account);
  var loop=new AutomationFlow{AccountId="a"};var c1=new FlowNode{Id="c1",Kind=FlowNodeKind.Condition,Type=FlowNodeType.CondTimeRange};loop.Nodes.Add(c1);
  try
  {
   var e1=new FlowEditorWindow(loop,account,cfg);
   var state=(TextBlock)typeof(FlowEditorWindow).GetField("DailyStateText",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(e1)!;
   Check(state.Text.Contains("今日会运行")&&state.Text.Contains("重复"),"无 END 的流程明确显示今日会运行且可重复");e1.Close();

   var daily=new AutomationFlow{AccountId="a"};var c2=new FlowNode{Id="c2",Kind=FlowNodeKind.Condition,Type=FlowNodeType.CondTimeRange};var end=new FlowNode{Id="e",Kind=FlowNodeKind.Terminate,Type=FlowNodeType.ActEndFlow,DayBoundaryHour=4};daily.Nodes.AddRange(new[]{c2,end});daily.Edges.Add(new FlowEdge{From="c2",To="e"});
   daily.DailyLatchKey=PlcLogic.DayKey(DateTime.Now,4);daily.RunComplete=true;
   cfg.Automations.Add(daily);
   var e2=new FlowEditorWindow(daily,account,cfg);
   var draft=(AutomationFlow)typeof(FlowEditorWindow).GetField("_flow",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(e2)!;
   void CommitDraft()
   {
       const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
       var saved = typeof(FlowEditorWindow).GetMethod("CommitFlowDraft", flags)!.Invoke(e2, null);
       typeof(FlowEditorWindow).GetMethod("FinishFlowDraft", flags)!.Invoke(e2, new[] { saved });
   }
   var canvas=(SoulLink.Controls.FlowCanvas)typeof(FlowEditorWindow).GetField("Canvas",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(e2)!;
   canvas.Select(draft.FindNode(end.Id)!);
   var panel=(StackPanel)typeof(FlowEditorWindow).GetField("PropPanel",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(e2)!;
   var combos=panel.Children.OfType<ComboBox>()
       .Where(b=>b.Items.OfType<ComboBoxItem>().Any(i=>(i.Content as string)?.Contains("04:00")==true)).ToList();
   var checks=panel.Children.OfType<CheckBox>().Where(b=>(b.Content as string)?.Contains("今天运行")==true).ToList();
   Check(combos.Count>=1&&combos[0].Items.Count==2,"END 节点属性内提供 00:00/04:00 日界");
   Check(checks.Count==1,"END 节点提供今日运行开关");
   checks[0].IsChecked=true;
   Check(daily.IsDailyComplete && !draft.IsDailyComplete,"恢复今日运行先预览，不影响正在运行的配置");
   CommitDraft();
   Check(!cfg.Automations.Single().IsDailyComplete,"保存后恢复今日运行");
   checks[0].IsChecked=false;
   Check(!cfg.Automations.Single().IsDailyComplete && draft.IsDailyComplete,"取消勾选仅修改草稿");
   CommitDraft();
   Check(cfg.Automations.Single().IsDailyComplete,"保存后设为今日不运行");
   e2.Close();
  }
  catch(Exception ex){Console.WriteLine("FAIL "+ex);fails++;}
  Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
 }

 private static int CheckSystemCommands(AppConfig config, Account account)
 {
     var flow = new AutomationFlow { AccountId = account.Id };
     var trigger = new FlowNode { Type = FlowNodeType.TrigManual, Kind = FlowNodeKind.Condition };
     var shell = new FlowNode { Type = FlowNodeType.ActShell, Kind = FlowNodeKind.Action };
     var power = new FlowNode { Type = FlowNodeType.ActPowerOptions, Kind = FlowNodeKind.Action };
     flow.Nodes.AddRange([trigger, shell, power]);
     flow.Edges.AddRange([new() { From = trigger.Id, To = shell.Id }, new() { From = shell.Id, To = power.Id }]);
     if (FlowNodeCatalog.Get(shell.Type) == null)
     {
         Check(FlowNodeCatalog.Get(power.Type) == null && SoulLink.Services.FlowValidator.Validate(flow).HasError,
             "缺少桌面专属动作权限检查时不能启用命令或电源节点");
         return fails;
     }
     var editor = new FlowEditorWindow(flow, account, config);
     try
     {
         T Field<T>(string name) => (T)typeof(FlowEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
         var draft = Field<AutomationFlow>("_flow");
         var canvas = Field<SoulLink.Controls.FlowCanvas>("Canvas");
         var panel = Field<StackPanel>("PropPanel");
         T Control<T>(string key) where T : FrameworkElement => Descendants(panel).OfType<T>().Single(x => Equals(x.Tag, key));
         var blank = SoulLink.Services.FlowValidator.Validate(draft);
         Check(blank.Issues.Any(i => i.IsError && i.ParamKey == "power") && blank.Issues.Any(i => i.IsError && i.ParamKey == "command"),
             "空脚本和未选电源操作无法运行");
         canvas.Select(draft.FindNode(shell.Id)!);
         var mode = Control<ComboBox>("shellMode");
         var text = Control<TextBox>("command");
         var path = Control<TextBox>("path");
         Check(mode.Items.OfType<ComboBoxItem>().Select(x => x.Tag).SequenceEqual(["powershell","cmd","bat","file"]) &&
             mode.SelectedIndex == 0 && text.AcceptsReturn && text.IsTabStop && mode.IsTabStop, "四种 Shell 模式和可键盘编辑的多行输入框");
         mode.SelectedIndex = 3;
         Check(((StackPanel)text.Parent).Visibility == Visibility.Collapsed &&
             ((StackPanel)((Grid)path.Parent).Parent).Visibility == Visibility.Visible, "选择 BAT 文件显示路径输入框");
         mode.SelectedIndex = 1;
         text.Text = "echo first\r\nexit /b 0";
         Check(SoulLink.Services.FlowValidator.Validate(draft).Issues.Any(i => i.IsError && i.ParamKey == "command"), "多行 CMD 提示改选 BAT");
         mode.SelectedIndex = 2;
         canvas.Select(draft.FindNode(power.Id)!);
         var option = Control<ComboBox>("power");
         Check(option.SelectedIndex == 0 && option.IsTabStop && Descendants(panel).OfType<TextBlock>().Any(x => x.Text.Contains("整台电脑")),
             "电源默认未选择且标明整机影响范围");
         option.SelectedIndex = 1;
         Check(draft.FindNode(power.Id)!.Get("power") == "shutdown", "关机配置");
         option.SelectedIndex = 2;
         var saved = System.Text.Json.JsonSerializer.Deserialize<AutomationFlow>(System.Text.Json.JsonSerializer.Serialize(draft))!;
         Check(!SoulLink.Services.FlowValidator.Validate(saved).HasError && saved.FindNode(shell.Id)!.Get("command") == text.Text &&
             saved.FindNode(power.Id)!.Get("power") == "restart" && power.Get("power") == "", "草稿独立，多行脚本与重启选项可保存重读");
         saved.FindNode(shell.Id)!.Set("shellMode", "shutdown");
         saved.FindNode(power.Id)!.Set("power", "unknown");
         Check(SoulLink.Services.FlowValidator.Validate(saved).Issues.Count(i => i.IsError) == 2, "拒绝跨类型及未知选项");
         var guard = typeof(FlowNodeCatalog).GetMethod("DesktopOnly", BindingFlags.Static | BindingFlags.NonPublic)!;
         Check(new[]{shell.Type,power.Type}.All(kind => (bool)guard.Invoke(null,[kind])!),
             "系统命令仅供桌面端使用");
     }
     finally
     {
         typeof(FlowEditorWindow).GetField("_closeWithoutPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(editor, true);
         editor.Close();
     }

     const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
     var helper = typeof(FlowNode).Assembly.GetType("SoulLink.Relay.SessionProgramLaunch")!;
     var execute = helper.GetMethod("ExecuteFlowCommand", flags)!;
     var launch = helper.GetMethod("RunCommandProcess", flags)!.CreateDelegate<Func<System.Diagnostics.ProcessStartInfo, CancellationToken, int>>();
     var temp = System.IO.Directory.CreateTempSubdirectory("sl-flow-check-");
     try
     {
         (bool Ok, string Message) Run(string mode, string content, Func<bool>? authorize = null, CancellationToken ct = default)
         {
             bool power = mode is "shutdown" or "restart";
             int Dispatch(System.Diagnostics.ProcessStartInfo start, CancellationToken token)
             {
                 if (power)
                 {
                     Check(start.FileName == System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe") &&
                         start.Arguments == (mode == "shutdown" ? "/s /t 0" : "/r /t 0"), $"仅模拟 {mode}，无强制关闭参数");
                     return 0;
                 }
                 if (start.FileName != System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe") &&
                     start.FileName != System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
                     throw new Exception("拒绝启动非测试解释器");
                 return launch(start, token);
             }
             var result = execute.Invoke(null, [mode, content, power ? "" : temp.FullName, authorize ?? (() => true), ct,
                 (Func<System.Diagnostics.ProcessStartInfo, CancellationToken, int>)Dispatch])!;
             return ((bool)result.GetType().GetProperty("Ok")!.GetValue(result)!, (string)result.GetType().GetProperty("Message")!.GetValue(result)!);
         }
         Check(Run("shutdown", "").Ok && Run("restart", "").Ok && !Run("shutdown", "extra").Ok, "两项电源操作模拟回执及额外参数拒绝");
         Check(Run("powershell", "$x = '中文'\nif ($x -ne '中文') { exit 2 }\nexit 0").Ok, "PowerShell 多行与中文");
         var failure = Run("powershell", "$test = 'sentinel'\nexit 23");
         Check(!failure.Ok && failure.Message.Contains("23") && !failure.Message.Contains("sentinel"), "PowerShell 非零退出码及命令脱敏");
         Check(Run("cmd", "echo ok > \"cmd file.txt\"").Ok && System.IO.File.Exists(System.IO.Path.Combine(temp.FullName, "cmd file.txt")),
             "CMD 单行引号与工作目录");
         Check(Run("bat", "@echo off\nset x=中文\nif not \"%x%\"==\"中文\" exit /b 11\necho %x%>out.txt\nexit /b 0").Ok &&
             System.IO.File.ReadAllText(System.IO.Path.Combine(temp.FullName, "out.txt")).Trim() == "中文", "BAT 多行与中文");
         string bat = System.IO.Path.Combine(temp.FullName, "file & %temp%.bat");
         System.IO.File.WriteAllText(bat, "@exit /b 37\r\n");
         var file = Run("file", bat);
         Check(!file.Ok && file.Message.Contains("37"), "BAT 文件路径中特殊字符与退出码");
         Check(!Run("file", bat + ".missing").Ok && !Run("cmd", "exit 0", () => false).Ok &&
             !Run("bat", "exit /b 0", ct: new CancellationToken(true)).Ok, "无效文件、撤权和预取消均拒绝执行");
     }
     finally { temp.Delete(recursive: true); }
     return fails;
 }

 private static int CheckLaunchModes(AppConfig config, Account account)
 {
     CheckActionEditorPreparation(config, account);
     var legacy = System.Text.Json.JsonSerializer.Deserialize<ActionItem>("""{"Name":"Old action"}""")!;
     Check(legacy.LaunchMode == ProgramLaunchMode.Explorer, "未保存启动方式的快捷动作使用资源管理器");
     var accountDefaults = System.Text.Json.JsonSerializer.Deserialize<Account>("{}")!;
     Check(accountDefaults.RdpReducedFrameRate == 1 && accountDefaults.RdpBgiIdleSeconds == 60 &&
         accountDefaults.RdpInputIdleSeconds == 5, "FreeRDP 默认使用 1 FPS、60 秒 BGI 空闲以及 5 秒操作空闲");
     var jsonOptions = new System.Text.Json.JsonSerializerOptions
     {
         Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
     };
     string directory = Environment.SystemDirectory;
     var batch = new ActionItem { Steps = [legacy, new() { LaunchMode = ProgramLaunchMode.HiddenBat, WorkingDirectory = directory }] };
     string serialized = System.Text.Json.JsonSerializer.Serialize(batch, jsonOptions);
     var reloaded = System.Text.Json.JsonSerializer.Deserialize<ActionItem>(serialized, jsonOptions)!;
     Check(reloaded.Steps[0].LaunchMode == ProgramLaunchMode.Explorer && reloaded.Steps[1].LaunchMode == ProgramLaunchMode.HiddenBat,
         "批量快捷动作按步骤保留不同的启动方式");
     Check(reloaded.Steps[0].WorkingDirectory == null && reloaded.Steps[1].WorkingDirectory == directory,
         "批量快捷动作保留自定义工作目录，旧动作继续使用默认目录");

     var action = new ActionItem
     {
         AccountId = account.Id, ExePath = @"C:\Test\BetterGI.exe", LaunchMode = ProgramLaunchMode.HiddenBat,
         LaunchModeExplicit = true
     };
     var actionEditor = new ActionEditorWindow(action, config);
     try
     {
         const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
         T ActionField<T>(string name) => (T)typeof(ActionEditorWindow).GetField(name, privateInstance)!.GetValue(actionEditor)!;
         var mode = ActionField<ComboBox>("ProgramLaunchBox");
         var panel = ActionField<StackPanel>("ProgramLaunchPanel");
         Check(mode.Items.Cast<ComboBoxItem>().Select(option => option.Content).SequenceEqual(new object[] { "子进程", "资源管理器", "隐藏 BAT" })
             && Equals(mode.SelectedValue, ProgramLaunchMode.HiddenBat) && panel.Visibility == Visibility.Visible,
             "BetterGI 快捷动作显示三种启动方式并回显之前保存的隐藏 BAT");
         Check(ActionField<TextBlock>("CmdHint").Text.Contains(action.Id, StringComparison.Ordinal),
             "隐藏 BAT 的快捷动作命令按已保存的动作 ID 执行");
         ActionField<System.Windows.Controls.Primitives.ToggleButton>("KindRestart").IsChecked = true;
         mode.SelectedValue = ProgramLaunchMode.Explorer;
         Check(panel.Visibility == Visibility.Visible && Equals(mode.SelectedValue, ProgramLaunchMode.Explorer), "重启支持选择资源管理器");
         ActionField<System.Windows.Controls.Primitives.ToggleButton>("KindOpen").IsChecked = true;
         ActionField<TextBox>("ExeBox").Text = @"C:\Test\test.BAT";
         var arguments = ActionField<TextBox>("ArgsBox");
         Check(!mode.IsEnabled && Equals(mode.SelectedValue, ProgramLaunchMode.HiddenBat)
             && arguments.Visibility == Visibility.Visible, "批处理路径固定使用隐藏 BAT，参数输入框仍可用");
         arguments.Text = "\"含空格的参数\"";
         ActionField<TextBox>("WorkingDirectoryBox").Text = directory;
         typeof(ActionEditorWindow).GetMethod("CaptureTask", privateInstance)!.Invoke(actionEditor, null);
         var captured = ActionField<System.Collections.IList>("_tasks")[0]!;
         var saved = (ActionItem)captured.GetType().GetProperty("Values")!.GetValue(captured)!;
         Check(saved.LaunchMode == ProgramLaunchMode.HiddenBat && saved.Kind == ActionKind.Launch,
             "批处理路径捕获隐藏 BAT 作为实际保存值");
         Check(saved.Arguments == arguments.Text && saved.WorkingDirectory == directory, "快捷动作保存脚本参数和工作目录");
         ActionField<System.Windows.Controls.Primitives.ToggleButton>("KindClose").IsChecked = true;
         Check(panel.Visibility == Visibility.Collapsed, "关闭动作不显示启动方式");
     }
     finally { actionEditor.Close(); }

     var flow = new AutomationFlow { AccountId = account.Id };
     var types = new[] { FlowNodeType.ActStartBgi, FlowNodeType.ActStartOneDragon, FlowNodeType.ActStartGroups, FlowNodeType.ActLaunchProcess };
     foreach (var type in types) flow.Nodes.Add(new FlowNode { Type = type, Kind = FlowNodeKind.Action });
     var flowEditor = new FlowEditorWindow(flow, account, config);
     try
     {
         T FlowField<T>(string name) => (T)typeof(FlowEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(flowEditor)!;
         var draft = FlowField<AutomationFlow>("_flow");
         var canvas = FlowField<SoulLink.Controls.FlowCanvas>("Canvas");
         var panel = FlowField<StackPanel>("PropPanel");
         foreach (var node in draft.Nodes.Where(node => types.Contains(node.Type)))
         {
             canvas.Select(node);
             var mode = Descendants(panel).OfType<ComboBox>().Single(box => Equals(box.Tag, "launchMode"));
             Check(mode.Items.Cast<ComboBoxItem>().Select(item => item.Tag?.ToString())
                 .SequenceEqual(["ChildProcess", "Explorer", "HiddenBat"]), $"{node.Type} 提供三种启动方式");
             Check(Equals((mode.SelectedItem as ComboBoxItem)?.Tag, "ChildProcess"), $"{node.Type} 默认使用子进程");
             mode.SelectedIndex = 1;
             Check(node.Get("launchMode") == "Explorer", $"{node.Type} 保存资源管理器");
             mode.SelectedIndex = 2;
             Check(node.Get("launchMode") == "HiddenBat", $"{node.Type} 保存隐藏 BAT");
             if (node.Type is FlowNodeType.ActStartOneDragon or FlowNodeType.ActStartGroups)
             {
                 var tea = Descendants(panel).OfType<CheckBox>().Single(box => Equals(box.Tag, "bgiQueueMode"));
                 tea.IsChecked = true;
                 Check(((StackPanel)mode.Parent).Visibility == Visibility.Collapsed && node.Get("launchMode") == "HiddenBat",
                     $"{node.Type} 使用茶包接口时隐藏程序启动选项并保留选择");
                 tea.IsChecked = false;
                 Check(((StackPanel)mode.Parent).Visibility == Visibility.Visible, $"{node.Type} 恢复直接启动后显示方式");
             }
             if (node.Type == FlowNodeType.ActLaunchProcess)
             {
                 mode.SelectedIndex = 0;
                 var path = Descendants(panel).OfType<TextBox>().First();
                 path.Text = @"C:\Test\a.cmd";
                 Check(!mode.IsEnabled && node.Get("launchMode") == "HiddenBat", "打开 .cmd 固定使用隐藏 BAT");
                 var workingDirectory = Descendants(panel).OfType<TextBox>().Single(box => Equals(box.Tag, "workingDirectory"));
                 workingDirectory.Text = directory;
                 Check(node.Get("workingDirectory") == directory, "自动化打开程序保存工作目录");
                 path.Text = @"C:\Test\a.exe";
                 Check(mode.IsEnabled, "改回程序路径后可选择启动方式");
             }
         }
         foreach (var (nodeType, savedMode) in new[]
         {
             (FlowNodeType.ActStartGroups, "Explorer"), (FlowNodeType.ActStartOneDragon, "HiddenBat")
         })
         {
             var node = draft.Nodes.Single(node => node.Type == nodeType);
             node.Set("launchMode", savedMode);
             canvas.Select(node);
             var mode = Descendants(panel).OfType<ComboBox>().Single(box => Equals(box.Tag, "launchMode"));
             Check(Equals((mode.SelectedItem as ComboBoxItem)?.Tag, savedMode), $"{nodeType} 保留旧版已选的 {savedMode}");
         }
         return fails;
     }
     finally
     {
         typeof(FlowEditorWindow).GetField("_closeWithoutPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flowEditor, true);
         flowEditor.Close();
     }
 }

 private static void CheckActionEditorPreparation(AppConfig config, Account account)
 {
     const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
     const string betterGi = @"C:\Test\BetterGI.exe";
     const string ordinaryExe = @"C:\Test\Other.exe";
     const string customArgs = "--custom \"keep two words\"";

     static T Field<T>(ActionEditorWindow editor, string name) =>
         (T)typeof(ActionEditorWindow).GetField(name, privateInstance)!.GetValue(editor)!;
     static ActionItem Capture(ActionEditorWindow editor)
     {
         typeof(ActionEditorWindow).GetMethod("CaptureTask", privateInstance)!.Invoke(editor, null);
         var task = Field<System.Collections.IList>(editor, "_tasks")[0]!;
         return (ActionItem)task.GetType().GetProperty("Values")!.GetValue(task)!;
     }

     var legacy = new ActionItem { AccountId = account.Id, ExePath = ordinaryExe, CloseGenshin = true, Arguments = customArgs };
     var editor = new ActionEditorWindow(legacy, config);
     try
     {
         Check(legacy.StopBgiFirst && Field<StackPanel>(editor, "LegacyBgiPreparation").Visibility == Visibility.Collapsed &&
             Field<StackPanel>(editor, "BgiQueuePanel").Visibility == Visibility.Collapsed, "旧普通程序动作隐藏 BGI 选项");
         var saved = Capture(editor);
         Check(!saved.StopBgiFirst && !saved.CloseGenshin && saved.Arguments == customArgs,
             "保存普通程序时清理 BGI 选项并保留自定义参数");
     }
     finally { editor.Close(); }

     var parameterCases = new[]
     {
         ("start", 1), ("--startOneDragon fixture", 2), ("--startGroups fixture", 3),
         ("--startOneDragon", 2), ("--startGroupsExtra fixture", 4), ("--startOneDragon first second", 4), (customArgs, 4)
     };
     foreach (var (arguments, preset) in parameterCases)
     {
         editor = new ActionEditorWindow(new ActionItem { AccountId = account.Id, ExePath = betterGi, Arguments = arguments }, config);
         try
         {
             var presets = Field<ComboBox>(editor, "PresetCombo");
             var path = Field<TextBox>(editor, "ExeBox");
             Check(presets.SelectedIndex == preset && Field<StackPanel>(editor, "LegacyBgiPreparation").Visibility == Visibility.Visible,
                 $"BetterGI 保留原有的预设和清场设置 {preset}");
             if (preset == 3)
             {
                 path.Text = @"C:\Test\BetterGI.cmd";
                 var batch = Capture(editor);
                 Check(batch.Arguments == arguments && batch.StopBgiFirst,
                     "切换到 BetterGI 批处理保留参数和清场设置");
                 path.Text = betterGi;
                 presets.SelectedIndex = 3;
             }
             path.Text = ordinaryExe;
             Check(Capture(editor).Arguments == (preset == 4 ? arguments : ""),
                 $"切到普通程序只移除预设生成的参数 {preset}");

             var input = Field<TextBox>(editor, "ArgsBox");
             input.Text = "--startGroups typed";
             path.Text = betterGi;
             Check(presets.SelectedIndex == 4, "手填参数换成 BetterGI 路径时仍处于自定义模式");
             path.Text = ordinaryExe;
             Check(Capture(editor).Arguments == "--startGroups typed", "改变路径不会删除手填的参数");
         }
         finally { editor.Close(); }
     }
 }

 private static int CheckNotifications(AppConfig config, Account account)
 {
     var flow = new AutomationFlow { AccountId = account.Id };
     var trigger = new FlowNode { Id = "start", Type = FlowNodeType.TrigManual, Kind = FlowNodeKind.Condition };
     var action = new FlowNode { Id = "notify", Type = FlowNodeType.ActSendThirdPartyNotification, Kind = FlowNodeKind.Action };
     action.Set("channels", "inactive-one,inactive-two");
     flow.Nodes.AddRange([trigger, action]);
     flow.Edges.Add(new FlowEdge { From = trigger.Id, To = action.Id });
     var editor = new FlowEditorWindow(flow, account, config);
     try
     {
         T Field<T>(string name) => (T)typeof(FlowEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
         var draft = Field<AutomationFlow>("_flow").Nodes.Single(node => node.Id == action.Id);
         Field<SoulLink.Controls.FlowCanvas>("Canvas").Select(draft);
         var controls = Descendants(Field<StackPanel>("PropPanel")).OfType<CheckBox>().ToArray();
         var screenshot = controls.Single(box => box.Tag as string == "sendScreenshot");
         var original = controls.Single(box => box.Tag as string == "sendRawLog");
         var unavailable = controls.Where(box => (box.Content as string)?.EndsWith("（不可用）", StringComparison.Ordinal) == true).ToArray();
         Check(screenshot.IsChecked == false && original.IsChecked == true, "WPF 内容显示正确默认值");
         Check(unavailable.Length == 2 && unavailable.All(box => box.IsChecked == true), "WPF 保留并标记两个停用渠道");
         unavailable[0].IsChecked = false;
         screenshot.IsChecked = true;
         Check(draft.Get("channels") == "inactive-two" && draft.GetBool("sendScreenshot", false) && !unavailable[0].IsEnabled,
             "移除一个停用渠道不影响另一项，截图可与原文并选");

         var schema = typeof(SoulLink.Services.WebServer).GetMethod("WorkbenchList", BindingFlags.Static | BindingFlags.NonPublic)!;
         var result = System.Text.Json.JsonSerializer.SerializeToElement(schema.Invoke(null, [config, false]));
         var node = result.GetProperty("nodeTypes").EnumerateArray().Single(item => item.GetProperty("id").GetInt32() == 51);
         var fields = node.GetProperty("params").EnumerateArray().ToDictionary(field => field.GetProperty("key").GetString()!);
         Check(fields["channels"].GetProperty("kind").GetInt32() == 14 && fields["channels"].GetProperty("required").GetBoolean()
             && fields["channels"].GetProperty("options").GetArrayLength() == 0
             && fields["sendRawLog"].GetProperty("hint").GetString()!.Contains("同秒日志原文", StringComparison.Ordinal),
             "工作台 schema 无活动渠道时仍提供多选参数和触发时刻说明");
         return fails;
     }
     finally
     {
         typeof(FlowEditorWindow).GetField("_closeWithoutPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(editor, true);
         editor.Close();
     }
 }

 private static System.Collections.Generic.IEnumerable<UIElement> Descendants(Panel panel)
 {
     foreach (UIElement item in panel.Children)
     {
         yield return item;
         if (item is Panel nested)
             foreach (var child in Descendants(nested)) yield return child;
     }
 }
}
