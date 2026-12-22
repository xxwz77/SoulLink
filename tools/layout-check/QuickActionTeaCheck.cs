using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;
using System.Text.Json;

string temporary = Directory.CreateTempSubdirectory("SoulLink-QuickActionTea-").FullName;
try
{
    string executable = Path.Combine(temporary, "BetterGI.exe");
    File.WriteAllText(executable, "inert test placeholder");
    CheckDragonRestore(executable, temporary);
    var account = new Account { Id = "fixture", UserName = Environment.UserName, SessionId = 42 };
    var cfg = new AppConfig { Accounts = [account] };
    var action = new ActionItem { AccountId = account.Id, ExePath = executable,
        Arguments = "--startOneDragon \"中文 计划\"" };
    cfg.Actions.Add(action);

    cfg.Settings.StandaloneDepart = BgiQueueMode.AfterGroup;
    Check((await ActionService.ExecuteAsync(action, cfg)).Ok, "lobby shortcut with its own default Off");
    Expect("direct:42:--startOneDragon \"中文 计划\"");
    Check(cfg.Settings.StandaloneDepart == BgiQueueMode.AfterGroup, "legacy standalone departure mode is preserved");

    var legacy = JsonSerializer.Deserialize<ActionItem>("{\"UseBgiSessionAgent\":true,\"BgiSessionRunAsAdmin\":true," +
        JsonSerializer.Serialize(action, new JsonSerializerOptions
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault })[1..])!;
    Check((await ActionService.ExecuteAsync(legacy, cfg)).Ok, "removed DEV fields return to normal launch");
    Expect("direct:42:--startOneDragon \"中文 计划\"");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer);
    Fixture.ReadyWithoutFocus = true;
    Check((await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok,
        "scheduled action accepts an attested new role window without focus");
    Expect("direct-focus:42:--startOneDragon \"中文 计划\"");
    Check((await ActionService.LaunchFlowProgramAsync(account.Id, 42, "fixture-sid", executable, "--startGroups 111",
        temporary, default, () => true, true, ProgramLaunchMode.ChildProcess)) is { Ok: true, LaunchedPid: 123 },
        "a named task proceeds without a second dispatch when foreground was declined");
    Expect("direct-focus:42:--startGroups 111");
    ExpectModes(ProgramLaunchMode.Explorer, null);
    foreach (var (argsText, optIn, restore) in new[] {
        ("--startOneDragon \"联机锄地\"", true, true), ("--startOneDragon", true, true),
        ("--startOneDragon \"其他\"", false, false), ("--startGroups 111", true, false), ("", true, false) })
    {
        var attempt = await ActionService.LaunchFlowProgramAsync(account.Id, 42, "fixture-sid", executable,
            argsText, temporary, default, () => true, true, ProgramLaunchMode.ChildProcess, optIn);
        Check(attempt.Ok && Fixture.RestoreDragonGame == restore, "only opted-in one-dragon launches can restore a game");
        Expect("direct-focus:42:" + argsText);
        ExpectModes((ProgramLaunchMode?)null);
    }
    CoopMainOnlineRuntime.RideActive = true;
    Check(!(await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok, "an active ride still blocks task replacement");
    Expect();
    CoopMainOnlineRuntime.RideActive = false;
    Fixture.ReadyWithoutFocus = false;
    foreach (var selected in new[] { ProgramLaunchMode.Explorer, ProgramLaunchMode.HiddenBat })
    {
        var desktopLaunch = await ActionService.LaunchFlowProgramAsync(account.Id, 42, "fixture-sid", executable,
            "--startOneDragon 111", temporary, default, () => true, true, selected);
        Check(desktopLaunch is { Ok: true, LaunchedPid: 123 }, "flow preserves the desktop helper's child PID for task verification");
        Expect("prepare:42", $"selected:{selected}:42:--startOneDragon 111");
        var explicitAction = new ActionItem { AccountId = account.Id, ExePath = executable, Arguments = "--startGroups 111",
            LaunchMode = selected, LaunchModeExplicit = true };
        Check((await ActionService.ExecuteAsync(explicitAction, cfg)).Ok, "explicit BetterGI mode reaches its desktop dispatcher");
        Expect("prepare:42", $"selected:{selected}:42:--startGroups 111");
        ExpectModes();
    }
    var existingAction = new ActionItem { AccountId = account.Id, ExePath = executable,
        LaunchMode = ProgramLaunchMode.Explorer, LaunchModeExplicit = true };
    Fixture.ExistingBgiPid = 234;
    Check((await ActionService.ExecuteAsync(existingAction, cfg)).Ok, "explicit open focuses an existing BetterGI instance");
    Expect("focus-existing:234", "selected:Explorer:42:");
    Fixture.SubmittedOnly = true;
    Check(!(await ActionService.ExecuteAsync(existingAction, cfg)).Ok,
        "unconfirmed focus on an existing instance is reported as a failure without retrying");
    Expect("focus-existing:234", "selected:Explorer:42:");
    Fixture.SubmittedOnly = false;
    Fixture.ExistingBgiPid = 0;
    string bgiBatchScript = Path.Combine(temporary, "SoulLink-DEV-Hidden-BetterGI.bat");
    const string transparentBatch = "@echo off\r\ncd /d \"%~dp0\" || exit /b 1\r\nstart \"\" /b \"%~dp0BetterGI.exe\"\r\nexit /b %errorlevel%\r\n";
    await File.WriteAllTextAsync(bgiBatchScript, transparentBatch);
    var batchAction = new ActionItem { AccountId = account.Id, ExePath = bgiBatchScript, Arguments = "--startGroups ignored",
        LaunchMode = ProgramLaunchMode.HiddenBat, LaunchModeExplicit = true, WorkingDirectory = Path.GetTempPath() };
    Fixture.BoundBgi = executable;
    Check((await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "the DEV wrapper dispatches the bound BetterGI using hidden BAT");
    Expect("selected:HiddenBat:42:");
    Check(Fixture.LastDesktopExe == executable && Fixture.LastWorkingDirectory == temporary,
        "the wrapper's cd and absence of argument forwarding are preserved");
    Fixture.SubmittedOnly = true;
    Check(!(await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "a wrapper launch requires BetterGI foreground confirmation");
    Expect("selected:HiddenBat:42:");
    Fixture.SubmittedOnly = false;
    Fixture.BoundBgi = Path.Combine(temporary, "other-installation", "BetterGI.exe");
    Check(!(await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "a wrapper may not launch another installation");
    Expect();
    Fixture.BoundBgi = executable;
    await File.WriteAllTextAsync(bgiBatchScript, transparentBatch.Replace("BetterGI.exe\"", "BetterGI.exe\" %*"));
    batchAction.Arguments = "--startGroups \"中文 计划\"";
    Check((await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "the optional %* form preserves the exact invocation arguments");
    Expect("prepare:42", "selected:HiddenBat:42:--startGroups \"中文 计划\"");
    batchAction.Arguments = "--startGroups 111 & echo extra";
    Check(!(await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "shell operators in forwarded arguments cannot be reinterpreted");
    Expect();
    batchAction.Arguments = "";
    await File.WriteAllTextAsync(bgiBatchScript, transparentBatch.Replace("BetterGI.exe\"", "BetterGI.exe\" > log.txt"));
    Check(!(await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "a BGI script with other behavior is not replaced or launched unverified");
    Expect();
    await File.WriteAllTextAsync(bgiBatchScript, "@echo off\r\nrem start BetterGI.exe\r\necho BetterGI.exe\r\ntasklist /FI \"IMAGENAME eq BetterGI.exe\"\r\ntaskkill /IM BetterGI.exe\r\n");
    Check(BgiBatchLaunch.Resolve(bgiBatchScript, "", account.UserName) == (null, null),
        "comments, echo, process queries and process stops remain ordinary scripts");
    string wrapperExe = Path.Combine(temporary, "wrapper.exe");
    await File.WriteAllTextAsync(wrapperExe, "inert test placeholder");
    batchAction.ExePath = wrapperExe;
    batchAction.Arguments = "--startGroups example";
    Check(!(await ActionService.ExecuteAsync(batchAction, cfg)).Ok, "a named BetterGI action cannot report an arbitrary wrapper as success");
    Expect();
    Check((await ActionService.LaunchFlowProgramAsync(account.Id, 42, "fixture-sid", executable, "--startGroups 111",
        temporary, default, () => true, true, ProgramLaunchMode.ChildProcess)).Ok, "typed flow requests role-direct BetterGI launch");
    Expect("direct-focus:42:--startGroups 111");
    ExpectModes((ProgramLaunchMode?)null);
    foreach (var selected in new[] { ProgramLaunchMode.Explorer, ProgramLaunchMode.HiddenBat })
    {
        Check((await ActionService.LaunchFlowProgramAsync(account.Id, 42, "fixture-sid", executable, "--startGroups 111",
            temporary, default, () => true, true, selected)).Ok, "typed flow honors explicitly saved desktop BetterGI modes");
        Expect("prepare:42", $"selected:{selected}:42:--startGroups 111");
        ExpectModes();
    }
    Check((await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok, "local automation requests focus");
    Expect("direct-focus:42:--startOneDragon \"中文 计划\"");
    Fixture.BeforeDispatch = () => Fixture.LogonTime++;
    Check(!(await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok,
        "an automation action does not reach a replacement login after authorization");
    Expect();
    Fixture.BeforeDispatch = () => action.ExePath = Path.Combine(temporary, "other-installation", "BetterGI.exe");
    Check(!(await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok,
        "editing a shortcut in place cannot send its old request after the edit");
    action.ExePath = executable;
    Expect();
    Fixture.SubmittedOnly = true;
    var submission = await ActionService.ExecuteAsync(action, cfg);
    Check(!submission.Ok && submission.AffectedCount == 0 && submission.Message.Contains("未确认窗口取得前台"),
        "a BetterGI PID or submission alone is not reported as a successful launch");
    Fixture.SubmittedOnly = false;
    Expect("direct:42:--startOneDragon \"中文 计划\"");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer);

    action.Arguments = "";
    action.UseDesktopBgiHelper = true;
    Fixture.UseDesktopHelper = true;
    Check((await ActionService.ExecuteQuickActionAsync(action, cfg, bringToForeground: true)).Ok,
        "local saved shortcut may take the target helper route");
    Expect("helper:42");
    action.StopBgiFirst = true;
    Fixture.PreparationFails = true;
    Check(!(await ActionService.ExecuteQuickActionAsync(action, cfg, bringToForeground: true)).Ok,
        "a failed cleanup prevents helper dispatch");
    Expect("prepare:42");
    Fixture.PreparationFails = false;
    action.StopBgiFirst = false;
    action.LaunchMode = ProgramLaunchMode.HiddenBat;
    Check((await ActionService.ExecuteQuickActionAsync(action, cfg, bringToForeground: true)).Ok,
        "hidden BAT bypasses the Explorer-only target helper");
    Expect("direct-focus:42:");
    ExpectModes(ProgramLaunchMode.HiddenBat);
    action.LaunchMode = ProgramLaunchMode.Explorer;
    action.StopBgiFirst = true;
    Fixture.HelperFails = true;
    Check(!(await ActionService.ExecuteQuickActionAsync(action, cfg, bringToForeground: true)).Ok,
        "unknown helper dispatch is surfaced without a regular launch retry");
    Expect("prepare:42", "helper:42");
    action.StopBgiFirst = false;
    action.Arguments = "--startOneDragon \"中文 计划\"";
    Check((await ActionService.ExecuteAutomationActionAsync(action, cfg)).Ok, "automation keeps its original dispatcher");
    Expect("direct-focus:42:--startOneDragon \"中文 计划\"");
    Check((await ActionService.ExecuteQuickActionAsync(action, cfg)).Ok,
        "a background quick action cannot take the desktop helper route");
    Expect("direct:42:--startOneDragon \"中文 计划\"");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer);
    Fixture.UseDesktopHelper = false;

    cfg.Settings.StandaloneDepart = BgiQueueMode.Off;
    action.BgiQueueMode = BgiQueueMode.Preempt;
    action.LaunchMode = ProgramLaunchMode.HiddenBat;
    Check((await ActionService.ExecuteAsync(action, cfg)).Ok, "lobby shortcut with its own Tea helper enabled");
    Expect("tea:42:中文 计划");
    Check(cfg.Settings.StandaloneDepart == BgiQueueMode.Off, "shortcut did not alter standalone departure preference");
    Fixture.TeaReceiptLost = true;
    var unconfirmed = await ActionService.ExecuteAutomationActionAsync(action, cfg);
    Check(!unconfirmed.Ok && unconfirmed.OutcomeUnknown, "an uncertain Tea response survives actual automation binding");
    Expect("tea:42:中文 计划");
    Fixture.TeaReceiptLost = false;
    Check((await ActionService.SubmitBgiTasksAsync(42, executable, null, ["standalone group"])).Ok,
        "standalone departure retains a separate submission entry");
    Expect("tea:42:standalone group");
    ExpectModes();

    var direct = new ActionItem { AccountId = QuickActionPlan.PrimaryId, ExePath = executable,
        Arguments = "--startGroups \"direct group\"" };
    var tea = new ActionItem { AccountId = QuickActionPlan.PrimaryId, ExePath = executable,
        Arguments = "--startGroups \"tea group\"", BgiQueueMode = BgiQueueMode.Preempt };
    string ordinary = Path.Combine(temporary, "ordinary.exe");
    File.WriteAllText(ordinary, "inert test placeholder");
    var chineseAccount = new Account { Id = "unicode", UserName = @".\山客测试", SessionId = 45 };
    var chineseSession = new SessionInfo { Id = 45, UserName = "山客测试", State = "Active" };
    var neighbor = new SessionInfo { Id = 46, UserName = "山客", State = "Active" };
    var target = ActionService.Resolve(chineseAccount, [neighbor, chineseSession], cfg, out _);
    Check(target?.Session == chineseSession, "Chinese SAM login selects its exact session");
    Check(ActionService.Resolve(chineseAccount, [neighbor], cfg, out _) == null, "similar Chinese login is not a match");
    string chineseExe = Path.Combine(temporary, "测试程序.exe");
    File.WriteAllText(chineseExe, "inert test placeholder");
    Check((await ActionService.LaunchAsync(target!, chineseExe, "参数")).Ok, "launch in the Chinese account");
    Expect("direct:45:参数");
    Fixture.Processes.Add(new RemoteProcess { Pid = 12345, ExePath = chineseExe });
    Check((await ActionService.CloseAsync(target!, chineseExe)).Ok, "close in the Chinese account");
    Expect("close:12345");
    Fixture.Processes.Add(new RemoteProcess { Pid = 12346, ExePath = chineseExe });
    Check((await ActionService.RestartAsync(target!, chineseExe, "参数")).Ok, "restart in the Chinese account");
    Expect("close:12346", "direct:45:参数");
    ExpectModes(null, null);
    var restart = new ActionItem { AccountId = QuickActionPlan.PrimaryId, ExePath = ordinary,
        Arguments = "--ordinary", Kind = ActionKind.Restart, LaunchMode = ProgramLaunchMode.HiddenBat };
    var batch = new ActionItem { Steps = [direct, tea, restart], BgiQueueMode = BgiQueueMode.Queue };
    Check((await ActionService.ExecuteQuickActionAsync(batch, cfg, bringToForeground: true)).Ok,
        "local batch executes each step with its own setting, including restart");
    Expect("direct-focus:77:--startGroups \"direct group\"", "tea:77:tea group", "direct-focus:77:--ordinary");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.HiddenBat);
    Fixture.UseDesktopHelper = true;
    Check((await ActionService.ExecuteQuickActionAsync(direct, cfg, authorize: () => true, bringToForeground: true)).Ok,
        "delegated quick action execution cannot take the desktop helper route or request focus");
    Expect("direct:77:--startGroups \"direct group\"");
    ExpectModes(ProgramLaunchMode.Explorer);
    Fixture.UseDesktopHelper = false;

    var primaryAccount = new Account { Id = "main-record", UserName = SessionService.CurrentUser, SessionId = 43 };
    cfg.Accounts.Add(primaryAccount);
    var localShortcut = new ActionItem { AccountId = primaryAccount.Id, ExePath = ordinary, Arguments = "local console",
        LaunchMode = ProgramLaunchMode.ChildProcess, LaunchModeExplicit = true };
    cfg.Actions.AddRange([localShortcut, tea]);
    Check((await ActionService.ExecuteQuickActionAsync(localShortcut, cfg, bringToForeground: true)).Ok,
        "saved main account uses the verified physical console and ignores its stale session ID");
    Expect("direct-focus:77:local console");
    ExpectModes((ProgramLaunchMode?)null);
    Check(!(await ActionService.ExecuteQuickActionAsync(localShortcut, cfg, authorize: () => true)).Ok &&
        !(await ActionService.ExecuteAsync(localShortcut, cfg)).Ok,
        "saved main account does not expand external dispatch permissions");
    Check(FlowActionBinding.Choices(cfg, primaryAccount).Contains(tea) &&
        (await ActionService.ExecuteAutomationActionAsync(tea, cfg)).Ok,
        "existing primary alias remains usable in a flow owned by the uniquely bound main account");
    Expect("tea:77:tea group");
    Check(!(await ActionService.ExecuteAutomationActionAsync(tea, cfg, allowConfiguredPrimary: false)).Ok,
        "a remotely run flow cannot dispatch a main alias through the local automation route");
    cfg.Accounts.Remove(primaryAccount);
    cfg.Actions.Remove(localShortcut);
    cfg.Actions.Remove(tea);

    restart.LaunchMode = (ProgramLaunchMode)123;
    Check(!(await ActionService.ExecuteQuickActionAsync(restart, cfg, bringToForeground: true)).Ok,
        "invalid mode is rejected before restart dispatch");
    Expect();
    ExpectModes();

    action.Arguments = "--startGroups first second";
    var invalidTea = await ActionService.ExecuteAsync(action, cfg);
    Check(!invalidTea.Ok && !invalidTea.OutcomeUnknown, "Tea preflight rejects multiple groups before submission");
    Expect();
    action.Arguments = "start";
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "Tea helper requires a named task");
    Expect();
    action.Arguments = "--startOneDragon fixture";
    action.Kind = ActionKind.Close;
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "Tea helper is available only for opening a named task");
    Expect();
    action.Kind = ActionKind.Launch;
    action.BgiQueueMode = (BgiQueueMode)123;
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "undefined settings cannot implicitly activate Tea");
    Expect();
    action.BgiQueueMode = BgiQueueMode.Preempt;
    account.RdpHost = "not-the-host.invalid";
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "Tea helper is unavailable for an external RDP host");
    Expect();
    action.BgiQueueMode = BgiQueueMode.Off;
    action.StopBgiFirst = true;
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "an external RDP host cannot prepare a local launch");
    Expect();
    action.StopBgiFirst = false;
    action.BgiQueueMode = BgiQueueMode.Preempt;
    account.RdpHost = "";
    account.LanAgentBinding = "paired";
    Check(!(await ActionService.ExecuteAsync(action, cfg)).Ok, "paired computers do not use the local Tea helper");
    Expect();

    string ordinaryExe = Path.Combine(temporary, "ordinary.exe");
    File.WriteAllText(ordinaryExe, "inert test placeholder");
    var legacyProgram = JsonSerializer.Deserialize<ActionItem>("""{"StopBgiFirst":true,"CloseGenshin":true}""")!;
    legacyProgram.ExePath = ordinaryExe;
    legacyProgram.Arguments = "\"user argument\"";
    legacyProgram.AccountId = account.Id;
    Check(!(await ActionService.ExecuteQuickActionAsync(legacyProgram, cfg, bringToForeground: true)).Ok,
        "paired launches still reject legacy cleanup options");
    Expect();

    legacyProgram.AccountId = QuickActionPlan.PrimaryId;
    Fixture.PreparationFails = true;
    Check((await ActionService.ExecuteQuickActionAsync(legacyProgram, cfg, bringToForeground: true)).Ok,
        "locally launching a legacy ordinary EXE ignores stale BetterGI cleanup options");
    Expect("direct-focus:77:\"user argument\"");
    ExpectModes(ProgramLaunchMode.Explorer);
    legacyProgram.Arguments = "--startGroups fixture";
    Check(!(await ActionService.ExecuteQuickActionAsync(legacyProgram, cfg)).Ok,
        "an ordinary EXE still cannot use reserved BetterGI task arguments");
    Expect();

    account.LanAgentBinding = null;
    legacyProgram.AccountId = account.Id;
    legacyProgram.Arguments = "";
    Check((await ActionService.ExecuteQuickActionAsync(legacyProgram, cfg, bringToForeground: true)).Ok,
        "an ordinary EXE takes the direct launch route for a verified local role account");
    Expect("direct-focus:42:");
    ExpectModes(ProgramLaunchMode.Explorer);
    account.LanAgentBinding = "paired";
    Fixture.PreparationFails = false;

    string script = Path.Combine(temporary, "inert.CMD");
    File.WriteAllText(script, "inert test placeholder");
    Check(ActionService.ResolveProgramPath("CMD") == Path.Combine(Environment.SystemDirectory, "cmd.exe"),
        "the Windows command interpreter resolves from the system directory");
    string workingDirectory = Directory.CreateDirectory(Path.Combine(temporary, "working folder")).FullName;
    var batchScript = new ActionItem
    {
        AccountId = QuickActionPlan.PrimaryId, ExePath = script, Arguments = "\"two words\"",
        WorkingDirectory = $"\"{workingDirectory}\"", StopBgiFirst = true
    };
    Check((await ActionService.ExecuteQuickActionAsync(batchScript, cfg, bringToForeground: true)).Ok,
        "a legacy local script uses HiddenBat without asking to focus the interpreter");
    Expect("direct:77:\"two words\"");
    ExpectModes(ProgramLaunchMode.HiddenBat);
    Check(Fixture.LastWorkingDirectory == workingDirectory, "explicit working directory is passed to the selected session");
    batchScript.WorkingDirectory = Path.Combine(workingDirectory, "missing");
    var invalidDirectory = await ActionService.ExecuteQuickActionAsync(batchScript, cfg);
    Check(!invalidDirectory.Ok && invalidDirectory.Message == ActionService.InvalidWorkingDirectory,
        "invalid working directory fails before dispatch");
    Expect();
    batchScript.WorkingDirectory = null;
    batchScript.Kind = ActionKind.Restart;
    Check(!(await ActionService.ExecuteQuickActionAsync(batchScript, cfg, bringToForeground: true)).Ok,
        "a script cannot be restarted as a persistent process");
    Expect();
    ExpectModes();
    batchScript.Kind = ActionKind.Launch;
    batchScript.AccountId = account.Id;
    Check(!(await ActionService.ExecuteQuickActionAsync(batchScript, cfg, bringToForeground: true)).Ok,
        "local script support does not enter the paired LAN dispatcher");
    Expect();

    account.LanAgentBinding = null;
    action.BgiQueueMode = BgiQueueMode.Off;
    action.LaunchMode = ProgramLaunchMode.Explorer;
    action.Arguments = "saved first";
    var customAccount = new Account { Id = "other", UserName = Environment.UserName, SessionId = 43, SortOrder = 1 };
    var customAccountAction = new ActionItem { AccountId = customAccount.Id, ExePath = executable, Arguments = "saved other account" };
    var secondAction = new ActionItem { AccountId = account.Id, ExePath = executable, Arguments = "saved second" };
    cfg.Accounts.Add(customAccount);
    cfg.Actions.AddRange([customAccountAction, secondAction]);
    var oldProfile = new AutomationProfile { AccountIds = [account.Id], Enabled = true, DailyTime = "08:00",
        ActionIds = [action.Id, customAccountAction.Id, action.Id, secondAction.Id] };
    cfg.AutomationProfiles.Add(oldProfile);
    var due = new DateTime(2034, 1, 2, 8, 0, 0);
    var sampled = due.AddSeconds(20);
    await AutomationRunner.RunScheduledAsync(cfg, oldProfile, sampled, due.AddSeconds(1), default);
    Check(oldProfile.LastScheduledOccurrence == null, "startup does not replay an old legacy schedule in the same minute");
    Expect();
    Fixture.BeforeDispatch = () => Check(ConfigStore.PersistedOccurrence == "2034-01-02 08:00", "scheduled claim precedes effect");
    await AutomationRunner.RunScheduledAsync(cfg, oldProfile, sampled, due.AddMinutes(-1), default);
    Expect("direct:42:saved first", "direct:42:saved second");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer);
    var reload = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(cfg))!;
    await AutomationRunner.RunScheduledAsync(reload, reload.AutomationProfiles.Single(), sampled, due.AddMinutes(-1), default);
    Expect();
    Check(reload.AutomationProfiles.Single().LastScheduledOccurrence == "2034-01-02 08:00", "reloaded attempt is not repeated");

    oldProfile.AccountIds.Add(customAccount.Id);
    await AutomationRunner.RunAsync(cfg, oldProfile);
    Expect("direct-focus:42:saved first", "direct-focus:42:saved second", "direct-focus:43:saved other account");
    ExpectModes(ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer, ProgramLaunchMode.Explorer);

    ConfigStore.FailNext = true;
    bool checkpointFailed = false;
    try { await AutomationRunner.RunScheduledAsync(cfg, oldProfile, sampled.AddDays(1), due, default); }
    catch (IOException) { checkpointFailed = true; }
    Check(checkpointFailed && oldProfile.LastScheduledOccurrence == "2034-01-02 08:00", "unrecorded due time cannot dispatch");
    Expect();
    using (var stopping = new CancellationTokenSource())
    {
        Fixture.BeforeDispatch = stopping.Cancel;
        bool cancelled = false;
        try { await AutomationRunner.RunScheduledAsync(cfg, oldProfile, sampled.AddDays(1), due, stopping.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && oldProfile.LastScheduledOccurrence == "2034-01-03 08:00", "host stop cancels pending actions and keeps the attempt claimed");
        Expect();
    }

    var close = new ActionItem { AccountId = account.Id, ExePath = executable, Kind = ActionKind.Close };
    cfg.Actions.Add(close);
    Fixture.Processes = [new RemoteProcess { Name = "BetterGI.exe", Pid = int.MaxValue,
        ExePath = Path.Combine(temporary, "other-installation", "BetterGI.exe") }];
    var noClose = await ActionService.ExecuteAutomationActionAsync(close, cfg);
    Check(noClose.Ok && noClose.AffectedCount == 0, "a close action cannot fall back to another BetterGI installation by name");
    Expect();
    Console.WriteLine("Quick action routing and automation restart isolation passed with inert files and fake execution boundaries.");
}
finally { Directory.Delete(temporary, recursive: true); }

static void CheckDragonRestore(string bgiExe, string root)
{
    var config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "User")).FullName, "config.json");
    string? Game(string path)
    {
        File.WriteAllText(config, JsonSerializer.Serialize(new { genshinStartConfig = new { installPath = path } }));
        return BgiGameRestore.ReadGame(bgiExe);
    }
    string folder = Directory.CreateDirectory(Path.Combine(root, "原神 Game")).FullName;
    string domestic = Path.Combine(folder, "YuanShen.exe");
    string global = Path.Combine(folder, "GenshinImpact.exe");
    Check(Game("") == null && Game(folder) == null && Game(bgiExe) == null, "empty or unrelated game paths leave the desktop alone");
    File.WriteAllText(domestic, "inert");
    Check(Game(domestic) == null, "an executable without the game's data is not a binding");
    Directory.CreateDirectory(Path.Combine(folder, "YuanShen_Data"));
    Check(Game(domestic) == domestic && Game(folder) == domestic, "explicit and directory bindings select the same executable");
    File.WriteAllText(global, "inert");
    Directory.CreateDirectory(Path.Combine(folder, "GenshinImpact_Data"));
    Check(Game(folder) == null && Game(global) == global, "ambiguous folders are skipped, exact international paths are supported");
    File.WriteAllText(config, "{");
    Check(BgiGameRestore.ReadGame(bgiExe) == null, "incomplete settings do not authorize a restore");

    int actions = 0;
    bool Restore() { ++actions; return true; }
    Check(BgiGameRestore.Restore(() => null, Restore, default) == BgiGameRestore.Result.NoTarget &&
        BgiGameRestore.Restore(() => false, Restore, default) == BgiGameRestore.Result.AlreadyVisible &&
        BgiGameRestore.Restore(() => true, Restore, new(true)) == BgiGameRestore.Result.NoTarget &&
        actions == 0, "missing, mismatched, already visible or fullscreen windows and cancellation cause no action");
    Check(BgiGameRestore.Restore(() => actions == 0, Restore, default) == BgiGameRestore.Result.Restored &&
        actions == 1, "restore once and verify");
    Check(BgiGameRestore.Restore(() => actions == 1 ? true : null, Restore, default) == BgiGameRestore.Result.Failed &&
        actions == 2, "loss of window identity after restore cannot report success or replay");
    Check(BgiGameRestore.Restore(() => true, () => false, default) == BgiGameRestore.Result.Failed &&
        BgiGameRestore.Restore(() => true, Restore, default) == BgiGameRestore.Result.Failed && actions == 3,
        "rejected and unconfirmed restores preserve failure without retrying");
    // Observed intervals from preflight to BGI failure and to the later agent receipt.
    // The exact minimize time was not recorded. Exercise windows before and after the handoff.
    foreach (var (failure, receipt) in new[] { (3047, 3895), (3332, 4333), (2964, 3881), (2872, 3627) })
    {
        int now = 0, requests = 0;
        bool minimized = false;
        var watch = new BgiGameRestore.Handoff(() => minimized, () =>
        {
            requests++;
            minimized = false;
            return true;
        });
        for (; now <= receipt; now += 15)
        {
            if (now >= failure - 100 && requests == 0) minimized = true;
            if (now >= failure + 100) minimized = true;
            if (watch.Observe(default) is { } state)
                Check(state == BgiGameRestore.Result.Restored && now < failure, "handoff must precede the BGI check");
        }
        Check(watch.Finished && requests == 1, "one request only during startup");
    }
    foreach (bool cancel in new[] { false, true })
    {
        bool valid = false;
        var watch = new BgiGameRestore.Handoff(() => valid ? true : null, () => throw new Exception("unexpected restore"));
        Check(watch.Observe(new CancellationToken(cancel)) == BgiGameRestore.Result.NoTarget, "input/identity change or cancellation");
        valid = true;
        Check(watch.Observe(default) == null, "do not rearm after losing authorization");
    }
    var denied = new BgiGameRestore.Handoff(() => true, () => false);
    Check(denied.Observe(default) == BgiGameRestore.Result.Failed && denied.Observe(default) == null,
        "rejected handoff is never replayed");
    Console.WriteLine("One-dragon game binding, handoff windows, user takeover and non-activating restore policy passed.");
}

static void Check(bool valid, string description)
{
    if (!valid) throw new InvalidOperationException(description);
}

static void Expect(params string[] calls)
{
    Check(Fixture.Calls.SequenceEqual(calls), "unexpected executor calls: " + string.Join(", ", Fixture.Calls));
    Fixture.Calls.Clear();
}

static void ExpectModes(params ProgramLaunchMode?[] modes)
{
    Check(Fixture.LaunchModes.SequenceEqual(modes), "unexpected launch modes: " + string.Join(", ", Fixture.LaunchModes));
    Fixture.LaunchModes.Clear();
}

namespace SoulLink.Models
{
    public enum ActionKind { Launch, Close, Restart }
    public enum ProgramLaunchMode { Explorer, HiddenBat, ChildProcess }
    public sealed class ActionItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string AccountId { get; set; } = "";
        public string Name { get; set; } = "";
        public string ExePath { get; set; } = "";
        public string Arguments { get; set; } = "";
        public string? WorkingDirectory { get; set; }
        public ActionKind Kind { get; set; }
        public ProgramLaunchMode LaunchMode { get; set; }
        public bool LaunchModeExplicit { get; set; }
        public int DelaySeconds { get; set; }
        public bool UseDesktopBgiHelper { get; set; }
        public bool StopBgiFirst { get; set; }
        public bool CloseGenshin { get; set; }
        public int StopWaitSeconds { get; set; }
        public BgiQueueMode BgiQueueMode { get; set; }
        public List<ActionItem> Steps { get; set; } = [];
    }
    public sealed class AppConfig
    {
        public List<Account> Accounts { get; set; } = [];
        public List<ActionItem> Actions { get; set; } = [];
        public List<AutomationProfile> AutomationProfiles { get; set; } = [];
        public AppSettings Settings { get; } = new();
    }
    public sealed class AppSettings
    {
        public bool AllowCurrentSessionFallback { get; set; }
        public bool OnlyAutomationAccounts { get; set; }
        public BgiQueueMode StandaloneDepart { get; set; }
    }
    public sealed class Account
    {
        public string Id { get; set; } = "";
        public string UserName { get; set; } = "";
        public int SessionId { get; set; }
        public int SortOrder { get; set; }
        public string RdpHost { get; set; } = "";
        public string? LanAgentBinding { get; set; }
    }
    public sealed class SessionInfo
    {
        public int Id { get; set; }
        public string UserName { get; set; } = "";
        public string State { get; set; } = "";
        public string SessionName { get; set; } = "";
    }
    public sealed class RemoteProcess
    {
        public string Name { get; set; } = "";
        public int Pid { get; set; }
        public string ExePath { get; set; } = "";
        public long StartFileTime { get; set; }
    }
    public sealed class ExecResult
    {
        public bool Ok { get; set; }
        internal int LaunchedPid { get; init; }
        internal bool OutcomeUnknown { get; init; }
        public string Message { get; set; } = "";
        public int ExitCode { get; set; }
        public string Command { get; set; } = "";
        public long ElapsedMs { get; set; }
        public int AffectedCount { get; set; }
        public static ExecResult Fail(string message) => new() { Message = message };
        public static ExecResult Success(string message) => new() { Ok = true, Message = message };
    }
    public sealed class AutomationProfile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public List<string> AccountIds { get; set; } = [];
        public List<string> ActionIds { get; set; } = [];
        public bool Enabled { get; set; }
        public string DailyTime { get; set; } = "";
        public string? LastScheduledOccurrence { get; set; }
        public string LastRun { get; set; } = "";
        public int RunCount { get; set; }
        public int RecordedRunCount => RunCount;
    }
    public sealed class FlowNode
    {
        public string Get(string key) => "";
    }
}

namespace SoulLink.Services
{
    internal static class CoopMainOnlineRuntime
    {
        internal static bool RideActive;
        internal static string? BlockingRide(string accountId, string action) => RideActive ? "active ride" : null;
    }
    internal static class Fixture
    {
        internal static bool RestoreDragonGame;
        internal static readonly List<string> Calls = [];
        internal static readonly List<ProgramLaunchMode?> LaunchModes = [];
        internal static bool UseDesktopHelper, HelperFails, PreparationFails, SubmittedOnly, TeaReceiptLost, ReadyWithoutFocus;
        internal static int ExistingBgiPid;
        internal static string BoundBgi = "";
        internal static string LastDesktopExe = "";
        internal static string LastWorkingDirectory = "";
        internal static long LogonTime = 12345;
        internal static Action? BeforeDispatch;
        internal static List<RemoteProcess> Processes = [];
    }
    internal static class BgiPathResolver
    {
        internal static string GetBoundPath(string user) => Fixture.BoundBgi;
    }
    internal static class ConfigStore
    {
        internal static bool FailNext;
        internal static string? PersistedOccurrence;
        internal static Task SaveConfirmedAsync(AppConfig config)
        {
            if (FailNext)
            {
                FailNext = false;
                return Task.FromException(new IOException("fixture checkpoint failure"));
            }
            PersistedOccurrence = config.AutomationProfiles.Single().LastScheduledOccurrence;
            return Task.CompletedTask;
        }
        internal static void Save(AppConfig _) { }
    }
    internal static class App
    {
        internal static AppConfig Config => throw new NotSupportedException();
    }
    internal static class ScheduleRunnerHost
    {
        internal static readonly CancellationTokenSource ShutdownCts = new();
    }
    internal static class TickHub
    {
        internal static IDisposable Register(string _, int __, Action ___) => throw new NotSupportedException();
    }
    internal static class SessionService
    {
        internal static string CurrentUser => "primary-fixture";
        internal static int CurrentSessionId => 77;
        internal static string BareName(string value) => value.Split('\\')[^1];
        internal static SessionInfo? Find(IEnumerable<SessionInfo> values, string user)
            => values.FirstOrDefault(value => value.UserName == user);
        internal static IEnumerable<SessionInfo> FilterUsers(IEnumerable<SessionInfo> sessions) => sessions;
        internal static Task<List<SessionInfo>> QueryAsync()
            => Task.FromResult(new List<SessionInfo>
            {
                new() { Id = 42, UserName = Environment.UserName },
                new() { Id = 43, UserName = Environment.UserName }
            });
    }
    internal static class WtsSessionQuery
    {
        internal static (string User, string Domain) AccountForSession(int id)
            => id is 42 or 43 ? (Environment.UserName, Environment.UserDomainName) : ("", "");
        internal static (long LogonTime, short Protocol, string Station, string State)? ReadIdentity(int id)
            => id is 42 or 43 or 77 ? (Fixture.LogonTime, 2, "fixture", "Active") : null;
    }
    internal static class QuickActionPlan
    {
        internal const string PrimaryId = "@primary";
        internal const string AuthorizationChangedMessage = "permission changed";
        internal sealed record PrimarySession(int Id, string UserName, string OwnerSid);
        internal static PrimarySession ResolveCurrentPrimarySession() => new(77, "primary-fixture", "fixture-sid");
        internal static Account? ConfiguredPrimaryAccount(AppConfig config)
            => config.Accounts.SingleOrDefault(account => AccountScope.IsAllowed(account, config) &&
                AccountScope.IsPrimaryUser(account, config));
        internal static bool CanUseCurrentPrimarySession(Account account, PrimarySession session)
            => account.UserName == session.UserName;
        internal static bool IsBatch(ActionItem action) => action.Steps.Count > 0;
        internal static bool IsAuthorized(Func<bool>? authorize) => authorize?.Invoke() != false;
        internal static bool MatchesCurrentPrimarySession(int id, string sid) => id == 77 && sid == "fixture-sid";
        internal static bool MatchesSessionOwner(int id, string sid) => id is 42 or 43 or 77 && sid.Length > 0;
        internal static bool IsPhysicalConsoleSession(int id) => id == 77;
    }
    internal static class SystemLauncher
    {
        internal record Result(bool Ok, int Pid, string Message, bool ViaBroker, string DispatchRoute = "", long ElapsedMs = 0,
            bool? BgiForegroundConfirmed = null, bool BgiAlreadyRunning = false, bool BgiWindowReady = false);
        internal static void EnablePrivileges() { }
        internal static bool IsElevated => true;
        internal static bool IsBatchFile(string? path)
            => string.Equals(Path.GetExtension(path), ".bat", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(path), ".cmd", StringComparison.OrdinalIgnoreCase);
        internal static Task<Result> LaunchAsync(int session, string path, string args,
            string workingDir, CancellationToken ct, string expectedOwnerSid, bool bringToForeground, ProgramLaunchMode? launchMode)
            => Record(session, args, workingDir, bringToForeground, launchMode);
        internal static Task<Result> LaunchQuickActionAsync(int session, string sid, bool primary, string path, string args,
            string dir, CancellationToken ct, Func<bool>? authorize, bool bringToForeground, ProgramLaunchMode? launchMode,
            bool restoreDragonGame = false)
        {
            Fixture.RestoreDragonGame = restoreDragonGame;
            var beforeDispatch = Fixture.BeforeDispatch;
            Fixture.BeforeDispatch = null;
            beforeDispatch?.Invoke();
            ct.ThrowIfCancellationRequested();
            return authorize?.Invoke() == false
                ? Task.FromResult(new Result(false, 0, "dispatch authorization changed", false))
                : Record(session, args, dir, bringToForeground, launchMode);
        }
        internal static Task<Result> RestartRoleBgiAsync(int session, string sid, string exe, string args, string directory,
            bool closeGame, int waitSeconds, Func<bool> authorized, CancellationToken ct) =>
            Task.FromResult(new Result(authorized(), 123, "role agent", false));
        private static Task<Result> Record(int session, string args, string directory, bool bringToForeground, ProgramLaunchMode? launchMode)
        {
            Fixture.Calls.Add($"{(bringToForeground ? "direct-focus" : "direct")}:{session}:{args}");
            Fixture.LaunchModes.Add(launchMode);
            Fixture.LastWorkingDirectory = directory;
            if (Fixture.SubmittedOnly) return Task.FromResult(new Result(true, 123, "created by Explorer", false, "资源管理器"));
            if (Fixture.ReadyWithoutFocus) return Task.FromResult(new Result(true, 123, "verified window", false, "角色代理",
                BgiForegroundConfirmed: false, BgiWindowReady: true));
            return Task.FromResult(new Result(true, 123, "fake launch", false, BgiForegroundConfirmed: true));
        }
    }
    internal static class SessionProgramDispatch
    {
        internal sealed record Request(SessionExplorer.Binding Session, string Arguments, ProgramLaunchMode Mode, int ExistingBgiPid = 0);
        internal static Version? MinimumFor(Request request) => null;
        internal static Request? Prepare(int session, string owner, string exe, string arguments, string directory, ProgramLaunchMode mode)
        {
            Fixture.LastDesktopExe = exe;
            Fixture.LastWorkingDirectory = directory;
            return SessionExplorer.InspectLoggedOn(session) is { } binding ? new(binding, arguments, mode) : null;
        }
        internal static FileStream? OpenHelper(out string path, out string failure, Version? minimum)
        {
            path = typeof(SessionProgramDispatch).Assembly.Location;
            failure = "";
            return File.OpenRead(path);
        }
        internal static Task<SystemLauncher.Result> RunAsync(Request request, Func<bool> authorized, CancellationToken ct)
        {
            if (!authorized()) return Task.FromResult(new SystemLauncher.Result(false, 0, "authorization rejected", false));
            if (request.ExistingBgiPid > 0) Fixture.Calls.Add($"focus-existing:{request.ExistingBgiPid}");
            Fixture.Calls.Add($"selected:{request.Mode}:{request.Session.Id}:{request.Arguments}");
            return Task.FromResult(new SystemLauncher.Result(true, 123, "desktop receipt", false, request.Mode.ToString(),
                BgiForegroundConfirmed: Fixture.SubmittedOnly ? null : true));
        }
    }
    internal static class ProcessService
    {
        internal static List<RemoteProcess> List(int _, bool __) => Fixture.Processes;
        internal static List<RemoteProcess> MatchByExe(IEnumerable<RemoteProcess> values, string _) => values.ToList();
        internal static Task<ExecResult> KillAsync(RemoteProcess process, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!Fixture.Processes.Remove(process)) throw new InvalidOperationException("Unexpected process");
            Fixture.Calls.Add($"close:{process.Pid}");
            return Task.FromResult(ExecResult.Success("fixture process closed"));
        }
        internal static string Normalize(string path) => path;
        internal static string FirstLine(string text) => text;
    }
    internal static class DesktopBgiLaunch
    {
        internal sealed record Route(ActionService.Target Target)
        {
            internal Func<bool> Authorized => () => true;
            internal Task<ExecResult> StartAsync(CancellationToken ct)
            {
                Fixture.Calls.Add($"helper:{Target.Session.Id}");
                return Task.FromResult(Fixture.HelperFails ? ExecResult.Fail("unconfirmed") : ExecResult.Success("fake helper"));
            }
        }

        internal static Task<(Route? Route, ExecResult? Error)> PrepareAsync(ActionItem action, AppConfig config, CancellationToken ct)
        {
            if (!Fixture.UseDesktopHelper) return Task.FromResult<(Route?, ExecResult?)>(default);
            var account = config.Accounts.Single(a => a.Id == action.AccountId);
            return Task.FromResult<(Route?, ExecResult?)>((new Route(new ActionService.Target
            {
                Account = account, Session = new SessionInfo { Id = account.SessionId, UserName = account.UserName, State = "Active" }
            }), null));
        }
    }
    internal static class BrokerSecurity
    {
        internal static (int SessionId, string Sid) InspectProcess(int process)
        {
            if (process != Fixture.ExistingBgiPid) throw new NotSupportedException();
            using var owner = System.Security.Principal.WindowsIdentity.GetCurrent();
            return (42, owner.User!.Value);
        }
    }
    internal static class BrokerProgramProtocol
    {
        internal static bool IsOrdinaryExecutable(string _) => false;
    }
    internal static class AccountScope
    {
        internal static bool Allows(string _, AppConfig __) => true;
        internal static bool OnlyAutomationAccounts(AppConfig config) => config.Settings.OnlyAutomationAccounts;
        internal static bool IsPrimaryUser(Account account, AppConfig _) => UsesLocalDelivery(account) &&
            account.UserName == SessionService.CurrentUser;
        internal static bool IsAllowed(Account account, AppConfig config) =>
            !OnlyAutomationAccounts(config) || !IsPrimaryUser(account, config);
        internal static bool IsLanAgentPaired(Account? account) => !string.IsNullOrEmpty(account?.LanAgentBinding);
        internal static bool UsesLocalDelivery(Account? account) => account != null &&
            RdpSessionOperation.UsesLocalSession(account.RdpHost, IsLanAgentPaired(account));
    }
    internal static class LanAgentHost
    {
        internal static Task<ExecResult> RunAsync(Account _, ActionItem __, Func<bool>? authorize, CancellationToken ct)
            => throw new NotSupportedException();
    }
    internal static class RdpSessionOperation
    {
        internal static bool UsesLocalSession(string? host, bool paired) => !paired && string.IsNullOrEmpty(host);
    }
    internal static class BgiStartGuard
    {
        internal static Task<ExecResult> BeforeStartAsync(int session, string path, CancellationToken ct, Func<bool>? authorize)
            => throw new NotSupportedException();
    }
    internal static class BgiTaskPreparer
    {
        internal static int FindBgiPid(int session, string path) => Fixture.ExistingBgiPid;
        internal static Task<(bool Ok, string Message, string StopMethod)> PrepareAsync(int session, string path, bool stopBgi,
            bool closeGenshin, int extraWaitSeconds, CancellationToken ct, Func<bool>? authorize)
        {
            Fixture.Calls.Add($"prepare:{session}");
            return Task.FromResult((!Fixture.PreparationFails, "fake preparation", "fixture"));
        }
    }
    internal static class BgiRuntimeStatus
    {
        internal static void ReportLaunchAccepted(string accountId, int sessionId) { }
    }
    internal static class BgiQueueDispatcher
    {
        internal sealed record Result(bool Ok, string Message, bool OutcomeUnknown = false);
        internal static Task<Result> SubmitQuickActionAsync(int session, string sid, bool primary, string path,
            string? dragon, string[] groups, CancellationToken ct, Func<bool>? authorize)
            => Record(session, dragon ?? groups.Single());
        internal static Task<Result> SubmitGroupsAsync(int session, string path, string[] groups,
            BgiQueueMode mode, CancellationToken ct) => Record(session, groups.Single());
        internal static Task<Result> SubmitAsync(int session, string path, string? group, string dragon,
            BgiQueueMode mode, CancellationToken ct) => Record(session, dragon);
        private static Task<Result> Record(int session, string task)
        {
            Fixture.Calls.Add($"tea:{session}:{task}");
            return Task.FromResult(Fixture.TeaReceiptLost
                ? new Result(false, "fake missing Tea receipt", OutcomeUnknown: true)
                : new Result(true, "fake Tea receipt"));
        }
    }
    internal enum LogLevel { Info, Error, Ok }
    internal static class LogBus
    {
        internal static void Info(string _) { }
        internal static void Error(string _) { }
        internal static void Error(string _, string __) { }
        internal static void Write(LogLevel _, string __, string ___) { }
    }
}

namespace System.Windows.Controls
{
    public sealed class TextBlock
    {
        public string Text { get; set; } = "";
    }
}

namespace SoulLink.Relay
{
    internal static class SessionExplorer
    {
        internal static bool TryNormalizePath(string? value, out string path)
        {
            path = value ?? "";
            return RdpFileDropProtocol.IsDrivePath(path) && Path.GetFullPath(path) == path;
        }
        internal sealed record Binding(int Id, long LogonTime);
        internal static Binding? InspectLoggedOn(int id) => new(id, Fixture.LogonTime);
    }
    internal static class BgiSessionLaunch
    {
        internal static bool TryExecutable(string path, out string exe)
        {
            exe = path;
            return string.Equals(Path.GetFileName(path), "BetterGI.exe", StringComparison.OrdinalIgnoreCase);
        }
    }
    internal static class RdpFileDropProtocol
    {
        internal static bool IsDrivePath(string path) => path.Length >= 3 && path[1] == ':' && path[2] == '\\';
        internal static bool IsLocalDrive(string path) => path.Length == 3;
    }
}
